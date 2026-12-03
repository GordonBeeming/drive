using System.Diagnostics;
using Drive.Contracts;
using Drive.Contracts.Errors;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Policy;
using Microsoft.Extensions.Options;

namespace Drive.Api.Infrastructure;

/// <summary>Refuses clients older than the configured minimum before any work is done for them.</summary>
public sealed class ClientVersionMiddleware(RequestDelegate next, IOptions<DriveOptions> options)
{
    private readonly Version? _minimum = Parse(options.Value.MinimumClientVersion);

    public async Task InvokeAsync(HttpContext context)
    {
        if (_minimum is not null && context.Request.Path.StartsWithSegments(Routes.Prefix))
        {
            var header = context.Request.Headers[DriveHeaders.ClientVersion].ToString();
            var version = Parse(header);
            if (version is null || version < _minimum)
            {
                var problem = Problems.Build(context, ErrorCodes.ClientTooOld, "Update the client to continue.")
                    with { MinimumClientVersion = options.Value.MinimumClientVersion };
                await Problems.WriteAsync(context, problem).ConfigureAwait(false);
                return;
            }
        }

        await next(context).ConfigureAwait(false);
    }

    /// <summary>Reads <c>1.2.3</c>, ignoring a pre-release or build suffix such as <c>-beta.1</c> or <c>+abc</c>.</summary>
    internal static Version? Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var core = text.AsSpan();
        var cut = core.IndexOfAny('-', '+');
        if (cut >= 0)
        {
            core = core[..cut];
        }

        return Version.TryParse(core, out var version) ? version : null;
    }
}

/// <summary>
/// Puts the user, device and any mount, node, version or upload id from the route on a log scope, so
/// every line written while serving the request carries them. Tokens and bodies never go on it.
/// </summary>
public sealed class RequestScopeMiddleware(RequestDelegate next, ILogger<RequestScopeMiddleware> logger)
{
    private static readonly string[] RouteIds =
    [
        Routes.Params.MountId, Routes.Params.NodeId, Routes.Params.VersionId, Routes.Params.UploadSessionId,
    ];

    public async Task InvokeAsync(HttpContext context)
    {
        var scope = new Dictionary<string, object?>
        {
            ["UserId"] = context.User.FindFirst("sub")?.Value,
            ["DeviceId"] = context.User.FindFirst(Caller.DeviceClaim)?.Value,
            ["RequestId"] = context.TraceIdentifier,
        };

        foreach (var name in RouteIds)
        {
            if (context.Request.RouteValues.TryGetValue(name, out var value))
            {
                scope[char.ToUpperInvariant(name[0]) + name[1..]] = value;
            }
        }

        using (logger.BeginScope(scope))
        {
            var started = Stopwatch.GetTimestamp();
            try
            {
                await next(context).ConfigureAwait(false);
            }
            finally
            {
                var route = context.GetEndpoint() is Microsoft.AspNetCore.Routing.RouteEndpoint endpoint
                    ? endpoint.RoutePattern.RawText
                    : "(none)";
                logger.LogInformation(
                    "{Method} {Route} answered {StatusCode} in {ElapsedMs:0} ms",
                    context.Request.Method,
                    route,
                    context.Response.StatusCode,
                    Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            }
        }
    }
}

/// <summary>Answers 401 and 403 from the authorization middleware as problem details.</summary>
public sealed class ProblemAuthorizationHandler : IAuthorizationMiddlewareResultHandler
{
    private readonly AuthorizationMiddlewareResultHandler _default = new();

    public async Task HandleAsync(
        RequestDelegate next,
        HttpContext context,
        AuthorizationPolicy policy,
        PolicyAuthorizationResult authorizeResult)
    {
        if (authorizeResult.Challenged)
        {
            context.Response.Headers.WWWAuthenticate = "Bearer";
            await Problems.WriteAsync(context, Problems.Build(context, ErrorCodes.Unauthorized, "Sign in to continue."))
                .ConfigureAwait(false);
            return;
        }

        if (authorizeResult.Forbidden)
        {
            await Problems.WriteAsync(context, Problems.Build(context, ErrorCodes.Forbidden, "This action is not allowed."))
                .ConfigureAwait(false);
            return;
        }

        await _default.HandleAsync(next, context, policy, authorizeResult).ConfigureAwait(false);
    }
}

/// <summary>Endpoint filter for routes that act as a device: leases, uploads, tree changes and the feed.</summary>
public static class DeviceBoundFilter
{
    public static RouteGroupBuilder RequireDevice(this RouteGroupBuilder group)
    {
        group.AddEndpointFilter(async (context, next) =>
        {
            _ = Caller.From(context.HttpContext.User).Device;
            return await next(context).ConfigureAwait(false);
        });
        return group;
    }
}
