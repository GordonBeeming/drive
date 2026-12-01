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
}

public sealed class RateLimitOptions
{
    /// <summary>Requests per minute for one user and device.</summary>
    public int PermitPerMinute { get; set; } = 1200;

    /// <summary>Requests per minute for one address on the anonymous token routes.</summary>
    public int AnonymousPermitPerMinute { get; set; } = 30;
}

public sealed class StorageOptions
{
    public string Container { get; set; } = "drive";

    public int NetworkTimeoutSeconds { get; set; } = 30;

    public int MaxRetries { get; set; } = 3;
}
