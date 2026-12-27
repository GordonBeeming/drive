using System.Collections.Concurrent;
using System.Globalization;
using Drive.Contracts;
using Drive.Contracts.Nodes;
using Drive.Sync.Control;
using Drive.Sync.Platform;
using Drive.Sync.State;
using Microsoft.Extensions.Logging;

namespace Drive.Sync.Engine;

internal sealed partial class MountEngine
{
    private const int MaxEventRetries = 5;
    private const int MaxDeviceLabel = 64;

    private readonly object _eventLock = new();

    // Set when the rules change: nodes they no longer ignore are shown by the event loop.
    private int _showWanted;
    private readonly Dictionary<string, long> _pendingPaths = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _eventRetries = new(StringComparer.Ordinal);
    private readonly Queue<(string Old, string New)> _pendingRenames = new();

    /// <summary>Notes that a path should be looked at once it has been quiet for the quiet period.</summary>
    private void QueuePath(string path, TimeSpan? delay = null)
    {
        if (path.Length == 0 || _rules.IsIgnored(path))
        {
            return;
        }

        var due = _ctx.NowMs + (long)(delay ?? _ctx.Options.QuietPeriod).TotalMilliseconds;
        lock (_eventLock)
        {
            _pendingPaths[path] = due;
        }

        _eventSignal.Set();
    }

    private async Task EventLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var now = _ctx.NowMs;
            if (Interlocked.Exchange(ref _showWanted, 0) == 1)
            {
                try
                {
                    await RetryDiskAsync("show unignored paths", () => ShowUnshownAsync(ct), ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _log.LogWarning(ex, "Could not show the files the rules no longer ignore; trying again.");
                    Interlocked.Exchange(ref _showWanted, 1);
                }

                continue;
            }

            if (TakeScanRequest(now) is { } scan)
            {
                try
                {
                    await RunScanRequestAsync(scan, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    return;
                }

                continue;
            }

            if (_settlingDeletes.Count > 0 && now >= _settlingDueMs && !LookPendingBeforeDeletes(now))
            {
                try
                {
                    await CommitSettledDeletesAsync(ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    return;
                }

                continue;
            }

            long? nextDue = HeldDeletes > 0 ? Interlocked.Read(ref _nextHeldRecheckMs) : null;
            if (_settlingDeletes.Count > 0)
            {
                // After the settle time, the pending events or the hard deadline wake the delete check.
                var settleAt = now >= _settlingDueMs ? _settlingDueMs + (4 * (long)_ctx.Options.DeleteSettlePeriod.TotalMilliseconds) : _settlingDueMs;
                nextDue = nextDue is { } held ? Math.Min(held, settleAt) : settleAt;
            }

            var pass = new DeletePass(confirmed: null, fullScan: false);
            var eventDue = await ReconcilePendingEventsAsync(pass, now, ct).ConfigureAwait(false);
            if (pass.Missing.Count > 0)
            {
                foreach (var (nodeId, missingPath) in pass.Missing)
                {
                    _settlingDeletes[nodeId] = missingPath;
                }

                _settlingDueMs = _ctx.NowMs + (long)_ctx.Options.DeleteSettlePeriod.TotalMilliseconds;
                continue;
            }

            if (_settlingDeletes.Count > 0 && _ctx.NowMs >= _settlingDueMs && !LookPendingBeforeDeletes(_ctx.NowMs))
            {
                continue;
            }

            if (eventDue is { } due)
            {
                nextDue = nextDue is { } previous ? Math.Min(due, previous) : due;
            }

            var wait = nextDue is { } at ? TimeSpan.FromMilliseconds(Math.Max(1, at - now)) : TimeSpan.FromSeconds(1);
            await _eventSignal.WaitAsync(wait, ct).ConfigureAwait(false);
        }
    }

    private async Task<long?> ReconcilePendingEventsAsync(DeletePass pass, long now, CancellationToken ct)
    {
        var renames = new List<(string Old, string New)>();
        var due = new List<string>();
        long? nextDue = null;
        lock (_eventLock)
        {
            while (_pendingRenames.TryDequeue(out var rename))
            {
                renames.Add(rename);
            }

            foreach (var (path, at) in _pendingPaths)
            {
                if (at <= now)
                {
                    due.Add(path);
                }
                else
                {
                    nextDue = nextDue is null ? at : Math.Min(nextDue.Value, at);
                }
            }

            foreach (var path in due)
            {
                _pendingPaths.Remove(path);
            }
        }

        foreach (var (oldPath, newPath) in renames)
        {
            await RunEventAsync(newPath, ("rename", oldPath, newPath), () => ReconcileRenameAsync(oldPath, newPath, ct, pass), ct).ConfigureAwait(false);
        }

        // Parents first, so a new folder is registered before the files in it.
        foreach (var path in due.OrderBy(p => p.Count(c => c == '/')).ThenBy(p => p, StringComparer.Ordinal))
        {
            await RunEventAsync(path, ("path", path), () => ReconcilePathAsync(path, ct, pass), ct).ConfigureAwait(false);
        }

        return nextDue;
    }

    /// <summary>
    /// Whether paths already reported are waiting to be looked at, which comes first: one of them may be the next piece
    /// of the same loss, and judging the deletions without it would let a mass deletion through a piece at a time when
    /// the machine is slow to deliver or look. Waiting is bounded, so a folder that never stops changing still has its
    /// deletions judged.
    /// </summary>
    private bool LookPendingBeforeDeletes(long now)
    {
        var settle = (long)_ctx.Options.DeleteSettlePeriod.TotalMilliseconds;
        if (now >= _settlingDueMs + (4 * settle))
        {
            return false;
        }

        var soon = now + (long)_ctx.Options.QuietPeriod.TotalMilliseconds;
        lock (_eventLock)
        {
            return _pendingRenames.Count > 0 || _pendingPaths.Values.Any(due => due <= soon);
        }
    }

    private async Task CommitSettledDeletesAsync(CancellationToken ct)
    {
        var pass = new DeletePass(confirmed: null, fullScan: false);
        foreach (var (nodeId, path) in _settlingDeletes)
        {
            pass.Missing[nodeId] = path;
        }

        _settlingDeletes.Clear();
        try
        {
            await RetryDiskAsync("settled deletions", () => WithTreeLockAsync(() => CommitPassAsync(pass, ct), ct), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Nothing was deleted; the paths are looked at again.
            _log.LogWarning(ex, "Could not apply {Count} local deletions; looking again.", pass.Missing.Count);
            foreach (var path in pass.Missing.Values)
            {
                QueuePath(path, Backoff.Delay(1, _ctx.Options.BackoffInitial, _ctx.Options.BackoffCap));
            }
        }
    }

    // Paths the platform is refusing to let this engine read, with how many looks were deferred. Warned about once, when the
    // refusal starts; a path that is read again starts over.
    private readonly ConcurrentDictionary<string, int> _unreadable = new(StringComparer.Ordinal);

    /// <summary>Notes that <paramref name="path"/> could not be read and returns how long to wait before looking again.</summary>
    private TimeSpan DeferUnreadable(string path, LocalContentUnreadableException ex)
    {
        var attempts = _unreadable.AddOrUpdate(path, 1, (_, n) => n + 1);
        if (attempts == 1)
        {
            _log.LogWarning(
                ex, "{Path} cannot be read right now; nothing is changed for it and it is looked at again until it can be read.", path);
        }

        return Backoff.Delay(attempts - 1, _ctx.Options.BackoffInitial, _ctx.Options.BackoffCap);
    }

    private void ReadableAgain(string path) => _unreadable.TryRemove(path, out _);

    private async Task RunEventAsync(string path, object operation, Func<Task> work, CancellationToken ct)
    {
        try
        {
            // Keep this event (including the original rename pair) while waiting for a durable replay.
            await RetryDiskAsync(operation, () => WithTreeLockAsync(work, ct, invalidatesRetention: false), ct).ConfigureAwait(false);
            lock (_eventLock)
            {
                _eventRetries.Remove(path);
            }

            await StepAsync("reconciled:" + path, ct).ConfigureAwait(false);
        }
        catch (LocalContentUnreadableException ex)
        {
            // The platform refused the read: nothing is known about the file, so it is neither an edit nor unchanged. It is
            // looked at again later, as long as the refusal lasts, without using up the attempts a real failure gets.
            RequeueLocalEvent(path, operation, DeferUnreadable(path, ex));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            int attempts;
            lock (_eventLock)
            {
                _eventRetries.TryGetValue(path, out attempts);
                _eventRetries[path] = ++attempts;
            }

            if (attempts >= MaxEventRetries)
            {
                _log.LogError(ex, "Giving up on local change at {Path} after {Attempts} attempts; a later change will retry it.", path, attempts);
                lock (_eventLock)
                {
                    _eventRetries.Remove(path);
                }

                ClearDiskPressure(operation);
                return;
            }

            _log.LogWarning(ex, "Could not process local change at {Path}; retrying.", path);
            RequeueLocalEvent(path, operation, Backoff.Delay(attempts, _ctx.Options.BackoffInitial, _ctx.Options.BackoffCap));
        }
    }

    private void RequeueLocalEvent(string path, object operation, TimeSpan delay)
    {
        if (_rules.IsIgnored(path) || !Equals(operation, ("path", path)))
        {
            ClearDiskPressure(operation);
        }

        QueuePath(path, delay);
    }

    // ---- reconcile ----

    /// <summary>
    /// Looks at one path and makes the node rows agree with what is on disk. It decides from the current state of
    /// both sides, never from the kind of event that prompted the look, so duplicate, reordered and echoed events
    /// are harmless. The caller holds the tree lock.
    /// </summary>
    private async Task ReconcilePathAsync(string path, CancellationToken ct, DeletePass? pass, bool traverseNewFolders = true)
    {
        if (path.Length == 0 || _rules.IsIgnored(path))
        {
            return;
        }

        var local = await _adapter.GetStateAsync(path, ct).ConfigureAwait(false);
        if (!local.Exists && local.MovedTo is { } movedTo)
        {
            // What was here has been found at another path by its own mark: a rename, not a delete.
            await ReconcileRenameAsync(path, movedTo, ct, pass, traverseNewFolders).ConfigureAwait(false);
            await ReconcilePathAsync(movedTo, ct, pass, traverseNewFolders).ConfigureAwait(false);
            return;
        }

        var node = FindByPath(path);
        if (node is { State: NodeState.Collided })
        {
            // Whatever is at this path is the sibling this node's name clashes with; none of it is this node's.
            return;
        }

        if (node is null && local.MovedFrom is { } movedFrom)
        {
            await ReconcileRenameAsync(movedFrom, path, ct, pass, traverseNewFolders).ConfigureAwait(false);
            node = FindByPath(path);
        }

        if (node is null && local.NodeId is { } itemId && Store.GetPath(MountId, itemId) is { } previous
            && !_rules.IsIgnored(previous))
        {
            // The catalog can move a cold item before the corresponding event arrives. While the old name is free,
            // carry the engine node to the new path before deciding whether its content changed.
            if (!(await _adapter.GetStateAsync(previous, ct).ConfigureAwait(false)).Exists)
            {
                await ReconcileRenameAsync(previous, path, ct, pass, traverseNewFolders).ConfigureAwait(false);
                node = FindByPath(path);
            }
        }

        if (!local.Exists)
        {
            if (local.Unavailable)
            {
                // Not seen because something on the way cannot be read now: unknown, not deleted.
                _log.LogInformation("{Path} cannot be read right now; leaving it as it is.", path);
                return;
            }

            if (node is not null)
            {
                await HandleLocalMissingAsync(node, path, ct, pass).ConfigureAwait(false);
            }

            return;
        }

        if (node is null)
        {
            await RegisterLocalAsync(path, local, ct, pass, traverseNewFolders).ConfigureAwait(false);
            return;
        }

        if (node.Kind != local.Kind)
        {
            _log.LogWarning("{Path} changed between file and folder; leaving it for the next server change to settle.", path);
            return;
        }

        if (local.NodeId is null)
        {
            _adapter.RecordNodeId(path, node.NodeId);
        }

        if (node.Kind == NodeKind.Folder)
        {
            return;
        }

        if (!local.IsMaterialized)
        {
            if (node.State == NodeState.Hot)
            {
                // The content went back to a placeholder (an evict that finished on disk before the store heard of it).
                Store.InTransaction(() =>
                {
                    Store.SetState(MountId, node.NodeId, NodeState.Placeholder, node.Aux);
                    Store.ReplaceChunks(MountId, node.NodeId, []);
                });
            }

            return;
        }

        if (_viewReset && local.Size == 0 && (node.State == NodeState.Placeholder || (node.State == NodeState.Hot && node.Size > 0)))
        {
            // The adapter forgot its placeholders, so an empty file where the server's file has content is one of them.
            await RestoreMissingAsync(node, path, ct).ConfigureAwait(false);
            return;
        }

        switch (node.State)
        {
            case NodeState.Placeholder:
                await SettleWrittenPlaceholderAsync(node, path, null, ct).ConfigureAwait(false);
                break;

            case NodeState.Hot:
            case NodeState.Dirty:
            case NodeState.Uploading:
                if (local.IsDirty)
                {
                    Store.ObserveLocalSize(MountId, node.NodeId, local.Size);
                    if (node.State == NodeState.Hot)
                    {
                        Store.SetState(MountId, node.NodeId, NodeState.Dirty, node.Aux);
                    }

                    if (Store.ListTransfersForNode(MountId, node.NodeId)
                        .FirstOrDefault(t => t.Kind == TransferKind.Upload && t.State == TransferState.Failed) is { FailedGeneration: { } failedWith }
                        && string.Equals(failedWith, local.Generation, StringComparison.Ordinal))
                    {
                        // Failed for good with this very content: another look at an unchanged file (an echoed or late
                        // event, a scan) would take it off the failed list and fail it again a moment later, over and
                        // over. It stays listed until the file changes or goes, the role changes, or the user retries.
                        return;
                    }

                    Store.Touch(MountId, node.NodeId, _ctx.NowMs);
                    Store.Enqueue(MountId, TransferKind.Upload, node.NodeId, 0, _ctx.NowMs + (long)_ctx.Options.QuietPeriod.TotalMilliseconds);
                    _workSignal.Set();
                }

                break;
        }
    }

    private async Task HandleLocalMissingAsync(NodeRow node, string path, CancellationToken ct, DeletePass? pass)
    {
        if (!Store.IsShown(MountId, node.NodeId))
        {
            // Never put on disk here: its empty path is not the user deleting it. It is shown instead.
            await ShowNodesAsync([node], ct).ConfigureAwait(false);
            return;
        }

        switch (node.State)
        {
            case NodeState.Conflict:
                await ResumeConflictAsync(node, ct).ConfigureAwait(false);
                return;

            case NodeState.Hydrating:
            case NodeState.Collided:
                return;
        }

        await NoteLocalMissingAsync(node, path, ct, pass).ConfigureAwait(false);
    }

    /// <summary>Gives a file or folder the engine has not seen a node of its own, and queues it for upload.</summary>
    private async Task RegisterLocalAsync(string path, LocalState local, CancellationToken ct, DeletePass? pass = null, bool traverseNewFolders = true)
    {
        if (!local.IsMaterialized && local.Kind == NodeKind.File)
        {
            // A placeholder nothing knows about must never be taken for an empty file and uploaded. It is left
            // alone: it holds no content, and a rename that has not been matched to its node yet may still claim it.
            _log.LogWarning("Ignoring a placeholder at {Path} that no node owns.", path);
            return;
        }

        var parentPath = RelPath.Parent(path);
        var parent = FindByPath(parentPath);
        if (parent is null)
        {
            var parentLocal = await _adapter.GetStateAsync(parentPath, ct).ConfigureAwait(false);
            if (!parentLocal.Exists || parentLocal.Kind != NodeKind.Folder)
            {
                return;
            }

            await ReconcilePathAsync(parentPath, ct, pass, traverseNewFolders).ConfigureAwait(false);
            if (FindByPath(path) is not null)
            {
                return;
            }

            parent = FindByPath(parentPath);
            if (parent is null)
            {
                return;
            }
        }

        if (parent.Kind != NodeKind.Folder)
        {
            return;
        }

        var name = RelPath.Name(path);
        if (Store.FindChild(MountId, parent.NodeId, name) is not null)
        {
            return;
        }

        var isFolder = local.Kind == NodeKind.Folder;
        var row = new NodeRow(
            MountId, NodeId.New(), parent.NodeId, name, local.Kind, null, 0, default, 0,
            isFolder ? NodeState.Hot : NodeState.Dirty, false, _ctx.NowMs, 0, null);
        Store.InTransaction(() =>
        {
            Store.UpsertNode(row);
            if (isFolder)
            {
                Store.Enqueue(MountId, TransferKind.CreateFolder, row.NodeId, 0, _ctx.NowMs);
            }
            else
            {
                Store.ObserveLocalSize(MountId, row.NodeId, local.Size);
                Store.Enqueue(
                    MountId, TransferKind.Upload, row.NodeId, 0, _ctx.NowMs + (long)_ctx.Options.QuietPeriod.TotalMilliseconds);
            }
        });
        _adapter.RecordNodeId(path, row.NodeId);
        _workSignal.Set();

        if (isFolder && traverseNewFolders)
        {
            await foreach (var child in _adapter.EnumerateAsync(path, ct).ConfigureAwait(false))
            {
                if (!_rules.IsIgnored(child.Path))
                {
                    await ReconcilePathAsync(child.Path, ct, pass, traverseNewFolders).ConfigureAwait(false);
                }
            }
        }
    }

    private async Task ReconcileRenameAsync(string oldPath, string newPath, CancellationToken ct, DeletePass? pass, bool traverseNewFolders = true)
    {
        if (_rules.IsIgnored(newPath))
        {
            await ReconcilePathAsync(oldPath, ct, pass, traverseNewFolders).ConfigureAwait(false);
            return;
        }

        if (_rules.IsIgnored(oldPath))
        {
            await ReconcilePathAsync(newPath, ct, pass, traverseNewFolders).ConfigureAwait(false);
            return;
        }

        if ((await _adapter.GetStateAsync(oldPath, ct).ConfigureAwait(false)).Exists)
        {
            // The report is stale: something is at the old name again (the engine's own placeholder, usually), so
            // nothing was moved from the node's point of view. Look at each path as it is now.
            await ReconcilePathAsync(oldPath, ct, pass, traverseNewFolders).ConfigureAwait(false);
            await ReconcilePathAsync(newPath, ct, pass, traverseNewFolders).ConfigureAwait(false);
            return;
        }

        // The file really is gone from the old name. Let the adapter carry its marks to the new one now, so what it
        // reports about the new path no longer says "moved" once the node has followed.
        await _adapter.MoveAsync(oldPath, newPath, ct).ConfigureAwait(false);

        var row = FindByPath(oldPath);
        if (row is null)
        {
            await ReconcilePathAsync(newPath, ct, pass, traverseNewFolders).ConfigureAwait(false);
            return;
        }

        var existing = FindByPath(newPath);
        if (existing is not null && existing.NodeId != row.NodeId)
        {
            // Renaming over a file, as an editor's atomic save does: the old name is gone, the target changed.
            await ReconcilePathAsync(oldPath, ct, pass, traverseNewFolders).ConfigureAwait(false);
            await ReconcilePathAsync(newPath, ct, pass, traverseNewFolders).ConfigureAwait(false);
            return;
        }

        var newParentPath = RelPath.Parent(newPath);
        var newParent = FindByPath(newParentPath);
        if (newParent is null)
        {
            await ReconcilePathAsync(newParentPath, ct, pass, traverseNewFolders).ConfigureAwait(false);
            newParent = FindByPath(newParentPath);
        }

        if (newParent is null || newParent.Kind != NodeKind.Folder || newParent.NodeId == row.NodeId)
        {
            await ReconcilePathAsync(oldPath, ct, pass, traverseNewFolders).ConfigureAwait(false);
            return;
        }

        var freed = FreedKey(row.ParentId, row.Name);
        Store.InTransaction(() =>
        {
            Store.SetParentAndName(MountId, row.NodeId, newParent.NodeId, RelPath.Name(newPath));
            Store.Touch(MountId, row.NodeId, _ctx.NowMs);
            if (row.RemoteCreated)
            {
                Store.Enqueue(MountId, TransferKind.Rename, row.NodeId, 3, _ctx.NowMs, freed);
            }
        });
        ScheduleMovedFolder(row);
        _workSignal.Set();
    }

    private sealed class StartupScan(long filesKnownAtStart, bool processLiveEvents)
    {
        private long _filesChecked;
        private volatile string _state = "scanning";
        private volatile string? _error;

        public bool ProcessLiveEvents { get; } = processLiveEvents;

        public bool IsFailed => _state == "failed";

        // Both producers and the scan drain this under the tree lock.
        public HashSet<NodeId> MovedFolders { get; } = [];

        public LocalScanProgress Progress => new(Interlocked.Read(ref _filesChecked), filesKnownAtStart)
        {
            State = _state,
            Error = _error,
        };

        public void FileChecked() => Interlocked.Increment(ref _filesChecked);

        public void BeginAttempt()
        {
            Interlocked.Exchange(ref _filesChecked, 0);
            _error = null;
            _state = "scanning";
        }

        public void FailAttempt(Exception ex)
        {
            _error = Failure.Describe(ex);
            _state = Failure.IsPermanent(ex) ? "failed" : "retrying";
        }
    }

    private StartupScan BeginStartupScan() => new(Store.FileTotals(MountId).Values.Sum(t => t.Count), _wasBootstrapped && !_viewReset);

    private void ScheduleMovedFolder(NodeRow row)
    {
        if (row.Kind == NodeKind.Folder && _startupScan is { ProcessLiveEvents: true, IsFailed: false } scan)
        {
            scan.MovedFolders.Add(row.NodeId);
        }
    }

    private async Task ScanAtStartupAsync(CancellationToken ct)
    {
        var scan = _startupScan ?? BeginStartupScan();
        scan.BeginAttempt();
        _startupScan = scan;
        try
        {
            await ReconcileTreeAsync(confirmed: null, ct, scan).ConfigureAwait(false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            scan.FailAttempt(ex);
            throw;
        }
        catch (OperationCanceledException)
        {
            _startupScan = null;
            throw;
        }
    }

    /// <summary>
    /// Walks the local tree and the stored tree together, so changes made while the daemon was off are found. The walk
    /// is one pass: what it finds missing is deleted at the end, together, unless the bulk check holds it (or
    /// <paramref name="confirmed"/> names the held set the user confirmed). Returns how many nodes were deleted.
    /// </summary>
    private async Task<int> ReconcileTreeAsync(HashSet<NodeId>? confirmed, CancellationToken ct, StartupScan? scan = null)
    {
        var pass = new DeletePass(confirmed, fullScan: true);
        var folders = new Stack<NodeId>();
        folders.Push(RootId);
        await WalkTreeAsync(folders, pass, scan, ct).ConfigureAwait(false);
        if (scan is { ProcessLiveEvents: true })
        {
            // Events can report losses in folders already visited. Include them in the same delete judgement.
            await ReconcilePendingEventsAsync(pass, _ctx.NowMs, ct).ConfigureAwait(false);
            if (pass.Missing.Count > 0)
            {
                var settle = _ctx.Options.DeleteSettlePeriod;
                var quiet = _ctx.Options.QuietPeriod;
                var interval = settle >= quiet ? settle : quiet;
                for (var attempt = 0; attempt < 4; attempt++)
                {
                    await Task.Delay(interval, _ctx.Options.TimeProvider, ct).ConfigureAwait(false);
                    await ReconcilePendingEventsAsync(pass, _ctx.NowMs, ct).ConfigureAwait(false);
                    lock (_eventLock)
                    {
                        if (_pendingRenames.Count == 0 && !_pendingPaths.Values.Any(due => due <= _ctx.NowMs + quiet.TotalMilliseconds))
                        {
                            break;
                        }
                    }
                }
            }
        }

        while (true)
        {
            var applied = await WithTreeLockAsync(async () =>
            {
                var deleted = scan is { MovedFolders.Count: > 0 }
                    ? 0
                    : await CommitPassAsync(pass, ct, scan).ConfigureAwait(false);
                if (scan is { MovedFolders.Count: > 0 })
                {
                    foreach (var folder in scan.MovedFolders)
                    {
                        folders.Push(folder);
                    }

                    scan.MovedFolders.Clear();
                    return (int?)null;
                }

                if (scan is not null)
                {
                    // Close the scan under the same lock that schedules moves, after the last batch.
                    _startupScan = null;
                }

                return deleted;
            }, ct).ConfigureAwait(false);
            if (applied is { } count)
            {
                return count;
            }

            await WalkTreeAsync(folders, pass, scan, ct).ConfigureAwait(false);
        }
    }

    private async Task WalkTreeAsync(Stack<NodeId> folders, DeletePass pass, StartupScan? scan, CancellationToken ct)
    {
        var pathsUntilEvents = 0;
        while (folders.TryPop(out var folderId))
        {
            ct.ThrowIfCancellationRequested();
            if (Store.GetPath(MountId, folderId) is not { } folder || _rules.IsIgnored(folder))
            {
                continue;
            }

            var names = new HashSet<string>(StringComparer.Ordinal);
            await foreach (var entry in _adapter.EnumerateAsync(folder, ct).ConfigureAwait(false))
            {
                if (_rules.IsIgnored(entry.Path))
                {
                    continue;
                }

                names.Add(RelPath.Name(entry.Path));
                await ReconcileScanPathAsync(entry.Path, entry.Kind, pass, scan, ct).ConfigureAwait(false);
                if (scan is { ProcessLiveEvents: true } && ++pathsUntilEvents >= 128)
                {
                    pathsUntilEvents = 0;
                    await ReconcilePendingEventsAsync(pass, _ctx.NowMs, ct).ConfigureAwait(false);
                }
            }

            if (!string.Equals(folder, Store.GetPath(MountId, folderId), StringComparison.Ordinal))
            {
                // A feed or local rename moved the folder after we took its path; look at it under its new name.
                folders.Push(folderId);
                continue;
            }

            foreach (var child in Store.ListChildren(MountId, folderId))
            {
                var path = RelPath.Combine(folder, child.Name);
                if (!names.Contains(child.Name) && child.State != NodeState.Collided && !_rules.IsIgnored(path))
                {
                    await ReconcileScanPathAsync(path, child.Kind, pass, scan, ct).ConfigureAwait(false);
                }
            }

            if (!string.Equals(folder, Store.GetPath(MountId, folderId), StringComparison.Ordinal))
            {
                folders.Push(folderId);
                continue;
            }

            foreach (var child in Store.ListChildren(MountId, folderId))
            {
                if (child.Kind == NodeKind.Folder && child.State != NodeState.Collided
                    && !pass.Missing.ContainsKey(child.NodeId) && !_rules.IsIgnored(RelPath.Combine(folder, child.Name)))
                {
                    folders.Push(child.NodeId);
                }
            }
        }
    }

    private async Task ReconcileScanPathAsync(string path, NodeKind kind, DeletePass pass, StartupScan? scan, CancellationToken ct)
    {
        try
        {
            await WithTreeLockAsync(() => ReconcilePathAsync(path, ct, pass, traverseNewFolders: false), ct).ConfigureAwait(false);
        }
        catch (LocalContentUnreadableException ex) when (scan is { ProcessLiveEvents: true })
        {
            QueuePath(path, DeferUnreadable(path, ex));
        }

        if (kind == NodeKind.File)
        {
            scan?.FileChecked();
        }
    }

    // ---- conflicts ----

    private async Task ResumeConflictsAsync(CancellationToken ct)
    {
        foreach (var row in Store.ListByState(MountId, NodeState.Conflict))
        {
            await WithTreeLockAsync(() => ResumeConflictAsync(row, ct), ct).ConfigureAwait(false);
        }
    }

    private async Task ResumeConflictAsync(NodeRow row, CancellationToken ct)
    {
        var path = PathOf(row);
        var conflictPath = row.Aux ?? await MakeConflictPathAsync(path, ct).ConfigureAwait(false);
        // The feed can advance while the copy is interrupted. Fetch the current version on resume.
        await FinishConflictAsync(row.NodeId, path, conflictPath, null, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// The local file has bytes the server never saw and can no longer take them as a new version. The bytes are kept
    /// beside the file under a conflict name and registered as a new file; the original goes back to a placeholder.
    /// The intended conflict name is stored before anything moves, so a crash at any step is finished on the next start.
    /// </summary>
    private async Task ConflictCopyAsync(NodeRow row, VersionInfo? newer, CancellationToken ct)
    {
        var path = PathOf(row);
        var conflictPath = await MakeConflictPathAsync(path, ct).ConfigureAwait(false);
        Store.InTransaction(() =>
        {
            Store.SetState(MountId, row.NodeId, NodeState.Conflict, conflictPath);
            Store.DeleteQueuedTransfers(MountId, row.NodeId, TransferKind.Upload);
        });
        await FinishConflictAsync(row.NodeId, path, conflictPath, newer, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Finishes a conflict copy from wherever it stopped. The row stays in the conflict state, with the conflict name
    /// recorded, until the placeholder is back at the original path, so a crash at any step resumes here and the
    /// original path is never seen empty with a row that says "placeholder" (which would read as a user deletion).
    /// </summary>
    private async Task FinishConflictAsync(NodeId nodeId, string path, string conflictPath, VersionInfo? newer, CancellationToken ct)
    {
        var source = await _adapter.GetStateAsync(path, ct).ConfigureAwait(false);
        if (source.Exists && source.IsMaterialized)
        {
            await _adapter.MoveAsync(path, conflictPath, ct).ConfigureAwait(false);
        }

        var copy = await _adapter.GetStateAsync(conflictPath, ct).ConfigureAwait(false);
        if (copy.Exists && FindByPath(conflictPath) is null)
        {
            await RegisterLocalAsync(conflictPath, copy, ct).ConfigureAwait(false);
        }

        var row = Store.GetNode(MountId, nodeId);
        if (row is null)
        {
            return;
        }

        if (newer is null)
        {
            try
            {
                newer = (await Api.GetNodeAsync(nodeId, ct).ConfigureAwait(false)).Version;
            }
            catch (Drive.Contracts.Errors.DriveApiException ex) when (ex.Code == Drive.Contracts.Errors.ErrorCodes.NotFound)
            {
                // The server deleted the file while we were editing it; the conflict copy is all that is left.
                Store.DeleteNodes(MountId, [nodeId]);
                return;
            }
        }

        var spec = newer is null
            ? SpecFor(path, row)
            : new PlaceholderSpec(path, NodeKind.File, newer.Size, newer.Number, nodeId);
        await _adapter.MaterializePlaceholderAsync(spec, ct).ConfigureAwait(false);
        Store.InTransaction(() =>
        {
            if (newer is not null)
            {
                Store.SetServerVersion(MountId, nodeId, newer.Id, newer.Number, newer.Hash, newer.Size);
            }

            Store.ReplaceChunks(MountId, nodeId, []);
            Store.SetState(MountId, nodeId, NodeState.Placeholder);
            Store.SetRemoteNewer(MountId, nodeId, null);
        });
    }

    /// <summary>Frees a name that a file the server has not seen holds, so the server's file can take it.</summary>
    private async Task RelocateRowAsConflictAsync(NodeRow row, CancellationToken ct)
    {
        var path = PathOf(row);
        var conflictPath = await MakeConflictPathAsync(path, ct).ConfigureAwait(false);
        if (!_rules.IsIgnored(path))
        {
            await _adapter.MoveAsync(path, conflictPath, ct).ConfigureAwait(false);
        }

        if (row.ParentId is { } parent)
        {
            Store.SetParentAndName(MountId, row.NodeId, parent, RelPath.Name(conflictPath));
            await ReviveCollidedAsync(parent, ct).ConfigureAwait(false);
        }
    }

    /// <summary>Moves something at <paramref name="path"/> that has no node aside, to be registered as a new file.</summary>
    private async Task RelocateUnregisteredAsConflictAsync(string path, CancellationToken ct)
    {
        var conflictPath = await MakeConflictPathAsync(path, ct).ConfigureAwait(false);
        await _adapter.MoveAsync(path, conflictPath, ct).ConfigureAwait(false);
        QueuePath(conflictPath, TimeSpan.Zero);
    }

    private async Task<string> MakeConflictPathAsync(string path, CancellationToken ct)
    {
        var parent = RelPath.Parent(path);
        var name = RelPath.Name(path);
        var tag = string.Create(
            CultureInfo.InvariantCulture,
            $"conflict {SanitizeDeviceName(_ctx.Options.DeviceName)} {_ctx.Now.UtcDateTime:yyyy-MM-dd HHmm}");

        for (var n = 1; ; n++)
        {
            var suffix = n == 1 ? tag : string.Create(CultureInfo.InvariantCulture, $"{tag} {n}");
            var candidate = RelPath.Combine(parent, ConflictName(name, suffix));
            var taken = FindByPath(candidate) is not null
                || (await _adapter.GetStateAsync(candidate, ct).ConfigureAwait(false)).Exists;
            if (!taken)
            {
                return candidate;
            }
        }
    }

    private static string SanitizeDeviceName(string name)
    {
        var invalid = new[] { '/', '\\', ':', '*', '?', '"', '<', '>', '|' };
        var cleaned = string.Concat(name.Select(c => Array.IndexOf(invalid, c) >= 0 || char.IsControl(c) ? '-' : c)).Trim();
        // Capped so a conflict name always has room for its date and counter, whatever the device is called.
        if (cleaned.Length > MaxDeviceLabel)
        {
            cleaned = cleaned[..MaxDeviceLabel].TrimEnd();
            if (char.IsHighSurrogate(cleaned[^1]))
            {
                cleaned = cleaned[..^1];
            }
        }

        return cleaned.Length == 0 ? "device" : cleaned;
    }
}
