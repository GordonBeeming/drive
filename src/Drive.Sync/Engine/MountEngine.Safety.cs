using System.Globalization;
using System.Text;
using Drive.Contracts;
using Drive.Contracts.Errors;
using Drive.Contracts.Nodes;
using Drive.Sync.Platform;
using Drive.Sync.State;
using Microsoft.Extensions.Logging;

namespace Drive.Sync.Engine;

/// <summary>
/// The rules that keep a local view the engine cannot trust from turning into server changes: absence is only a
/// deletion when the root vouches for it and the pass is not a mass deletion; bytes found where this device held no
/// content are never an edit of the server's version; a name the server reuses is only freed once the server confirms
/// its old holder is gone; and a server name this file system cannot tell from a sibling's is never shown.
/// </summary>
internal sealed partial class MountEngine
{
    /// <summary>The local deletions one look at the tree found, applied together once the look is over.</summary>
    private sealed class DeletePass(bool allowBulk, bool fullScan)
    {
        public bool AllowBulk { get; } = allowBulk;

        public bool FullScan { get; } = fullScan;

        public Dictionary<NodeId, string> Missing { get; } = [];
    }

    private sealed record ScanRequest(bool AllowBulk, TaskCompletionSource<int>? Done);

    private DeletePass? _pass;

    // Deletions found by live passes, waiting for the tree to stop losing things. Owned by the event loop.
    private readonly Dictionary<NodeId, string> _settlingDeletes = [];
    private long _settlingDueMs;
    private ScanRequest? _scanRequest;
    private long _heldDeletes;
    private long _nextHeldRecheckMs;

    /// <summary>How many local deletions are waiting for <c>drive confirm-deletes</c>.</summary>
    public long HeldDeletes => Interlocked.Read(ref _heldDeletes);

    /// <summary>
    /// Applies the deletions this mount is holding: looks at the whole tree again and deletes on the server whatever is
    /// still missing, however much it is. Returns how many nodes were deleted.
    /// </summary>
    public async Task<int> ConfirmDeletesAsync(CancellationToken ct)
    {
        var request = new ScanRequest(true, new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously));
        lock (_eventLock)
        {
            _scanRequest = request;
        }

        _eventSignal.Set();
        return await request.Done!.Task.WaitAsync(ct).ConfigureAwait(false);
    }

    /// <summary>A whole-tree look the event loop should run before its next batch, if one is due.</summary>
    private ScanRequest? TakeScanRequest(long now)
    {
        lock (_eventLock)
        {
            if (_scanRequest is { } request)
            {
                _scanRequest = null;
                return request;
            }
        }

        if (HeldDeletes > 0 && now >= Interlocked.Read(ref _nextHeldRecheckMs))
        {
            // Held deletions are looked at again now and then: a volume that came back, or files that were restored,
            // clear the hold by themselves.
            return new ScanRequest(false, null);
        }

        return null;
    }

    private async Task RunScanRequestAsync(ScanRequest request, CancellationToken ct)
    {
        try
        {
            // A whole-tree look finds everything that is missing, so it supersedes the deletions still settling.
            _settlingDeletes.Clear();
            var applied = await ReconcileTreeAsync(request.AllowBulk, ct).ConfigureAwait(false);
            request.Done?.TrySetResult(applied);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            request.Done?.TrySetCanceled(ct);
            throw;
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Could not look at the whole local tree; trying again later.");
            Interlocked.Exchange(ref _nextHeldRecheckMs, _ctx.NowMs + (long)_ctx.Options.RootRecheckInterval.TotalMilliseconds);
            request.Done?.TrySetException(ex);
        }
    }

    /// <summary>
    /// A node whose path is empty. Within a pass it is noted, and deleted with the rest of the pass if the pass passes
    /// the bulk check. While the adapter's view was reset it is put back instead. Outside a pass the path is queued, so
    /// it is decided in one.
    /// </summary>
    private async Task NoteLocalMissingAsync(NodeRow node, string path, CancellationToken ct)
    {
        if (_viewReset)
        {
            await RestoreMissingAsync(node, path, ct).ConfigureAwait(false);
            return;
        }

        if (_pass is { } pass)
        {
            pass.Missing[node.NodeId] = path;
            return;
        }

        QueuePath(path);
    }

    /// <summary>
    /// Applies a pass's deletions, unless together they look like a lost folder rather than a user's choice: at least
    /// <see cref="DriveSyncOptions.BulkDeleteMinimum"/> nodes and at least half of the mount. Those are held, the mount
    /// shows as paused, and nothing reaches the server until the files come back or the user confirms. (A root that is
    /// missing or replaced never gets this far: the root check stops the mount first.) The caller holds the tree lock.
    /// Returns how many nodes were deleted.
    /// </summary>
    private async Task<int> CommitPassAsync(DeletePass pass, CancellationToken ct)
    {
        var missing = new List<(NodeRow Row, string Path)>();
        foreach (var nodeId in pass.Missing.Keys)
        {
            if (Store.GetNode(MountId, nodeId) is not { } row
                || row.State is NodeState.Conflict or NodeState.Hydrating or NodeState.Collided
                || Store.GetPath(MountId, nodeId) is not { } path)
            {
                continue;
            }

            // Looked at again: anything that came back during the pass is not deleted.
            var local = await _adapter.GetStateAsync(path, ct).ConfigureAwait(false);
            if (!local.Exists && local.MovedTo is null)
            {
                missing.Add((row, path));
            }
        }

        var ids = missing.Select(m => m.Row.NodeId).ToHashSet();
        var top = missing.Where(m => !HasAncestorIn(m.Row, ids)).ToList();
        var subtrees = top.Select(m => (m.Row, m.Path, Rows: Store.GetSubtree(MountId, m.Row.NodeId))).ToList();
        var total = subtrees.Sum(s => (long)s.Rows.Count);

        if (total == 0)
        {
            if (pass.FullScan)
            {
                ClearHold();
            }

            return 0;
        }

        var mountTotal = Math.Max(1, Store.CountNodes(MountId) - 1);
        if (!pass.AllowBulk && total >= _ctx.Options.BulkDeleteMinimum && total * 2 >= mountTotal)
        {
            await HoldAsync(total, mountTotal, ct).ConfigureAwait(false);
            return 0;
        }

        foreach (var (row, _, rows) in subtrees)
        {
            var reachedServer = row.RemoteCreated
                || Store.ListTransfersForNode(MountId, row.NodeId).Any(t => t.State == TransferState.Running);
            Store.InTransaction(() =>
            {
                Store.DeleteNodes(MountId, rows.Select(r => r.NodeId));
                if (reachedServer)
                {
                    Store.Enqueue(MountId, TransferKind.Delete, row.NodeId, 1, _ctx.NowMs);
                }
            });
        }

        _workSignal.Set();
        if (pass.FullScan)
        {
            ClearHold();
        }

        return (int)total;
    }

    private bool HasAncestorIn(NodeRow row, HashSet<NodeId> ids)
    {
        var parentId = row.ParentId;
        while (parentId is { } id)
        {
            if (ids.Contains(id))
            {
                return true;
            }

            parentId = Store.GetNode(MountId, id)?.ParentId;
        }

        return false;
    }

    private async Task HoldAsync(long total, long mountTotal, CancellationToken ct)
    {
        var root = await _adapter.CheckRootAsync(ct).ConfigureAwait(false);
        var why = root.Status is LocalRootStatus.Ready or LocalRootStatus.Reset
            ? string.Create(CultureInfo.InvariantCulture, $"{total} of the mount's {mountTotal}")
            : root.Detail;
        Interlocked.Exchange(ref _heldDeletes, total);
        Interlocked.Exchange(ref _nextHeldRecheckMs, _ctx.NowMs + (long)_ctx.Options.RootRecheckInterval.TotalMilliseconds);
        _state = "paused";
        _error = string.Create(
            CultureInfo.InvariantCulture,
            $"{total} files and folders are missing from '{LocalPath}' ({why}). Nothing was deleted on the server. If you deleted them, run `drive confirm-deletes {MountName}`; if not, put them back and they sync as before.");
        _log.LogWarning("{Error}", _error);
    }

    private void ClearHold()
    {
        if (Interlocked.Exchange(ref _heldDeletes, 0) > 0 && _state == "paused")
        {
            _state = "ready";
            _error = null;
            _log.LogInformation("No local deletions are held for {Mount} any more.", MountName);
        }
    }

    /// <summary>
    /// The adapter's view was reset, so a missing path may only have been forgotten. A node the server has comes back
    /// as a placeholder (a folder as a folder); a node only this device knew is gone with the view and is forgotten.
    /// </summary>
    private async Task RestoreMissingAsync(NodeRow node, string path, CancellationToken ct)
    {
        if (!node.RemoteCreated)
        {
            Store.DeleteNodes(MountId, Store.GetSubtree(MountId, node.NodeId).Select(r => r.NodeId));
            return;
        }

        await _adapter.MaterializePlaceholderAsync(SpecFor(path, node), ct).ConfigureAwait(false);
        if (node.Kind == NodeKind.File)
        {
            Store.InTransaction(() =>
            {
                Store.SetState(MountId, node.NodeId, NodeState.Placeholder);
                Store.ReplaceChunks(MountId, node.NodeId, []);
                Store.DeleteQueuedTransfers(MountId, node.NodeId, TransferKind.Upload);
            });
        }
    }

    /// <summary>
    /// Content sits where this device holds a placeholder: someone wrote into it, copied a file over it, or a hydrate
    /// finished on disk before a crash. Bytes that are the server's version (current or <paramref name="newer"/>) are
    /// adopted as the clean copy. Anything else was written where this device held no content and possibly no lease, so
    /// it is not an edit of the server's version: it is kept beside the file as a conflict copy and uploaded as a new
    /// file, and the original stays a placeholder. The caller holds the tree lock.
    /// </summary>
    private async Task SettleWrittenPlaceholderAsync(NodeRow row, string path, VersionInfo? newer, CancellationToken ct)
    {
        var chunks = await HashLocalAsync(path, ct).ConfigureAwait(false);
        if (newer is not null && chunks.Hash == newer.Hash)
        {
            await AdoptAsync(row, path, newer.Id, newer.Number, newer.Hash, newer.Size, chunks, ct).ConfigureAwait(false);
            return;
        }

        if (row.VersionNumber > 0 && chunks.Hash == row.Hash)
        {
            await AdoptAsync(row, path, row.VersionId, row.VersionNumber, row.Hash, row.Size, chunks, ct).ConfigureAwait(false);
            if (newer is not null)
            {
                // The old version's bytes, and the server has moved on: an ordinary clean copy losing its lease.
                await HandleLeaseLostAsync(Store.GetNode(MountId, row.NodeId) ?? row, newer, ct).ConfigureAwait(false);
            }

            return;
        }

        _log.LogWarning(
            "Bytes were written into the placeholder {Path}, which this device held no content for; keeping them as a conflict copy.", path);
        await ConflictCopyAsync(row, newer, ct).ConfigureAwait(false);
    }

    private async Task AdoptAsync(
        NodeRow row, string path, VersionId? versionId, long number, ContentHash hash, long size, Chunking.FileChunks chunks, CancellationToken ct)
    {
        await _adapter.MarkCleanAsync(path, ct).ConfigureAwait(false);
        Store.InTransaction(() =>
        {
            Store.SetContent(MountId, row.NodeId, NodeState.Hot, versionId, number, hash, size, _ctx.NowMs);
            Store.ReplaceChunks(MountId, row.NodeId, ToRefs(chunks));
            Store.DeleteQueuedTransfers(MountId, row.NodeId, TransferKind.Upload);
        });
    }

    /// <summary>
    /// A row holds a name the server has just given to another node. A row the server never saw, or one whose local
    /// rename has not reached the server, moves aside under a conflict name (a queued rename then carries that name to
    /// the server). Otherwise the server must have moved or deleted the row's node; it is asked, and the row is only
    /// treated as deleted when the server says so. The caller holds the tree lock.
    /// </summary>
    private async Task FreeNameAsync(NodeRow clash, CancellationToken ct)
    {
        if (clash.RemoteCreated && !Store.ListTransfersForNode(MountId, clash.NodeId).Any(t => t.Kind == TransferKind.Rename))
        {
            try
            {
                await Api.GetNodeAsync(clash.NodeId, ct).ConfigureAwait(false);
            }
            catch (DriveApiException ex) when (ex.Code == ErrorCodes.NotFound)
            {
                await ApplyRemoteDeleteAsync(clash.NodeId, ct).ConfigureAwait(false);
                return;
            }

            // It still exists under another name: it steps aside until the change that renamed it arrives.
        }

        await RelocateRowAsConflictAsync(clash, ct).ConfigureAwait(false);
    }

    // ---- names this file system cannot tell apart ----

    /// <summary>A sibling, other than <paramref name="self"/>, whose name is the same file here as <paramref name="name"/>.</summary>
    private NodeRow? FindTwin(NodeId parentId, string name, NodeId self)
    {
        var key = _adapter.NameKey(name);
        return Store.ListChildren(MountId, parentId).FirstOrDefault(c =>
            c.NodeId != self && c.State != NodeState.Collided && !string.Equals(c.Name, name, StringComparison.Ordinal)
            && string.Equals(_adapter.NameKey(c.Name), key, StringComparison.Ordinal));
    }

    private void LogCollided(string path, NodeRow twin)
    {
        _log.LogWarning(
            "{Path} is the same file on this file system as its sibling {Twin}; it is not shown here until one of them is renamed.",
            path, twin.Name);
    }

    /// <summary>
    /// Takes a node's subtree off the disk without forgetting it: placeholders and clean files go, folders go once empty,
    /// and a file with edits stays where it is and is queued to be registered as a new file.
    /// </summary>
    private async Task RemoveLocalCopyAsync(IReadOnlyList<NodeRow> subtree, CancellationToken ct)
    {
        foreach (var row in subtree)
        {
            if (row.State == NodeState.Collided || Store.GetPath(MountId, row.NodeId) is not { } path || _rules.IsIgnored(path))
            {
                continue;
            }

            try
            {
                await _adapter.RemoveAsync(path, ct).ConfigureAwait(false);
            }
            catch (ConcurrentEditException)
            {
                QueuePath(path);
            }
        }
    }

    /// <summary>Shows the collided children of a folder whose names no longer clash with anything here.</summary>
    private async Task ReviveCollidedAsync(NodeId parentId, CancellationToken ct)
    {
        if (Store.GetNode(MountId, parentId) is not { } parent || parent.State == NodeState.Collided
            || Store.GetPath(MountId, parentId) is not { } parentPath)
        {
            return;
        }

        foreach (var child in Store.ListChildren(MountId, parentId).Where(c => c.State == NodeState.Collided))
        {
            var path = RelPath.Combine(parentPath, child.Name);
            if (_rules.IsIgnored(path) || FindTwin(parentId, child.Name, child.NodeId) is not null
                || (await _adapter.GetStateAsync(path, ct).ConfigureAwait(false)).Exists)
            {
                continue;
            }

            await ShowSubtreeAsync(child, path, ct).ConfigureAwait(false);
        }
    }

    private async Task ShowSubtreeAsync(NodeRow row, string path, CancellationToken ct)
    {
        await _adapter.MaterializePlaceholderAsync(SpecFor(path, row), ct).ConfigureAwait(false);
        Store.SetState(MountId, row.NodeId, row.Kind == NodeKind.Folder ? NodeState.Hot : NodeState.Placeholder);
        if (row.Kind == NodeKind.Folder)
        {
            foreach (var child in Store.ListChildren(MountId, row.NodeId))
            {
                await ShowSubtreeAsync(child, RelPath.Combine(path, child.Name), ct).ConfigureAwait(false);
            }
        }
    }

    // ---- conflict names ----

    /// <summary>
    /// The name of a conflict copy of <paramref name="name"/>: <c>stem (tag)extension</c>, fitted into both the API's
    /// length limit and the 255 UTF-8 bytes file systems allow. The stem shortens first, then the extension, then the
    /// tag, so even a name that is all extension gets a usable conflict name.
    /// </summary>
    internal static string ConflictName(string name, string tag)
    {
        var dot = name.LastIndexOf('.');
        var (stem, extension) = dot <= 0 ? (name, string.Empty) : (name[..dot], name[dot..]);
        while (true)
        {
            var candidate = $"{stem} ({tag}){extension}";
            if (candidate.Length <= DriveLimits.NodeNameMaxLength && Encoding.UTF8.GetByteCount(candidate) <= MaxNameBytes)
            {
                return candidate;
            }

            if (stem.Length > 1)
            {
                stem = DropLast(stem);
            }
            else if (extension.Length > 0)
            {
                extension = DropLast(extension);
                if (extension == ".")
                {
                    extension = string.Empty;
                }
            }
            else if (tag.Length > 1)
            {
                tag = DropLast(tag);
            }
            else
            {
                return candidate;
            }
        }
    }

    private const int MaxNameBytes = 255;

    private static string DropLast(string text)
    {
        var cut = text.Length - 1;
        if (cut > 0 && char.IsLowSurrogate(text[cut]) && char.IsHighSurrogate(text[cut - 1]))
        {
            cut--;
        }

        return text[..cut].TrimEnd();
    }
}
