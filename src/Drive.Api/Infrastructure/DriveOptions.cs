using Drive.Contracts;

namespace Drive.Api.Infrastructure;

/// <summary>Settings under the <c>Drive</c> configuration section.</summary>
public sealed class DriveOptions
{
    public const string SectionName = "Drive";

    public AuthOptions Auth { get; set; } = new();

    public RateLimitOptions RateLimit { get; set; } = new();

    public StorageOptions Storage { get; set; } = new();

    /// <summary>Clients below this version get <c>426 client_too_old</c>. Empty disables the check.</summary>
    public string MinimumClientVersion { get; set; } = "0.1.0";

    /// <summary>How long a lease lasts before it must be renewed.</summary>
    public int LeaseHours { get; set; } = 24;

    /// <summary>
    /// How long a write waits for its mount's lock before answering 503 with <c>concurrent_update</c> and a retry hint,
    /// instead of running into the SQL command timeout and surfacing as no answer at all. A caller's worst case for one
    /// batch call is this wait plus the hold of its own transaction.
    /// </summary>
    public int MountLockWaitSeconds { get; set; } = 10;

    /// <summary>How long a change feed request is held open. Never above <see cref="DriveLimits.LongPollSeconds"/>.</summary>
    public int LongPollSeconds { get; set; } = DriveLimits.LongPollSeconds;

    /// <summary>
    /// How often a held feed request re-checks the database. The in-process signal wakes it at once for
    /// changes made on this replica; the re-check covers changes made on any other.
    /// </summary>
    public int LongPollRecheckMilliseconds { get; set; } = 2000;
}

public sealed class AuthOptions
{
    public const int MinimumKeyBytes = 32;

    public string Issuer { get; set; } = "drive-api";

    public string Audience { get; set; } = "drive";

    /// <summary>Current HMAC key, base64 or plain text of at least 32 bytes. In Azure this is a Key Vault reference.</summary>
    public string? SigningKey { get; set; }

    /// <summary>The key before the last rotation. Tokens it signed stay valid until they expire, so rotation needs no deploy.</summary>
    public string? PreviousSigningKey { get; set; }

    public int AccessTokenMinutes { get; set; } = 15;

    public int RefreshTokenDays { get; set; } = 60;

    /// <summary>
    /// After a refresh token is rotated, presenting it again within this many seconds is taken as a lost response (a
    /// device that slept mid-refresh, or two processes racing) and gets a fresh token instead of revoking the family.
    /// Later reuse revokes the family.
    /// </summary>
    public int RefreshReuseGraceSeconds { get; set; } = 60;

    /// <summary>
    /// How many times a rotated token may be shown again inside the grace. A lost response needs the client's retries
    /// minus the first attempt, which is two with its default of three attempts. One more than that is a second holder of
    /// the token, so the family is revoked.
    /// </summary>
    public int RefreshReplayLimit { get; set; } = 2;

    /// <summary>
    /// Key the refresh tokens are derived from, base64 or plain text of at least 32 bytes. Optional: when unset the signing
    /// keys are used, which means anyone holding the signing key and the row ids can compute every live refresh token. Set
    /// it, and keep the one before a change in <see cref="PreviousRefreshDerivationKey"/> while a grace window may still be open.
    /// </summary>
    public string? RefreshDerivationKey { get; set; }

    /// <summary>The derivation key before the last change.</summary>
    public string? PreviousRefreshDerivationKey { get; set; }
}

public sealed class RateLimitOptions
{
    /// <summary>Requests per minute for one signed-in user and device. Sized so a bulk sync over the batch routes is never throttled.</summary>
    public int PermitPerMinute { get; set; } = 6000;

    /// <summary>Requests per minute for one client address on login and logout.</summary>
    public int AnonymousPermitPerMinute { get; set; } = 30;

    /// <summary>
    /// Refresh requests per minute for one client address. Generous: many devices can share an address, and a
    /// device whose access token lapsed refreshes once. The real brake is <see cref="RefreshPermitPerToken"/>.
    /// </summary>
    public int RefreshPermitPerAddress { get; set; } = 600;

    /// <summary>Refresh requests per minute presenting one token, counted by a hash of it.</summary>
    public int RefreshPermitPerToken { get; set; } = 10;

    /// <summary>
    /// Requests per minute for one address on routes that need a token but arrived without a valid one. A device
    /// with a lapsed token makes one such request before it refreshes, so this is far above the login limit.
    /// </summary>
    public int UnauthenticatedPermitPerMinute { get; set; } = 600;

    /// <summary>
    /// Addresses or CIDR ranges whose <c>CF-Connecting-IP</c> header is believed, such as the subnet the tunnel
    /// connects from. A request from any other peer is keyed on its own address and the header is ignored, so the
    /// header cannot be used to dodge the limits.
    /// </summary>
    public List<string> TrustedProxies { get; set; } = [];

    /// <summary>
    /// Change-feed requests one device may hold open on one mount at once. A device needs one; the second covers the
    /// moment its old connection is still being torn down when it reconnects. More are refused with 429 and a retry hint.
    /// </summary>
    public int LongPollsPerDeviceAndMount { get; set; } = 2;

    /// <summary>
    /// Change-feed requests held open at once in this process, whoever holds them. Each held request asks the database
    /// about its mount every <c>LongPollRecheckMilliseconds</c>, so this bounds that background load. It is per replica:
    /// the API keeps no shared state, so with three replicas the whole deployment holds up to three times this many.
    /// </summary>
    public int LongPollsInFlight { get; set; } = 200;
}

public sealed class StorageOptions
{
    public string Container { get; set; } = "drive";

    public int NetworkTimeoutSeconds { get; set; } = 30;

    public int MaxRetries { get; set; } = 3;
}
