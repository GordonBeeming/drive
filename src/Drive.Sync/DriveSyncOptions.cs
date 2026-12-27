using Drive.Contracts;
using Drive.Sync.Rules;

namespace Drive.Sync;

/// <summary>Settings for the sync daemon.</summary>
public sealed class DriveSyncOptions
{
    /// <summary>Where the state database, lock file, control socket and per-mount adapter state live.</summary>
    public string StateDirectory { get; set; } = string.Empty;

    /// <summary>This machine's name, used in conflict copy names.</summary>
    public string DeviceName { get; set; } = string.Empty;

    /// <summary>
    /// This device's id when it is already known. When null the daemon asks the API who it is signed in as; the
    /// token carries the device.
    /// </summary>
    public DeviceId? DeviceId { get; set; }

    /// <summary>The rules a new attachment starts with.</summary>
    public RuleSet DefaultRules { get; set; } = RuleSet.Defaults;

    /// <summary>Uploads and downloads that run at once per mount.</summary>
    public int TransferConcurrency { get; set; } = 4;

    /// <summary>Chunks fetched at once for one download.</summary>
    public int DownloadParallelism { get; set; } = 4;

    /// <summary>How long a file must be unchanged before it is uploaded.</summary>
    public TimeSpan QuietPeriod { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>First retry delay; each failure doubles it, with jitter, up to <see cref="BackoffCap"/>.</summary>
    public TimeSpan BackoffInitial { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>Longest retry delay.</summary>
    public TimeSpan BackoffCap { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>Failures (other than being offline) before a transfer moves to the failed list.</summary>
    public int MaxAttempts { get; set; } = 8;

    /// <summary>How often the cold-after pass runs.</summary>
    public TimeSpan ColdSweepInterval { get; set; } = TimeSpan.FromMinutes(15);

    /// <summary>How often the leases of hot files are checked for renewal. Each pass is jittered by up to a fifth.</summary>
    public TimeSpan LeaseRenewInterval { get; set; } = TimeSpan.FromMinutes(30);

    /// <summary>A hot file's lease is renewed once it lapses within this long. Must be well over the renew interval.</summary>
    public TimeSpan LeaseRenewBefore { get; set; } = TimeSpan.FromHours(8);

    /// <summary>Most nodes in one batch lease request, at most <see cref="DriveLimits.LeaseBatchMax"/>.</summary>
    public int LeaseBatchSize { get; set; } = 200;

    /// <summary>
    /// Local deletions are held for confirmation (<c>drive confirm-deletes</c>) when together they would delete at least
    /// this many nodes and at least half of the mount. An ordinary <c>rm -rf some-folder</c> stays under it and syncs.
    /// </summary>
    public int BulkDeleteMinimum { get; set; } = 100;

    /// <summary>
    /// How long local deletions wait for more of them before they are judged together. One <c>rm -rf</c> reaches the
    /// engine as many events; judging each on its own would let a mass deletion through a piece at a time.
    /// </summary>
    public TimeSpan DeleteSettlePeriod { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>How often a mount whose folder is missing, or whose deletions are held, looks again.</summary>
    public TimeSpan RootRecheckInterval { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>Maximum time a new attach waits for its platform view to become ready.</summary>
    public TimeSpan InitialAttachTimeout { get; set; } = TimeSpan.FromSeconds(45);

    /// <summary>Whether to listen on the control socket.</summary>
    public bool EnableControlServer { get; set; } = true;

    /// <summary>Where a control socket goes when the state directory's path is too long for one. Tests override it.</summary>
    internal string? SocketFallbackRoot { get; set; }

    /// <summary>Overrides the clock, for tests.</summary>
    public TimeProvider TimeProvider { get; set; } = TimeProvider.System;

    internal void Validate()
    {
        if (string.IsNullOrWhiteSpace(StateDirectory))
        {
            throw new InvalidOperationException("DriveSyncOptions.StateDirectory is required.");
        }

        if (string.IsNullOrWhiteSpace(DeviceName))
        {
            throw new InvalidOperationException("DriveSyncOptions.DeviceName is required.");
        }

        if (TransferConcurrency < 1 || DownloadParallelism < 1 || MaxAttempts < 1)
        {
            throw new InvalidOperationException("Concurrency and attempt limits must be at least 1.");
        }

        if (BulkDeleteMinimum < 1 || RootRecheckInterval <= TimeSpan.Zero || DeleteSettlePeriod < TimeSpan.Zero || InitialAttachTimeout <= TimeSpan.Zero)
        {
            throw new InvalidOperationException(
                "BulkDeleteMinimum must be at least 1, RootRecheckInterval and InitialAttachTimeout must be positive and DeleteSettlePeriod not negative.");
        }

        if (LeaseBatchSize is < 1 or > DriveLimits.LeaseBatchMax)
        {
            throw new InvalidOperationException($"LeaseBatchSize must be 1 to {DriveLimits.LeaseBatchMax}.");
        }
    }
}
