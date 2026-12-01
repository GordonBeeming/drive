using System.Buffers.Text;
using System.Security.Cryptography;
using System.Security.Claims;
using Drive.Api.Data;
using Drive.Api.Infrastructure;
using Drive.Contracts;
using Drive.Contracts.Auth;
using Drive.Contracts.Errors;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace Drive.Api.Auth;

public sealed class TokenService(
    DriveDbContext db,
    UserManager<AppUser> users,
    JwtKeys keys,
    IOptions<DriveOptions> options,
    TimeProvider clock)
{
    private static readonly JsonWebTokenHandler Handler = new();

    /// <summary>Issues an access token and a new refresh token. A null family starts a new login.</summary>
    public async Task<TokenResponse> IssueAsync(AppUser user, Guid? deviceId, Guid? familyId, CancellationToken ct)
    {
        var auth = options.Value.Auth;
        var now = clock.GetUtcNow();
        var expires = now.AddMinutes(auth.AccessTokenMinutes);

        var claims = new List<Claim>
        {
            new("sub", user.Id.ToString("D")),
            new("jti", Guid.NewGuid().ToString("N")),
        };
        if (deviceId is { } device)
        {
            claims.Add(new Claim(Caller.DeviceClaim, device.ToString("D")));
        }

        if (user.IsAdmin)
        {
            claims.Add(new Claim("role", Caller.AdminRole));
        }

        var accessToken = Handler.CreateToken(new SecurityTokenDescriptor
        {
            Subject = new ClaimsIdentity(claims),
            Issuer = auth.Issuer,
            Audience = auth.Audience,
            IssuedAt = now.UtcDateTime,
            NotBefore = now.UtcDateTime,
            Expires = expires.UtcDateTime,
            SigningCredentials = new SigningCredentials(keys.Current, SecurityAlgorithms.HmacSha256),
        });

        var refresh = NewRefreshToken();
        db.RefreshTokens.Add(new RefreshToken
        {
            Id = Guid.CreateVersion7(),
            UserId = user.Id,
            DeviceId = deviceId,
            FamilyId = familyId ?? Guid.CreateVersion7(),
            TokenHash = Hash(refresh),
            CreatedAt = now,
            ExpiresAt = now.AddDays(auth.RefreshTokenDays),
        });
        await db.SaveChangesAsync(ct).ConfigureAwait(false);

        return new TokenResponse(
            accessToken,
            refresh,
            expires,
            (int)(expires - now).TotalSeconds,
            UserId.From(user.Id),
            deviceId is { } d ? DeviceId.From(d) : null);
    }

    /// <summary>
    /// Rotates a refresh token. Presenting one that was already rotated means two parties hold it, so
    /// the whole family is revoked and the caller has to sign in again.
    /// </summary>
    public async Task<TokenResponse> RefreshAsync(string presented, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var hash = Hash(presented);
        var token = await db.RefreshTokens.AsNoTracking().SingleOrDefaultAsync(t => t.TokenHash == hash, ct).ConfigureAwait(false)
            ?? throw Unauthorized();

        if (token.RevokedAt is not null || token.ExpiresAt <= now)
        {
            throw Unauthorized();
        }

        // The claim is one conditional update, so of two racing refreshes with the same token only one wins.
        var claimed = await db.RefreshTokens
            .Where(t => t.Id == token.Id && t.UsedAt == null && t.RevokedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.UsedAt, now), ct)
            .ConfigureAwait(false);

        if (token.UsedAt is not null || claimed == 0)
        {
            await RevokeFamilyAsync(token.FamilyId, now, ct).ConfigureAwait(false);
            throw Unauthorized();
        }

        var user = await users.FindByIdAsync(token.UserId.ToString("D")).ConfigureAwait(false);
        if (user is null || await users.IsLockedOutAsync(user).ConfigureAwait(false))
        {
            await RevokeFamilyAsync(token.FamilyId, now, ct).ConfigureAwait(false);
            throw Unauthorized();
        }

        if (token.DeviceId is { } deviceId)
        {
            await TouchDeviceAsync(deviceId, now, ct).ConfigureAwait(false);
        }

        return await IssueAsync(user, token.DeviceId, token.FamilyId, ct).ConfigureAwait(false);
    }

    /// <summary>Revokes the family of a refresh token. An unknown or already revoked token is not an error.</summary>
    public async Task RevokeAsync(string presented, CancellationToken ct)
    {
        var hash = Hash(presented);
        var familyId = await db.RefreshTokens.AsNoTracking()
            .Where(t => t.TokenHash == hash)
            .Select(t => (Guid?)t.FamilyId)
            .SingleOrDefaultAsync(ct)
            .ConfigureAwait(false);

        if (familyId is { } family)
        {
            await RevokeFamilyAsync(family, clock.GetUtcNow(), ct).ConfigureAwait(false);
        }
    }

    public Task TouchDeviceAsync(Guid deviceId, DateTimeOffset now, CancellationToken ct) =>
        db.Devices.Where(d => d.Id == deviceId).ExecuteUpdateAsync(s => s.SetProperty(d => d.LastSeenAt, now), ct);

    private Task<int> RevokeFamilyAsync(Guid familyId, DateTimeOffset now, CancellationToken ct) =>
        db.RefreshTokens
            .Where(t => t.FamilyId == familyId && t.RevokedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.RevokedAt, now), ct);

    private static string NewRefreshToken() => Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));

    private static string Hash(string token) =>
        Convert.ToHexStringLower(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(token)));

    private static ApiException Unauthorized() => new(ErrorCodes.Unauthorized, "The refresh token is not valid.");
}
