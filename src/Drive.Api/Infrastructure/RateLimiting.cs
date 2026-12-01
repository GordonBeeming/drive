using System.Threading.RateLimiting;
using Drive.Contracts;
using Drive.Contracts.Errors;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;

namespace Drive.Api.Infrastructure;

public static class RateLimiting
{
    /// <summary>
    /// Authenticated routes are limited per user and device; the anonymous token routes per remote
    /// address. A sliding window keeps a burst at a minute boundary from doubling the allowance.
    /// </summary>
    public static IServiceCollection AddDriveRateLimiting(this IServiceCollection services)
    {
        services.AddRateLimiter(limiter =>
        {
            limiter.RejectionStatusCode = StatusCodes.Status429TooManyRequests;

            limiter.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(context =>
            {
                var options = context.RequestServices.GetRequiredService<IOptions<DriveOptions>>().Value.RateLimit;
                var path = context.Request.Path;

                if (!path.StartsWithSegments(Routes.Prefix))
                {
                    // Health probes and anything else outside the API.
                    return RateLimitPartition.GetNoLimiter("open");
                }

                var address = ClientAddress.Resolve(context, options);

                // Sign-in routes: scarce, per address. Refresh has its own bucket so a flood of logins cannot stop
                // devices from renewing, and the per-token limit sits in the handler, where the token is known.
                if (path.StartsWithSegments(Routes.Login) || path.StartsWithSegments(Routes.Logout))
                {
                    return Window($"login:{address}", options.AnonymousPermitPerMinute);
                }

                if (path.StartsWithSegments(Routes.Refresh))
                {
                    return Window($"refresh:{address}", options.RefreshPermitPerAddress);
                }

                if (context.User.Identity?.IsAuthenticated == true)
                {
                    var key = $"u:{context.User.FindFirst("sub")?.Value}:{context.User.FindFirst(Caller.DeviceClaim)?.Value}";
                    return Window(key, options.PermitPerMinute);
                }

                // A token that is missing or lapsed gets a 401 and its device refreshes next. Those requests must not
                // draw from the sign-in budget.
                return Window($"anon:{address}", options.UnauthenticatedPermitPerMinute);
            });

            limiter.OnRejected = async (context, token) =>
            {
                var retry = context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var after)
                    ? Math.Max(1, (int)Math.Ceiling(after.TotalSeconds))
                    : 60;
                var problem = Problems.Build(context.HttpContext, ErrorCodes.RateLimited, "Too many requests. Slow down and retry.")
                    with { RetryAfterSeconds = retry };
                await Problems.WriteAsync(context.HttpContext, problem).ConfigureAwait(false);
            };
        });

        return services;
    }

    internal static RateLimitPartition<string> Window(string key, int permitsPerMinute) =>
        RateLimitPartition.GetSlidingWindowLimiter(key, _ => new SlidingWindowRateLimiterOptions
        {
            PermitLimit = permitsPerMinute,
            Window = TimeSpan.FromMinutes(1),
            SegmentsPerWindow = 6,
            QueueLimit = 0,
        });
}

/// <summary>Works out which address a request really came from, believing the tunnel's header only from a trusted peer.</summary>
public static class ClientAddress
{
    public const string TunnelHeader = "CF-Connecting-IP";

    public static string Resolve(HttpContext context, RateLimitOptions options)
    {
        // A peer-less in-memory request has no address; it is treated as 0.0.0.0, which a test can name as trusted.
        var peer = context.Connection.RemoteIpAddress ?? System.Net.IPAddress.Any;
        if (options.TrustedProxies.Count > 0
            && IsTrusted(peer, options.TrustedProxies)
            && System.Net.IPAddress.TryParse(context.Request.Headers[TunnelHeader].ToString(), out var client))
        {
            return Normalise(client);
        }

        return Normalise(peer);
    }

    private static bool IsTrusted(System.Net.IPAddress peer, List<string> trusted)
    {
        foreach (var entry in trusted)
        {
            if (System.Net.IPNetwork.TryParse(entry, out var network) && network.Contains(peer))
            {
                return true;
            }

            if (System.Net.IPAddress.TryParse(entry, out var single) && single.Equals(peer))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>One bucket per IPv6 /64 and per IPv4 address, so a host cannot sidestep the limit by rotating addresses inside its own prefix.</summary>
    private static string Normalise(System.Net.IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        if (address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6)
        {
            var bytes = address.GetAddressBytes();
            return Convert.ToHexStringLower(bytes.AsSpan(0, 8)) + "::/64";
        }

        return address.ToString();
    }
}

/// <summary>Limits refresh requests per presented token, counted by a hash so the token itself is never held.</summary>
public sealed class RefreshThrottle : IDisposable
{
    private readonly PartitionedRateLimiter<string> _limiter;

    public RefreshThrottle(Microsoft.Extensions.Options.IOptions<DriveOptions> options)
    {
        var permits = options.Value.RateLimit.RefreshPermitPerToken;
        _limiter = PartitionedRateLimiter.Create<string, string>(key => RateLimiting.Window(key, permits));
    }

    public void Enforce(string presentedToken)
    {
        var key = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(presentedToken)));
        using var lease = _limiter.AttemptAcquire(key);
        if (!lease.IsAcquired)
        {
            throw new ApiException(ErrorCodes.RateLimited, "Too many refresh attempts with this token.") { RetryAfterSeconds = 60 };
        }
    }

    public void Dispose() => _limiter.Dispose();
}
