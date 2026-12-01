using System.Threading.RateLimiting;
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
                if (context.User.Identity?.IsAuthenticated == true)
                {
                    var key = $"u:{context.User.FindFirst("sub")?.Value}:{context.User.FindFirst(Caller.DeviceClaim)?.Value}";
                    return Window(key, options.PermitPerMinute);
                }

                // Anonymous requests share a bucket per address. Health probes are exempt.
                if (context.Request.Path.StartsWithSegments("/v1"))
                {
                    var key = $"a:{context.Connection.RemoteIpAddress}";
                    return Window(key, options.AnonymousPermitPerMinute);
                }

                return RateLimitPartition.GetNoLimiter("open");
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

    private static RateLimitPartition<string> Window(string key, int permitsPerMinute) =>
        RateLimitPartition.GetSlidingWindowLimiter(key, _ => new SlidingWindowRateLimiterOptions
        {
            PermitLimit = permitsPerMinute,
            Window = TimeSpan.FromMinutes(1),
            SegmentsPerWindow = 6,
            QueueLimit = 0,
        });
}
