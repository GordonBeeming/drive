using System.Net;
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
        services.AddSingleton<AddressObservation>();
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

/// <summary>What the API worked out about who sent a request, for the rate limiter and for the one-time log line.</summary>
/// <param name="Bucket">The address the request is limited as.</param>
/// <param name="Peer">The TCP peer, with an IPv4-mapped IPv6 address turned into IPv4.</param>
/// <param name="Forwarded">The rightmost <c>X-Forwarded-For</c> entry (the one the platform's ingress adds), if there is one and it parses.</param>
/// <param name="Trusted">Whether the sender (the forwarded entry, or the peer when there is no forwarded header) is inside a trusted range.</param>
/// <param name="TunnelHeaderPresent">Whether <c>CF-Connecting-IP</c> was sent. Its value is never logged.</param>
public sealed record AddressDecision(string Bucket, IPAddress Peer, IPAddress? Forwarded, bool Trusted, bool TunnelHeaderPresent);

/// <summary>
/// Works out which address a request really came from. The tunnel's <c>CF-Connecting-IP</c> is believed only when whoever
/// delivered the request is inside a configured trusted range. Behind Container Apps ingress that is the rightmost
/// <c>X-Forwarded-For</c> entry, the one the ingress itself adds (any entry to its left was sent by the caller and is never
/// read), because the TCP peer there is not documented. With no forwarded header at all (local runs, tests, a direct
/// connection) the TCP peer is what delivered it. An IPv4-mapped IPv6 address is turned into IPv4 before any comparison,
/// since a range of one family never contains an address of the other.
/// </summary>
public static class ClientAddress
{
    public const string TunnelHeader = "CF-Connecting-IP";

    public const string ForwardedHeader = "X-Forwarded-For";

    /// <summary>Written once, on the first API request after start, so a deployment can check which range its proxy connects from.</summary>
    public const string ObservedTemplate =
        "Rate limit address check: peer {Peer}, rightmost forwarded entry {Forwarded}, within the trusted range {Trusted}, tunnel header present {TunnelHeaderPresent}";

    public static string Resolve(HttpContext context, RateLimitOptions options)
    {
        var decision = Decide(
            context.Connection.RemoteIpAddress,
            context.Request.Headers[ForwardedHeader].ToString(),
            context.Request.Headers[TunnelHeader].ToString(),
            options.TrustedProxies);
        context.RequestServices.GetService<AddressObservation>()?.Observe(context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("Drive.Api.RateLimit"), decision);
        return decision.Bucket;
    }

    public static AddressDecision Decide(System.Net.IPAddress? remote, string? forwardedFor, string? tunnelHeader, IReadOnlyList<string> trustedRanges)
    {
        // A peer-less in-memory request has no address; it is treated as 0.0.0.0, which a test can name as trusted.
        var peer = ToIPv4IfMapped(remote ?? System.Net.IPAddress.Any);
        var forwardedPresent = !string.IsNullOrWhiteSpace(forwardedFor);
        var forwarded = forwardedPresent ? RightmostEntry(forwardedFor!) : null;

        // A forwarded header that cannot be read names nobody, so nobody is trusted; it is not a reason to fall back to the peer.
        var sender = forwardedPresent ? forwarded : peer;
        var trusted = sender is not null && trustedRanges.Count > 0 && IsTrusted(sender, trustedRanges);
        var tunnelPresent = !string.IsNullOrWhiteSpace(tunnelHeader);

        string bucket;
        if (trusted && tunnelPresent && System.Net.IPAddress.TryParse(tunnelHeader!.Trim(), out var client))
        {
            bucket = Normalise(client);
        }
        else
        {
            bucket = Normalise(trusted ? sender! : peer);
        }

        return new AddressDecision(bucket, peer, forwarded, trusted, tunnelPresent);
    }

    private static System.Net.IPAddress? RightmostEntry(string header)
    {
        var last = header.Split(',')[^1].Trim();
        return System.Net.IPAddress.TryParse(last, out var address) ? ToIPv4IfMapped(address) : null;
    }

    private static System.Net.IPAddress ToIPv4IfMapped(System.Net.IPAddress address) =>
        address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;

    private static bool IsTrusted(System.Net.IPAddress sender, IReadOnlyList<string> trusted)
    {
        foreach (var entry in trusted)
        {
            if (TryParseRange(entry, out var network, out var single))
            {
                if (network is { } range && range.Contains(sender))
                {
                    return true;
                }

                if (single is { } one && one.Equals(sender))
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>Reads a trusted entry: a CIDR range or a single address, either family; an IPv4-mapped IPv6 single address is read as IPv4.</summary>
    public static bool TryParseRange(string entry, out System.Net.IPNetwork? network, out System.Net.IPAddress? single)
    {
        network = null;
        single = null;
        var text = entry.Trim();
        if (System.Net.IPNetwork.TryParse(text, out var parsed))
        {
            network = parsed;
            return true;
        }

        if (System.Net.IPAddress.TryParse(text, out var address))
        {
            single = ToIPv4IfMapped(address);
            return true;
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

/// <summary>Logs what the API saw about the sender on the first request after start, once per process.</summary>
public sealed class AddressObservation
{
    private int _logged;

    public void Observe(ILogger log, AddressDecision decision)
    {
        if (Interlocked.Exchange(ref _logged, 1) == 0)
        {
            log.LogInformation(ClientAddress.ObservedTemplate, decision.Peer, decision.Forwarded?.ToString() ?? "none", decision.Trusted, decision.TunnelHeaderPresent);
        }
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
