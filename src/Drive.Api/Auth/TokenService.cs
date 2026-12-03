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
    TimeProvider clock,
    ILogger<TokenService> logger)
{
    private static readonly JsonWebTokenHandler Handler = new();

    /// <summary>Issues an access token and a new refresh token. A null family starts a new login.</summary>
    public async Task<TokenResponse> IssueAsync(AppUser user, Guid? deviceId, Guid? familyId, CancellationToken ct) =>
        (await IssueCoreAsync(user, deviceId, familyId, ct).ConfigureAwait(false)).Response;

    private (string Jwt, DateTimeOffset Expires) CreateAccess(AppUser user, Guid? deviceId, DateTimeOffset now)
    {
        var auth = options.Value.Auth;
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

        return (accessToken, expires);
    }

    private async Task<(TokenResponse Response, Guid RefreshId)> IssueCoreAsync(AppUser user, Guid? deviceId, Guid? familyId, CancellationToken ct)
    {
        var auth = options.Value.Auth;
        var now = clock.GetUtcNow();
        var (accessToken, expires) = CreateAccess(user, deviceId, now);

        // The refresh token is derived from its id with a server secret, so a successor that was issued but never
        // received can be handed out again without the token ever being stored: only its hash is.
        var refreshId = Guid.CreateVersion7();
        var refresh = Derive(refreshId);
        db.RefreshTokens.Add(new RefreshToken
        {
            Id = refreshId,
            UserId = user.Id,
            DeviceId = deviceId,
            FamilyId = familyId ?? Guid.CreateVersion7(),
            TokenHash = Hash(refresh),
            CreatedAt = now,
            ExpiresAt = now.AddDays(auth.RefreshTokenDays),
        });
        await db.SaveChangesAsync(ct).ConfigureAwait(false);

        return (
            new TokenResponse(
                accessToken,
                refresh,
                expires,
                (int)(expires - now).TotalSeconds,
                UserId.From(user.Id),
                deviceId is { } d ? DeviceId.From(d) : null),
            refreshId);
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
    public async Task<TokenResponse> RefreshAsync(string presented, string clientAddress, CancellationToken ct)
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
            // Within the grace it gets the successor it was given the first time, so the family stays one chain;
            // later reuse means the token leaked and the family is revoked.
            var grace = TimeSpan.FromSeconds(options.Value.Auth.RefreshReuseGraceSeconds);
            if (token.UsedAt is { } usedAt && now - usedAt > grace)
            {
                await RevokeFamilyAsync(token.FamilyId, now, ct).ConfigureAwait(false);
                await tx.CommitAsync(ct).ConfigureAwait(false);
                return null;
            }

            // Inside the grace a replay is allowed, but not unnoticed: a thief of one refresh token would otherwise get the
            // newest token every cycle for as long as it kept presenting the one before. Each replay is counted and logged,
            // and the family is revoked when there are more than a lost response can explain or one comes from an address
            // other than the one the rotation came from.
            if (token.UsedAt is not null)
            {
                var limit = options.Value.Auth.RefreshReplayLimit;
                var elsewhere = token.RotatedFromAddress is { } original && !string.Equals(original, clientAddress, StringComparison.Ordinal);
                if (elsewhere || token.ReplayCount + 1 > limit)
                {
                    logger.LogWarning(
                        "Refresh token replay refused and its family revoked: device {DeviceId}, address {Address}, replay {Replay} of at most {Limit}, from the rotation's own address {SameAddress}",
                        token.DeviceId,
                        clientAddress,
                        token.ReplayCount + 1,
                        limit,
                        !elsewhere);
                    await RevokeFamilyAsync(token.FamilyId, now, ct).ConfigureAwait(false);
                    await tx.CommitAsync(ct).ConfigureAwait(false);
                    return null;
                }

                logger.LogWarning(
                    "Refresh token shown again inside the grace: device {DeviceId}, address {Address}, replay {Replay} of at most {Limit}",
                    token.DeviceId,
                    clientAddress,
                    token.ReplayCount + 1,
                    limit);
                await db.RefreshTokens
                    .Where(t => t.Id == token.Id)
                    .ExecuteUpdateAsync(
                        u => u.SetProperty(t => t.ReplayCount, t => t.ReplayCount + 1).SetProperty(t => t.LastReplayAt, now),
                        ct)
                    .ConfigureAwait(false);
            }

            var user = await users.FindByIdAsync(token.UserId.ToString("D")).ConfigureAwait(false);
            if (user is null || await users.IsLockedOutAsync(user).ConfigureAwait(false))
            {
                await RevokeFamilyAsync(token.FamilyId, now, ct).ConfigureAwait(false);
                await tx.CommitAsync(ct).ConfigureAwait(false);
                return null;
            }

            if (token.UsedAt is not null)
            {
                // Once a token has been rotated, the only answer inside the grace is the successor it already has. If that
                // cannot be reproduced (the chain was revoked or expired), nothing new is minted: a second successor would
                // fork the family into two live chains that reuse detection can no longer tell apart.
                var same = await SameSuccessorAsync(token, user, now, ct).ConfigureAwait(false);
                await tx.CommitAsync(ct).ConfigureAwait(false);
                return same;
            }

            await db.RefreshTokens
                .Where(t => t.Id == token.Id)
                .ExecuteUpdateAsync(s => s.SetProperty(t => t.UsedAt, now).SetProperty(t => t.RotatedFromAddress, clientAddress), ct)
                .ConfigureAwait(false);

            if (token.DeviceId is { } deviceId)
            {
                await TouchDeviceAsync(deviceId, now, ct).ConfigureAwait(false);
            }

            var (response, successorId) = await IssueCoreAsync(user, token.DeviceId, token.FamilyId, ct).ConfigureAwait(false);
            await db.RefreshTokens
                .Where(t => t.Id == token.Id)
                .ExecuteUpdateAsync(s => s.SetProperty(t => t.SuccessorId, (Guid?)successorId), ct)
                .ConfigureAwait(false);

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

    /// <summary>
    /// The newest live token of the chain a rotated token led to, as a response with a fresh access token, or null if
    /// that cannot be reproduced (the chain is gone or revoked, or the signing key changed since it was issued).
    /// </summary>
    private async Task<TokenResponse?> SameSuccessorAsync(RefreshToken rotated, AppUser user, DateTimeOffset now, CancellationToken ct)
    {
        var current = rotated;
        for (var hop = 0; hop < 5 && current.SuccessorId is { } next; hop++)
        {
            current = await db.RefreshTokens.AsNoTracking().SingleOrDefaultAsync(t => t.Id == next, ct).ConfigureAwait(false) ?? current;
            if (current.Id != next)
            {
                return null;
            }
        }

        if (ReferenceEquals(current, rotated) || current.RevokedAt is not null || current.ExpiresAt <= now)
        {
            return null;
        }

        // Derived with the key that was current when the successor was issued, which after a rotation is the previous one.
        var derived = DerivationKeys()
            .Select(key => Derive(current.Id, key))
            .FirstOrDefault(candidate => string.Equals(Hash(candidate), current.TokenHash, StringComparison.Ordinal));
        if (derived is null)
        {
            return null;
        }

        var (jwt, expires) = CreateAccess(user, current.DeviceId, now);
        return new TokenResponse(
            jwt,
            derived,
            expires,
            (int)(expires - now).TotalSeconds,
            UserId.From(user.Id),
            current.DeviceId is { } d ? DeviceId.From(d) : null);
    }

    public Task TouchDeviceAsync(Guid deviceId, DateTimeOffset now, CancellationToken ct) =>
        db.Devices.Where(d => d.Id == deviceId).ExecuteUpdateAsync(s => s.SetProperty(d => d.LastSeenAt, now), ct);

    private Task<int> RevokeFamilyAsync(Guid familyId, DateTimeOffset now, CancellationToken ct) =>
        db.RefreshTokens
            .Where(t => t.FamilyId == familyId && t.RevokedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.RevokedAt, now), ct);

    /// <summary>
    /// The refresh token for a row: its id and a keyed hash of it. Unguessable without the signing key, and the same
    /// every time it is derived, so a replay inside the grace can return the successor it first returned.
    /// </summary>
    private string Derive(Guid id) => Derive(id, keys.RefreshDerivation[0]);

    private IEnumerable<SymmetricSecurityKey> DerivationKeys() => keys.RefreshDerivation;

    private static string Derive(Guid id, SymmetricSecurityKey key)
    {
        var bytes = id.ToByteArray();
        var mac = HMACSHA256.HashData(key.Key, bytes);
        return Base64Url.EncodeToString(bytes) + "." + Base64Url.EncodeToString(mac);
    }

    private static string Hash(string token) =>
        Convert.ToHexStringLower(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(token)));

    private static ApiException Unauthorized() => new(ErrorCodes.Unauthorized, "The refresh token is not valid.");
}
