using Drive.Contracts;

namespace Drive.Client;

/// <summary>Tuning for <see cref="DriveApiClient"/>. The defaults suit a person on a normal connection.</summary>
public sealed class DriveClientOptions
{
    /// <summary>Sent as <c>Drive-Client-Version</c> on every request.</summary>
    public string ClientVersion { get; set; } = DriveVersion.Current;

    /// <summary>Limit for an ordinary call, including reading its response.</summary>
    public TimeSpan RequestTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Limit for a chunk upload, and for each wait on a chunk download. A download may take longer
    /// than this in total; it fails only if no bytes arrive for this long.
    /// </summary>
    public TimeSpan TransferTimeout { get; set; } = TimeSpan.FromMinutes(2);

    /// <summary>
    /// Limit for the batch calls (create, lease, declare, commit). A batch of hundreds of items can legitimately
    /// take longer than an ordinary call: the server takes one write per mount at a time, so a batch can wait for
    /// the mount lock (the server answers 503 with Retry-After when that wait runs out) before it works. This sits
    /// well above that wait. Inside the client a batch is retried only when that is safe: after a 503 that carries Retry-After, and
    /// after a failure that happened before the request was sent. A batch that timed out is not repeated (it may have been
    /// applied) and surfaces as a <see cref="DriveConnectionException"/> with <c>IsTimeout</c> set; the engine owns backoff and
    /// batch size from there.
    /// </summary>
    public TimeSpan BatchTimeout { get; set; } = TimeSpan.FromMinutes(3);

    /// <summary>How long the server holds a change feed request open. It is a contract constant; tests shrink it.</summary>
    public TimeSpan LongPollHold { get; set; } = TimeSpan.FromSeconds(DriveLimits.LongPollSeconds);

    /// <summary>Extra time on top of <see cref="LongPollHold"/> before the client gives up on the call.</summary>
    public TimeSpan LongPollGrace { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>Tries per idempotent call, counting the first.</summary>
    public int MaxAttempts { get; set; } = 3;

    /// <summary>The first retry waits about this long; each later one doubles it.</summary>
    public TimeSpan RetryBaseDelay { get; set; } = TimeSpan.FromMilliseconds(500);

    /// <summary>No retry waits longer than this, even when the server asks for more.</summary>
    public TimeSpan RetryMaxDelay { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// How long to wait for another process (the CLI or the service) to finish refreshing the shared session
    /// before giving up. A refresh is one request, so this only needs to outlast <see cref="RequestTimeout"/>.
    /// </summary>
    public TimeSpan RefreshLockTimeout { get; set; } = TimeSpan.FromSeconds(40);

    /// <summary>An access token this close to expiry is refreshed before use rather than after a 401.</summary>
    public TimeSpan RefreshSkew { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Told when the session's state changes: signed out (no stored tokens), expired (the server refused the
    /// refresh token) or active again. The daemon uses it to say why nothing is syncing. It is called inline
    /// on the failing call's thread, so it must not block or throw.
    /// </summary>
    public Action<SessionState, string?>? SessionObserver { get; set; }

    internal void Validate()
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ClientVersion);
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxAttempts, 1);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(RequestTimeout, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(TransferTimeout, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(BatchTimeout, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(LongPollHold, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThan(RetryBaseDelay, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThan(RetryMaxDelay, TimeSpan.Zero);
    }
}

/// <summary>Whether the client currently holds a working session.</summary>
public enum SessionState
{
    /// <summary>There are no stored tokens.</summary>
    SignedOut = 0,

    /// <summary>The server refused the stored refresh token; signing in again is the only way forward.</summary>
    Expired = 1,

    /// <summary>An authenticated call has succeeded.</summary>
    Active = 2,
}
