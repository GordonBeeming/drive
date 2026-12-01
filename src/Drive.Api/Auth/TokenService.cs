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
    /// <para>
    /// Rotation and revocation of one family run under the same lock and in one transaction, and the
    /// presented token is read again once the lock is held. A logout or a replay revocation that got there
    /// first has already marked every row of the family revoked, including this one, so a refresh that was
    /// waiting can no longer mint a live successor.
    /// </para>
    /// </summary>
    public async Task<TokenResponse> RefreshAsync(string presented, CancellationToken ct)
    {
        var hash = Hash(presented);
        var peek = await db.RefreshTokens.AsNoTracking()
            .Where(t => t.TokenHash == hash)
            .Select(t => new { t.Id, t.FamilyId })
            .SingleOrDefaultAsync(ct)
            .ConfigureAwait(false)
            ?? throw Unauthorized();

        var issued = await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            db.ChangeTracker.Clear();
            await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
            await SqlLocks.AcquireForTransactionAsync(db, FamilyLock(peek.FamilyId), ct).ConfigureAwait(false);

            var now = clock.GetUtcNow();
            var token = await db.RefreshTokens.AsNoTracking().SingleOrDefaultAsync(t => t.Id == peek.Id, ct).ConfigureAwait(false);
            if (token is null || token.RevokedAt is not null || token.ExpiresAt <= now)
            {
                return null;
            }

            // A rotated token shown again straight away is most likely a lost response (the device slept or lost
            // its connection after the server rotated), or a second process of the same device racing the first.
            // Within the grace it gets a fresh token and keeps its sign-in; later reuse means the token leaked.
            var grace = TimeSpan.FromSeconds(options.Value.Auth.RefreshReuseGraceSeconds);
            if (token.UsedAt is { } usedAt && now - usedAt > grace)
            {
                await RevokeFamilyAsync(token.FamilyId, now, ct).ConfigureAwait(false);
                await tx.CommitAsync(ct).ConfigureAwait(false);
                return null;
            }

            var user = await users.FindByIdAsync(token.UserId.ToString("D")).ConfigureAwait(false);
            if (user is null || await users.IsLockedOutAsync(user).ConfigureAwait(false))
            {
                await RevokeFamilyAsync(token.FamilyId, now, ct).ConfigureAwait(false);
                await tx.CommitAsync(ct).ConfigureAwait(false);
                return null;
            }

            if (token.UsedAt is null)
            {
                await db.RefreshTokens
                    .Where(t => t.Id == token.Id)
                    .ExecuteUpdateAsync(s => s.SetProperty(t => t.UsedAt, now), ct)
                    .ConfigureAwait(false);
            }
            if (token.DeviceId is { } deviceId)
            {
                await TouchDeviceAsync(deviceId, now, ct).ConfigureAwait(false);
            }

            var response = await IssueAsync(user, token.DeviceId, token.FamilyId, ct).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
            return response;
        }).ConfigureAwait(false);

        return issued ?? throw Unauthorized();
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
        if (familyId is not { } family)
        {
            return;
        }

        await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
            await SqlLocks.AcquireForTransactionAsync(db, FamilyLock(family), ct).ConfigureAwait(false);
            await RevokeFamilyAsync(family, clock.GetUtcNow(), ct).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
        }).ConfigureAwait(false);
    }

    private static string FamilyLock(Guid familyId) => $"refresh-family:{familyId:N}";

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
