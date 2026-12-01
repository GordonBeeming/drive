using System.Globalization;
using Drive.Contracts;
using Drive.Contracts.Nodes;
using Drive.Sync.Platform;
using Drive.Sync.State;
using Microsoft.Extensions.Logging;

namespace Drive.Sync.Engine;

internal sealed partial class MountEngine
{
    private const int MaxEventRetries = 5;

    private readonly object _eventLock = new();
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
            var renames = new List<(string Old, string New)>();
            var due = new List<string>();
            long? nextDue = null;
            var now = _ctx.NowMs;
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

            if (renames.Count == 0 && due.Count == 0)
            {
                var wait = nextDue is { } at ? TimeSpan.FromMilliseconds(Math.Max(1, at - now)) : TimeSpan.FromSeconds(1);
                try
                {
                    await _eventSignal.WaitAsync(wait, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    return;
                }

                continue;
            }

            try
            {
                foreach (var (oldPath, newPath) in renames)
                {
                    await RunEventAsync(newPath, () => ReconcileRenameAsync(oldPath, newPath, ct), ct).ConfigureAwait(false);
                }

                // Parents first, so a new folder is registered before the files in it.
                foreach (var path in due.OrderBy(p => p.Count(c => c == '/')).ThenBy(p => p, StringComparer.Ordinal))
                {
                    await RunEventAsync(path, () => ReconcilePathAsync(path, ct), ct).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
        }
    }

    private async Task RunEventAsync(string path, Func<Task> work, CancellationToken ct)
    {
        try
        {
            await WithTreeLockAsync(work, ct).ConfigureAwait(false);
            lock (_eventLock)
            {
                _eventRetries.Remove(path);
            }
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

                return;
            }

            _log.LogWarning(ex, "Could not process local change at {Path}; retrying.", path);
            QueuePath(path, Backoff.Delay(attempts, _ctx.Options.BackoffInitial, _ctx.Options.BackoffCap));
        }
    }

    // ---- reconcile ----

    /// <summary>
    /// Looks at one path and makes the node rows agree with what is on disk. It decides from the current state of
    /// both sides, never from the kind of event that prompted the look, so duplicate, reordered and echoed events
    /// are harmless. The caller holds the tree lock.
    /// </summary>
    private async Task ReconcilePathAsync(string path, CancellationToken ct)
    {
        if (path.Length == 0 || _rules.IsIgnored(path))
        {
            return;
        }

        var local = await _adapter.GetStateAsync(path, ct).ConfigureAwait(false);
        if (!local.Exists && local.MovedTo is { } movedTo)
        {
            // What was here has been found at another path by its own mark: a rename, not a delete.
            await ReconcileRenameAsync(path, movedTo, ct).ConfigureAwait(false);
            await ReconcilePathAsync(movedTo, ct).ConfigureAwait(false);
            return;
        }

        var node = FindByPath(path);
        if (node is null && local.MovedFrom is { } movedFrom)
        {
            await ReconcileRenameAsync(movedFrom, path, ct).ConfigureAwait(false);
            node = FindByPath(path);
        }

        if (!local.Exists)
        {
            if (node is not null)
            {
                await HandleLocalMissingAsync(node, ct).ConfigureAwait(false);
            }

            return;
        }

        if (node is null)
        {
            await RegisterLocalAsync(path, local, ct).ConfigureAwait(false);
            return;
        }

        if (node.Kind != local.Kind)
        {
            _log.LogWarning("{Path} changed between file and folder; leaving it for the next server change to settle.", path);
            return;
        }

        if (node.Kind == NodeKind.Folder || !local.IsMaterialized)
        {
            return;
        }

        switch (node.State)
        {
            case NodeState.Placeholder:
            case NodeState.Hot:
            case NodeState.Dirty:
            case NodeState.Uploading:
                if (local.IsDirty || node.State == NodeState.Placeholder)
                {
                    if (node.State is NodeState.Placeholder or NodeState.Hot)
                    {
                        Store.SetState(MountId, node.NodeId, NodeState.Dirty);
                    }

                    Store.Touch(MountId, node.NodeId, _ctx.NowMs);
                    Store.Enqueue(MountId, TransferKind.Upload, node.NodeId, 0, _ctx.NowMs + (long)_ctx.Options.QuietPeriod.TotalMilliseconds);
                    _workSignal.Set();
                }

                break;
        }
    }

    private async Task HandleLocalMissingAsync(NodeRow node, CancellationToken ct)
    {
        switch (node.State)
        {
            case NodeState.Conflict:
                await ResumeConflictAsync(node, ct).ConfigureAwait(false);
                return;

            case NodeState.Hydrating:
                return;
        }

        var subtree = Store.GetSubtree(MountId, node.NodeId);
        var reachedServer = node.RemoteCreated
            || Store.ListTransfersForNode(MountId, node.NodeId).Any(t => t.State == TransferState.Running);
        Store.InTransaction(() =>
        {
            Store.DeleteNodes(MountId, subtree.Select(r => r.NodeId));
            if (reachedServer)
            {
                Store.Enqueue(MountId, TransferKind.Delete, node.NodeId, 1, _ctx.NowMs);
            }
        });
        _workSignal.Set();
    }

    /// <summary>Gives a file or folder the engine has not seen a node of its own, and queues it for upload.</summary>
    private async Task RegisterLocalAsync(string path, LocalState local, CancellationToken ct)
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

            await ReconcilePathAsync(parentPath, ct).ConfigureAwait(false);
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
                Store.Enqueue(
                    MountId, TransferKind.Upload, row.NodeId, 0, _ctx.NowMs + (long)_ctx.Options.QuietPeriod.TotalMilliseconds);
            }
        });
        _workSignal.Set();

        if (isFolder)
        {
            await foreach (var child in _adapter.EnumerateAsync(path, ct).ConfigureAwait(false))
            {
                if (!_rules.IsIgnored(child.Path))
                {
                    await ReconcilePathAsync(child.Path, ct).ConfigureAwait(false);
                }
            }
        }
    }

    private async Task ReconcileRenameAsync(string oldPath, string newPath, CancellationToken ct)
    {
        if (_rules.IsIgnored(newPath))
        {
            await ReconcilePathAsync(oldPath, ct).ConfigureAwait(false);
            return;
        }

        if (_rules.IsIgnored(oldPath))
        {
            await ReconcilePathAsync(newPath, ct).ConfigureAwait(false);
            return;
        }

        if ((await _adapter.GetStateAsync(oldPath, ct).ConfigureAwait(false)).Exists)
        {
            // The report is stale: something is at the old name again (the engine's own placeholder, usually), so
            // nothing was moved from the node's point of view. Look at each path as it is now.
            await ReconcilePathAsync(oldPath, ct).ConfigureAwait(false);
            await ReconcilePathAsync(newPath, ct).ConfigureAwait(false);
            return;
        }

        // The file really is gone from the old name. Let the adapter carry its marks to the new one now, so what it
        // reports about the new path no longer says "moved" once the node has followed.
        await _adapter.MoveAsync(oldPath, newPath, ct).ConfigureAwait(false);

        var row = FindByPath(oldPath);
        if (row is null)
        {
            await ReconcilePathAsync(newPath, ct).ConfigureAwait(false);
            return;
        }

        var existing = FindByPath(newPath);
        if (existing is not null && existing.NodeId != row.NodeId)
        {
            // Renaming over a file, as an editor's atomic save does: the old name is gone, the target changed.
            await ReconcilePathAsync(oldPath, ct).ConfigureAwait(false);
            await ReconcilePathAsync(newPath, ct).ConfigureAwait(false);
            return;
        }

        var newParentPath = RelPath.Parent(newPath);
        var newParent = FindByPath(newParentPath);
        if (newParent is null)
        {
            await ReconcilePathAsync(newParentPath, ct).ConfigureAwait(false);
            newParent = FindByPath(newParentPath);
        }

        if (newParent is null || newParent.Kind != NodeKind.Folder || newParent.NodeId == row.NodeId)
        {
            await ReconcilePathAsync(oldPath, ct).ConfigureAwait(false);
            return;
        }

        Store.InTransaction(() =>
        {
            Store.SetParentAndName(MountId, row.NodeId, newParent.NodeId, RelPath.Name(newPath));
            if (row.RemoteCreated)
            {
                Store.Enqueue(MountId, TransferKind.Rename, row.NodeId, 3, _ctx.NowMs);
            }
        });
        _workSignal.Set();
    }

    /// <summary>Walks the local tree and the stored tree together, so changes made while the daemon was off are found.</summary>
    private async Task ReconcileTreeAsync(CancellationToken ct)
    {
        var folders = new Stack<string>();
        folders.Push(string.Empty);
        while (folders.TryPop(out var folder))
        {
            await WithTreeLockAsync(async () =>
            {
                var folderRow = FindByPath(folder);
                if (folderRow is null)
                {
                    return;
                }

                var names = new HashSet<string>(StringComparer.Ordinal);
                var entries = new List<LocalEntry>();
                await foreach (var entry in _adapter.EnumerateAsync(folder, ct).ConfigureAwait(false))
                {
                    entries.Add(entry);
                }

                foreach (var entry in entries)
                {
                    if (_rules.IsIgnored(entry.Path))
                    {
                        continue;
                    }

                    names.Add(RelPath.Name(entry.Path));
                    await ReconcilePathAsync(entry.Path, ct).ConfigureAwait(false);
                }

                foreach (var child in Store.ListChildren(MountId, folderRow.NodeId))
                {
                    var childPath = RelPath.Combine(folder, child.Name);
                    if (!names.Contains(child.Name) && !_rules.IsIgnored(childPath))
                    {
                        await ReconcilePathAsync(childPath, ct).ConfigureAwait(false);
                    }
                }

                foreach (var child in Store.ListChildren(MountId, folderRow.NodeId))
                {
                    if (child.Kind == NodeKind.Folder && !_rules.IsIgnored(RelPath.Combine(folder, child.Name)))
                    {
                        folders.Push(RelPath.Combine(folder, child.Name));
                    }
                }
            }, ct).ConfigureAwait(false);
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

        Store.InTransaction(() =>
        {
            if (newer is not null)
            {
                Store.SetServerVersion(MountId, nodeId, newer.Id, newer.Number, newer.Hash, newer.Size);
            }

            Store.ReplaceChunks(MountId, nodeId, []);
            Store.SetState(MountId, nodeId, NodeState.Placeholder);
        });
        var fresh = Store.GetNode(MountId, nodeId) ?? row;
        await _adapter.MaterializePlaceholderAsync(SpecFor(path, fresh), ct).ConfigureAwait(false);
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
        var dot = name.LastIndexOf('.');
        var (stem, extension) = dot <= 0 ? (name, string.Empty) : (name[..dot], name[dot..]);
        var tag = string.Create(
            CultureInfo.InvariantCulture,
            $"conflict {SanitizeDeviceName(_ctx.Options.DeviceName)} {_ctx.Now.UtcDateTime:yyyy-MM-dd HHmm}");

        for (var n = 1; ; n++)
        {
            var suffix = n == 1 ? tag : $"{tag} {n}";
            var budget = DriveLimits.NodeNameMaxLength - extension.Length - suffix.Length - 3;
            var candidateName = $"{(stem.Length > budget ? stem[..Math.Max(1, budget)] : stem)} ({suffix}){extension}";
            var candidate = RelPath.Combine(parent, candidateName);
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
        return cleaned.Length == 0 ? "device" : cleaned;
    }
}
