using System.Security.Claims;
using Drive.Contracts.Errors;

namespace Drive.Api.Infrastructure;

/// <summary>The signed-in user and, once registered, the device a token is bound to.</summary>
public sealed record Caller(Guid UserId, Guid? DeviceId, bool IsAdmin)
{
    public const string DeviceClaim = "device";
    public const string AdminRole = "admin";

    /// <summary>The bound device. Routes that write changes or take leases need one.</summary>
    public Guid Device => DeviceId
        ?? throw new ApiException(ErrorCodes.Forbidden, "This route needs a token bound to a device.");

    public static Caller From(ClaimsPrincipal principal)
    {
        var sub = principal.FindFirstValue("sub");
        if (!Guid.TryParse(sub, out var userId))
        {
            throw new ApiException(ErrorCodes.Unauthorized, "The token is not valid.");
        }

        Guid? device = Guid.TryParse(principal.FindFirstValue(DeviceClaim), out var d) ? d : null;
        return new Caller(userId, device, principal.IsInRole(AdminRole));
    }
}
