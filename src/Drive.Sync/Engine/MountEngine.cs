using System.Collections.Concurrent;
using Drive.Contracts;
using Drive.Contracts.Client;
using Drive.Contracts.Errors;
using Drive.Contracts.Mounts;
using Drive.Contracts.Nodes;
using Drive.Contracts.Sync;
using Drive.Sync.Chunking;
using Drive.Sync.Control;
using Drive.Sync.Platform;
using Drive.Sync.Rules;
using Drive.Sync.State;
using Microsoft.Extensions.Logging;

namespace Drive.Sync.Engine;

/// <summary>
/// The sync engine for one attached mount. It owns the mount's slice of the state store, drives one adapter, and
/// runs four loops: the change feed, the debounced local events, the transfer dispatcher and the cold-after pass.
/// Everything that changes the tree (applying a feed page, reconciling a local path, a rename) holds
/// <c>_treeLock</c>, so the adapter and the node rows never disagree about a path for longer than one step.
/// Network transfers run outside the lock.
/// </summary>
internal sealed partial class MountEngine : ILocalEventSink, IAsyncDisposable
{
    private readonly SyncContext _ctx;
    private readonly IPlatformAdapter _adapter;
    private readonly ILogger _log;
    private readonly bool _wasBootstrapped;
    private readonly bool _isInitialAttach;
    private readonly FastCdcChunker _chunker = new();
    private readonly SemaphoreSlim _treeLock = new(1, 1);
    private readonly SemaphoreSlim _slots;

    /// <summary>Slots for what a person is waiting on (an open), so background transfers never queue it.</summary>
    private readonly SemaphoreSlim _interactiveSlots = new(4);
    private readonly Signal _eventSignal = new();
    private readonly Signal _workSignal = new();
    private readonly Signal _doneSignal = new();
    private readonly object _busyLock = new();
    private readonly HashSet<NodeId> _busy = [];
    private readonly ConcurrentDictionary<NodeId, byte> _revokedWhileBusy = new();

    /// <summary>The version number each running hydration is fetching, so the feed's notice of that very version is not taken for a newer one.</summary>
    private readonly ConcurrentDictionary<NodeId, long> _hydratingVersion = new();
    private readonly ConcurrentDictionary<NodeId, SemaphoreSlim> _hydrationGates = new();

    /// <summary>How many times each rename has found its name taken while another queued operation might free it.</summary>
    private readonly ConcurrentDictionary<long, int> _renameWaits = new();

    /// <summary>How many lease grants this engine has received per file since it started.</summary>
    private readonly ConcurrentDictionary<NodeId, long> _grants = new();
    private readonly ConcurrentDictionary<ContentHash, Task> _sending = new();
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _adapterStarting = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _adapterStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly ChunkDownloader _downloader;

    private CancellationTokenSource? _cts;
    private Task? _run;
    private volatile RuleMatcher _rules;
    private RuleSet _ruleSet;
    private volatile string _state = "starting";
    private volatile string? _error;
    private volatile MountRole _role = MountRole.Owner;
    private volatile bool _signedOut;
    private volatile StartupScan? _startupScan;

    // The API runs every write to a mount one at a time, holding the mount's row for the whole transaction, so two
    // batches sent at once make the second wait inside the server until its own 30 second command timeout. The engine
    // therefore sends one write at a time per mount and waits its turn here, where a wait costs nothing. How many items
    // go in one call follows how long the last one took, so a busy server gets calls it can answer in seconds.
    private readonly WriteGate _mountWrites = new();
    private int _batchCap = 200;
    private Task _treeChain = Task.CompletedTask;

    // Set while the adapter's view of the mount was reset: missing paths are put back, never deleted.
    private bool _viewReset;

    public MountEngine(SyncContext ctx, AttachmentRow attachment, IPlatformAdapter adapter, bool isInitialAttach = false)
    {
        _ctx = ctx;
        _adapter = adapter;
        _wasBootstrapped = attachment.Bootstrapped;
        _isInitialAttach = isInitialAttach;
        MountId = attachment.MountId;
        MountName = attachment.MountName;
        LocalPath = attachment.LocalPath;
        RootId = attachment.RootNodeId;
        _ruleSet = attachment.Rules.WithDefaults();
        _rules = new RuleMatcher(_ruleSet);
        _log = ctx.LoggerFactory.CreateLogger($"Drive.Sync.Mount.{attachment.MountName}");
        _slots = new SemaphoreSlim(ctx.Options.TransferConcurrency);
        _downloader = new ChunkDownloader(ctx.Api, ctx.Options.DownloadParallelism);
        ctx.Store.UseNameKeys(MountId, adapter.NameKey);
        ctx.Store.UseNormalizationFolding(MountId, () => adapter.FoldsNormalization);
    }

    public MountId MountId { get; }

    public string MountName { get; }

    public string LocalPath { get; }

    public NodeId RootId { get; }

    /// <summary>Completes once the mount has caught up with the server and scanned the local tree.</summary>
    public Task Ready => _ready.Task;

    /// <summary>Signals the end of server catch-up, when the provider startup budget can begin.</summary>
    public Task AdapterStarting => _adapterStarting.Task;

    /// <summary>Completes when the platform adapter has started successfully.</summary>
    public Task AdapterStarted => _adapterStarted.Task;

    /// <summary>The adapter this mount drives.</summary>
    public IPlatformAdapter Adapter => _adapter;

    /// <summary>Paths of files whose edits have not been uploaded.</summary>
    public IReadOnlyList<string> UnsyncedPaths() =>
        [.. new[] { NodeState.Dirty, NodeState.Uploading, NodeState.Conflict }
            .SelectMany(state => Store.ListByState(MountId, state))
            .Select(PathOf)
            .Order(StringComparer.Ordinal)];

    public string State => _state;

    public string? Error => _error;

    private bool IsReader => _role == MountRole.Reader;

    internal StateStore Store => _ctx.Store;

    private IDriveApi Api => _ctx.Api;

    /// <summary>Starts the mount's background work.</summary>
    public void Start()
    {
        if (_cts is not null)
        {
            throw new InvalidOperationException("The mount is already started.");
        }

        _cts = new CancellationTokenSource();
        _run = Task.Run(() => RunAsync(_cts.Token));
    }

    /// <summary>Stops everything gracefully. Queued transfers stay in the state store for the next start.</summary>
    public async Task StopAsync()
    {
        _state = "stopping";
        if (_cts is not null)
        {
            await _cts.CancelAsync().ConfigureAwait(false);
        }

        if (_run is not null)
        {
            await _run.ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        await _adapter.DisposeAsync().ConfigureAwait(false);
        _cts?.Dispose();
    }

    // ---- ILocalEventSink ----

    public bool IsIgnored(string path) => _rules.IsIgnored(path);

    public async Task ReportAsync(LocalEvent localEvent, CancellationToken cancellationToken)
    {
        NoteRetentionChange(localEvent.Path);
        if (localEvent.OldPath is { } oldPath)
        {
            NoteRetentionChange(oldPath);
        }

        switch (localEvent.Kind)
        {
            case LocalEventKind.OpenedCold:
                await PullAsync(localEvent.Path, wait: true, cancellationToken, fromPlatform: true).ConfigureAwait(false);
                break;

            case LocalEventKind.Accessed:
                {
                    var node = Store.FindByPath(MountId, RootId, localEvent.Path);
                    if (node is not null)
                    {
                        Store.Touch(MountId, node.NodeId, _ctx.NowMs);
                    }

                    break;
                }

            case LocalEventKind.Renamed when localEvent.OldPath is not null:
                lock (_eventLock)
                {
                    _pendingRenames.Enqueue((localEvent.OldPath, localEvent.Path));
                }

                _eventSignal.Set();
                break;

            default:
                QueuePath(localEvent.Path);
                break;
        }
    }

    // ---- lifecycle ----

    private async Task RunAsync(CancellationToken ct)
    {
        try
        {
            await RetryDiskAsync("restore the queue", () =>
            {
                Store.BackfillNameKeys(MountId);
                Store.RecoverAfterRestart(MountId);
                BackfillUnshown();
                return Task.CompletedTask;
            }, ct).ConfigureAwait(false);

            // Nothing is read from the local tree until the adapter vouches for it: a missing or replaced root would
            // otherwise look like the user deleting everything.
            await PrepareRootAsync(ct).ConfigureAwait(false);

            // Interrupted transitions are finished before anything interprets a missing path.
            await RetryForeverAsync("resume conflicts", ResumeConflictsAsync, ct).ConfigureAwait(false);
            await RetryForeverAsync("catch up", EnsureBootstrappedAsync, ct).ConfigureAwait(false);
            _adapterStarting.TrySetResult();
            await RetryAdapterStartAsync(ct).ConfigureAwait(false);
            await RetryForeverAsync("show files no longer ignored", ShowUnshownAsync, ct).ConfigureAwait(false);

            if (_wasBootstrapped && !_viewReset)
            {
                _startupScan = BeginStartupScan();
                MarkAvailable();
            }
            else
            {
                await RetryForeverAsync("scan local tree", ScanAtStartupAsync, ct).ConfigureAwait(false);
                if (_viewReset)
                {
                    await _adapter.EstablishRootAsync(ct).ConfigureAwait(false);
                    _viewReset = false;
                    _log.LogInformation("Rebuilt the local records of {Mount} from the server; nothing was deleted.", MountName);
                }

                MarkAvailable();
                _ready.TrySetResult();
            }

            await Task.WhenAll(
                Task.Run(() => SuperviseAsync("change feed", FeedLoopAsync, ct), ct),
                Task.Run(() => SuperviseAsync("local changes", RunLocalChangesAsync, ct), ct),
                Task.Run(() => SuperviseAsync("transfers", DispatchLoopAsync, ct), ct),
                Task.Run(() => SuperviseAsync("cold files", MaintenanceLoopAsync, ct), ct),
                Task.Run(() => SuperviseAsync("lease renewal", RenewLoopAsync, ct), ct)).ConfigureAwait(false);
            _ready.TrySetCanceled(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            _ready.TrySetCanceled(ct);
        }
        catch (Exception ex)
        {
            _state = "error";
            _error = Failure.Describe(ex);
            _log.LogError(ex, "The mount stopped working.");
            _ready.TrySetException(ex);
        }
    }

    private async Task RetryAdapterStartAsync(CancellationToken ct)
    {
        var attempt = 0;
        var started = _ctx.Options.TimeProvider.GetTimestamp();
        string? lastRecoveryMessage = null;
        while (true)
        {
            var recovery = _adapter as IPlatformAdapterStartupRecovery;
            CancellationTokenSource? attemptCancellation = null;
            var startupToken = ct;
            if (_isInitialAttach && recovery is not null)
            {
                var remaining = _ctx.Options.InitialAttachTimeout - _ctx.Options.TimeProvider.GetElapsedTime(started);
                if (remaining <= TimeSpan.Zero)
                {
                    throw new SyncRequestException(
                        ControlErrors.Internal,
                        lastRecoveryMessage ?? recovery.StartupTimeoutMessage(initialAttach: true));
                }

                attemptCancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
                attemptCancellation.CancelAfter(remaining);
                startupToken = attemptCancellation.Token;
            }

            try
            {
                await _adapter.StartAsync(this, startupToken).ConfigureAwait(false);
                _adapterStarted.TrySetResult();
                return;
            }
            catch (OperationCanceledException) when (
                attemptCancellation is { IsCancellationRequested: true } && !ct.IsCancellationRequested && recovery is not null)
            {
                throw new SyncRequestException(
                    ControlErrors.Internal,
                    lastRecoveryMessage ?? recovery.StartupTimeoutMessage(initialAttach: true));
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && recovery is not null && recovery.IsKnownStartupFailure(ex))
            {
                var message = recovery.StartupFailureMessage(ex, _isInitialAttach);
                lastRecoveryMessage = message;
                if (!recovery.IsRetryableStartupFailure(ex))
                {
                    throw new SyncRequestException(ControlErrors.Internal, message);
                }

                var remaining = _isInitialAttach
                    ? _ctx.Options.InitialAttachTimeout - _ctx.Options.TimeProvider.GetElapsedTime(started)
                    : Timeout.InfiniteTimeSpan;
                if (_isInitialAttach && remaining <= TimeSpan.Zero)
                {
                    throw new SyncRequestException(ControlErrors.Internal, message);
                }

                _error = message;
                if (recovery.IsUserActionRequired(ex))
                {
                    _state = "error";
                }
                if (attempt == 0)
                {
                    _log.LogWarning(ex, "{Message}", message);
                }

                var delay = Backoff.Delay(attempt++, _ctx.Options.BackoffInitial, _ctx.Options.BackoffCap);
                if (_isInitialAttach)
                {
                    delay = delay < remaining ? delay : remaining;
                }

                await Task.Delay(delay, _ctx.Options.TimeProvider, ct).ConfigureAwait(false);
            }
            finally
            {
                attemptCancellation?.Dispose();
            }
        }
    }

    private void MarkAvailable()
    {
        if (_state != "paused")
        {
            _error = null;
            _state = "ready";
        }
    }

    private async Task RunLocalChangesAsync(CancellationToken ct)
    {
        if (!_ready.Task.IsCompleted)
        {
            // One owner handles full scans and live events, so a partial batch cannot bypass the bulk delete check.
            try
            {
                await ScanAtStartupAsync(ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && Failure.IsPermanent(ex))
            {
                _ready.TrySetException(ex);
                _log.LogError(ex, "The startup scan could not finish.");
            }

            _ready.TrySetResult();
        }

        await EventLoopAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// A mount attached for the first time (or reset) marks its root. One that ran before must find its root as it left
    /// it; while the root is missing, unmarked or another mount's, the mount waits in the error state and looks again
    /// every <see cref="DriveSyncOptions.RootRecheckInterval"/>, so a volume that comes back is picked up by itself.
    /// </summary>
    private async Task PrepareRootAsync(CancellationToken ct)
    {
        var attachment = Store.GetAttachment(MountId) ?? throw new InvalidOperationException("The mount is not attached.");
        if (!attachment.Bootstrapped)
        {
            await _adapter.EstablishRootAsync(ct).ConfigureAwait(false);
            return;
        }

        var logged = false;
        while (true)
        {
            var root = await _adapter.CheckRootAsync(ct).ConfigureAwait(false);
            switch (root.Status)
            {
                case LocalRootStatus.Ready:
                    return;

                case LocalRootStatus.Reset:
                    _viewReset = true;
                    _log.LogWarning("{Detail} Missing paths will be restored as placeholders, not deleted.", root.Detail);
                    return;
            }

            _state = "error";
            _error = root.Status == LocalRootStatus.Missing
                ? $"{root.Detail} Nothing is synced or deleted until it is back."
                : $"{root.Detail} Nothing is synced or deleted. Run `drive reset {MountName}` to rebuild this folder from the server.";
            if (!logged)
            {
                _log.LogError("{Error}", _error);
                logged = true;
            }

            await Task.Delay(_ctx.Options.RootRecheckInterval, _ctx.Options.TimeProvider, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Runs one of the mount's long-lived loops and starts it again, with backoff, if it ever fails. A loop that dies
    /// quietly would leave the mount looking healthy while a part of it stood still, so the failure is put in the
    /// mount's status the moment it happens and cleared when the loop is running again.
    /// </summary>
    private async Task SuperviseAsync(string name, Func<CancellationToken, Task> loop, CancellationToken ct)
    {
        var failures = 0;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await loop(ct).ConfigureAwait(false);
                return;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                var delay = Backoff.Delay(failures++, _ctx.Options.BackoffInitial, _ctx.Options.BackoffCap);
                _log.LogError(ex, "The {Loop} loop failed; restarting it in {Delay}.", name, delay);
                var error = $"{name}: {Failure.Describe(ex)}";
                if (_state == "ready")
                {
                    _error = error;
                    _state = "degraded";
                }

                try
                {
                    await Task.Delay(delay, _ctx.Options.TimeProvider, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    return;
                }

                if (_state == "degraded" && _error == error)
                {
                    _error = null;
                    _state = "ready";
                }
            }
        }
    }

    /// <summary>Runs a startup step, retrying with backoff while the server is unreachable.</summary>
    private async Task RetryForeverAsync(string what, Func<CancellationToken, Task> step, CancellationToken ct)
    {
        var attempt = 0;
        while (true)
        {
            try
            {
                await RetryDiskAsync(what, () => step(ct), ct).ConfigureAwait(false);
                return;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && !Failure.IsPermanent(ex))
            {
                var delay = Backoff.Delay(attempt++, _ctx.Options.BackoffInitial, _ctx.Options.BackoffCap);
                _log.LogWarning(ex, "Could not {Step}; retrying in {Delay}.", what, delay);
                await Task.Delay(delay, _ctx.Options.TimeProvider, ct).ConfigureAwait(false);
            }
        }
    }

    // ---- rules ----

    public RuleSet GetRules() => _ruleSet;

    private readonly Lock _ruleLock = new();

    public RuleSet SetRules(RuleSet update, bool append = false)
    {
        lock (_ruleLock)
        {
            return UpdateRules(update, append);
        }
    }

    private RuleSet UpdateRules(RuleSet update, bool append)
    {
        try
        {
            update.Validate();
        }
        catch (ArgumentOutOfRangeException ex)
        {
            throw new SyncRequestException(Drive.Sync.Control.ControlErrors.BadRequest, ex.Message);
        }

        var merged = append ? _ruleSet.Add(update) : _ruleSet.Merge(update);
        Store.SetRules(MountId, merged);
        _ruleSet = merged;
        _rules = new RuleMatcher(merged);

        // Server nodes the old rules ignored were recorded but never put on disk; those the new rules let through are
        // shown now, not left to read as deleted.
        Interlocked.Exchange(ref _showWanted, 1);
        _eventSignal.Set();
        return merged;
    }

    // ---- helpers shared by the partial files ----

    private string PathOf(NodeRow node) =>
        Store.GetPath(MountId, node.NodeId) ?? throw new InvalidOperationException($"Node {node.NodeId} has no path.");

    private NodeRow? FindByPath(string path) => Store.FindByPath(MountId, RootId, path);

    private static PlaceholderSpec SpecFor(string path, NodeRow node) =>
        new(path, node.Kind, node.Size, node.VersionNumber, node.NodeId);

    private async Task<FileChunks> HashLocalAsync(string path, CancellationToken ct)
    {
        try
        {
            await using var stream = await _adapter.OpenReadAsync(path, ct).ConfigureAwait(false);
            var chunks = await _chunker.ChunkAsync(stream, ct).ConfigureAwait(false);
            // Only a read of the content ends a refusal; other looks at the path succeed while it is still refused.
            ReadableAgain(path);
            return chunks;
        }
        catch (Exception ex) when (ex is not LocalContentUnreadableException && LocalContentUnreadableException.IsRefusal(ex))
        {
            throw new LocalContentUnreadableException(path, ex);
        }
    }

    private static IReadOnlyList<ChunkRef> ToRefs(FileChunks chunks) =>
        chunks.Chunks.Select(c => new ChunkRef(c.Hash, c.Length)).ToList();

    private async Task<T> WithTreeLockAsync<T>(Func<Task<T>> work, CancellationToken ct, bool invalidatesRetention = true)
    {
        await _treeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (invalidatesRetention)
            {
                Interlocked.Increment(ref _retentionRevision);
            }

            return await work().ConfigureAwait(false);
        }
        finally
        {
            _treeLock.Release();
        }
    }

    private Task WithTreeLockAsync(Func<Task> work, CancellationToken ct, bool invalidatesRetention = true) =>
        WithTreeLockAsync(async () =>
        {
            await work().ConfigureAwait(false);
            return 0;
        }, ct, invalidatesRetention);

    private static DriveApiException ApiError(string code) => new(ApiProblem.For(code));

    /// <summary>
    /// Called with a step name between the steps of an operation whose interleaving with another matters
    /// ("evict:released-tree", ...). Tests run the competing operation from it to make that interleaving happen every time.
    /// </summary>
    internal Func<string, CancellationToken, Task>? Steps { get; set; }

    private Task StepAsync(string step, CancellationToken ct) => Steps is { } steps ? steps(step, ct) : Task.CompletedTask;

    /// <summary>
    /// Records a lease the server has just granted, inside the write gate and before anything else can look at it: its
    /// generation, and that a grant happened at all, because a grant of the lease this device already holds carries the
    /// same generation and only the count tells it from no grant.
    /// </summary>
    /// <returns>The file's grant count with this grant included (0 when there was no grant), which names the grant.</returns>
    private long NoteGranted(NodeId nodeId, LeaseInfo? lease)
    {
        if (lease is null)
        {
            return 0;
        }

        var count = _grants.AddOrUpdate(nodeId, 1, (_, previous) => previous + 1);
        if (lease.Generation > 0)
        {
            Store.SetLeaseGeneration(MountId, nodeId, lease.Generation);
        }

        return count;
    }

    /// <summary>
    /// How many hydrations of each file are under way or about to be (an open, a queued download), from before they ask
    /// for the lease until they finish: a grant one of them may still need is never released from under it.
    /// </summary>
    private readonly ConcurrentDictionary<NodeId, int> _leaseUsers = new();

    private void BeginLeaseUse(NodeId nodeId) => _leaseUsers.AddOrUpdate(nodeId, 1, (_, n) => n + 1);

    private void EndLeaseUse(NodeId nodeId)
    {
        var left = _leaseUsers.AddOrUpdate(nodeId, 0, (_, n) => n - 1);
        if (left <= 0)
        {
            _leaseUsers.TryRemove(new KeyValuePair<NodeId, int>(nodeId, left));
        }
    }
}
