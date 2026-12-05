using System.Security.Claims;
using Drive.Api.Auth;
using Drive.Api.Data;
using Drive.Api.Infrastructure;
using Drive.Contracts;
using Drive.Contracts.Auth;
using Drive.Contracts.Errors;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace Drive.Api.Endpoints;

public static class AuthEndpoints
{
    public const string AdminPolicy = "admin";

    /// <summary>Token routes need no bearer token; the global limiter keys them by address instead.</summary>
    public static void MapAnonymous(this IEndpointRouteBuilder app)
    {
        app.MapPost(Routes.Login, LoginAsync);
        app.MapPost(Routes.Refresh, RefreshAsync);
        app.MapPost(Routes.Logout, LogoutAsync);
    }

    /// <summary>Routes that need a signed-in user but not yet a device.</summary>
    public static void MapAccount(this IEndpointRouteBuilder app)
    {
        app.MapGet(Routes.WhoAmI, WhoAmIAsync);
        app.MapPost(Routes.Devices, RegisterDeviceAsync);
        app.MapGet(Routes.Devices, ListDevicesAsync);
        app.MapPost(Routes.AdminUsers, CreateUserAsync).RequireAuthorization(AdminPolicy);
    }

    private static async Task<IResult> LoginAsync(
        LoginRequest request,
        UserManager<AppUser> users,
        TokenService tokens,
        DriveDbContext db,
        TimeProvider clock,
        CancellationToken ct)
    {
        var invalid = new ApiException(ErrorCodes.InvalidCredentials, "The email or password is not correct.");
        var password = request.Password ?? string.Empty;
        var user = await users.FindByEmailAsync(request.Email ?? string.Empty).ConfigureAwait(false);
        if (user is null)
        {
            // Hash anyway so an unknown email costs the same time as a wrong password.
            users.PasswordHasher.HashPassword(new AppUser(), password);
            throw invalid;
        }

        if (await users.IsLockedOutAsync(user).ConfigureAwait(false))
        {
            throw invalid;
        }

        if (!await users.CheckPasswordAsync(user, password).ConfigureAwait(false))
        {
            await users.AccessFailedAsync(user).ConfigureAwait(false);
            throw invalid;
        }

        await users.ResetAccessFailedCountAsync(user).ConfigureAwait(false);

        Guid? device = null;
        if (request.DeviceId is { } requested)
        {
            var owned = await db.Devices.AnyAsync(d => d.Id == requested.Value && d.UserId == user.Id, ct).ConfigureAwait(false);
            if (!owned)
            {
                throw invalid;
            }

            device = requested.Value;
            await tokens.TouchDeviceAsync(requested.Value, clock.GetUtcNow(), ct).ConfigureAwait(false);
        }

        return TypedResults.Ok(await tokens.IssueAsync(user, device, null, ct).ConfigureAwait(false));
    }

    private static async Task<IResult> RefreshAsync(
        RefreshRequest request,
        HttpContext context,
        TokenService tokens,
        RefreshThrottle throttle,
        Microsoft.Extensions.Options.IOptions<Drive.Api.Infrastructure.DriveOptions> options,
        CancellationToken ct)
    {
        var presented = request.RefreshToken ?? string.Empty;
        throttle.Enforce(presented);
        var address = ClientAddress.Resolve(context, options.Value.RateLimit);
        return TypedResults.Ok(await tokens.RefreshAsync(presented, address, ct).ConfigureAwait(false));
    }

    private static async Task<IResult> LogoutAsync(LogoutRequest request, TokenService tokens, CancellationToken ct)
    {
        await tokens.RevokeAsync(request.RefreshToken ?? string.Empty, ct).ConfigureAwait(false);
        return TypedResults.NoContent();
    }

    private static async Task<IResult> WhoAmIAsync(ClaimsPrincipal principal, UserManager<AppUser> users)
    {
        var caller = Caller.From(principal);
        var user = await users.FindByIdAsync(caller.UserId.ToString("D")).ConfigureAwait(false)
            ?? throw new ApiException(ErrorCodes.Unauthorized, "The token is not valid.");
        return TypedResults.Ok(new WhoAmIResponse(
            UserId.From(user.Id),
            user.Email ?? string.Empty,
            user.IsAdmin,
            caller.DeviceId is { } d ? DeviceId.From(d) : null));
    }

    private static async Task<IResult> CreateUserAsync(
        CreateUserRequest request,
        UserManager<AppUser> users,
        TimeProvider clock)
    {
        var (user, error, code) = await IdentitySetup
            .CreateUserAsync(users, request.Email ?? string.Empty, request.Password ?? string.Empty, request.IsAdmin, clock)
            .ConfigureAwait(false);
        if (user is null)
        {
            throw new ApiException(code ?? ErrorCodes.InvalidRequest, error);
        }

        return Results.Json(
            new UserInfo(UserId.From(user.Id), user.Email ?? string.Empty, user.IsAdmin, user.CreatedAt),
            statusCode: StatusCodes.Status201Created);
    }

    private static async Task<IResult> RegisterDeviceAsync(
        RegisterDeviceRequest request,
        ClaimsPrincipal principal,
        DriveDbContext db,
        UserManager<AppUser> users,
        TokenService tokens,
        TimeProvider clock,
        CancellationToken ct)
    {
        var caller = Caller.From(principal);
        var name = request.Name?.Trim() ?? string.Empty;
        var platform = request.Platform?.Trim() ?? string.Empty;
        if (name.Length == 0 || platform.Length == 0 || platform.Length > 50)
        {
            throw ApiException.Invalid("A device needs a name and a platform.");
        }

        if (name.Length > DriveLimits.DeviceNameMaxLength)
        {
            throw ApiException.TooMany("The device name is too long.", DriveLimits.DeviceNameMaxLength);
        }

        var user = await users.FindByIdAsync(caller.UserId.ToString("D")).ConfigureAwait(false)
            ?? throw new ApiException(ErrorCodes.Unauthorized, "The token is not valid.");

        var now = clock.GetUtcNow();
        var id = request.DeviceId.Value;
        var device = await db.Devices.AsTracking().SingleOrDefaultAsync(d => d.Id == id, ct).ConfigureAwait(false);
        var created = false;

        if (device is null)
        {
            device = new Device { Id = id, UserId = caller.UserId, Name = name, Platform = platform, CreatedAt = now, LastSeenAt = now };
            db.Devices.Add(device);
            try
            {
                await db.SaveChangesAsync(ct).ConfigureAwait(false);
                created = true;
            }
            catch (DbUpdateException)
            {
                throw new ApiException(ErrorCodes.AlreadyExists, "A device with this id already exists.");
            }
        }
        else if (device.UserId != caller.UserId)
        {
            throw new ApiException(ErrorCodes.AlreadyExists, "A device with this id already exists.");
        }
        else
        {
            device.Name = name;
            device.Platform = platform;
            device.LastSeenAt = now;
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }

        var response = new RegisterDeviceResponse(
            ToInfo(device),
            await tokens.IssueAsync(user, device.Id, null, ct).ConfigureAwait(false));
        return Results.Json(response, statusCode: created ? StatusCodes.Status201Created : StatusCodes.Status200OK);
    }

    private static async Task<IResult> ListDevicesAsync(ClaimsPrincipal principal, DriveDbContext db, CancellationToken ct)
    {
        var caller = Caller.From(principal);
        var devices = await db.Devices
            .Where(d => d.UserId == caller.UserId)
            .OrderBy(d => d.CreatedAt)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        return TypedResults.Ok(new DeviceList(devices.Select(ToInfo).ToList()));
    }

    private static DeviceInfo ToInfo(Device d) =>
        new(DeviceId.From(d.Id), d.Name, d.Platform, d.CreatedAt, d.LastSeenAt);
}
