using System.Globalization;
using System.Text;
using System.Text.Json;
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
    /// <param name="confirmed">The held set the user confirmed (its top nodes), or null. Only those bypass the bulk check.</param>
    /// <param name="fullScan">Whether the pass looked at the whole tree, so it can clear a hold.</param>
    private sealed class DeletePass(HashSet<NodeId>? confirmed, bool fullScan)
    {
        public HashSet<NodeId>? Confirmed { get; } = confirmed;

        public bool FullScan { get; } = fullScan;

        public Dictionary<NodeId, string> Missing { get; } = [];
    }

    /// <summary>A whole-tree look: a scheduled recheck (no token) or a confirmation of the held set named by its token.</summary>
    private sealed record ScanRequest(string? HeldToken, TaskCompletionSource<int>? Done);

    /// <summary>
    /// The deletions being held: how many nodes, the top nodes the user would confirm, every node of the set as it was
    /// shown, and the token naming exactly those.
    /// </summary>
    private sealed record HeldSet(long Total, HashSet<NodeId> Top, string Token, HashSet<NodeId> Members);

    // At least this many nodes and at least this share of the mount is held even below BulkDeleteMinimum: losing all or
    // nearly all of a small mount is the case the hold exists for. Below it (one or two files in a tiny mount) a
    // deletion is too small to tell from an ordinary one.
    private const int NearlyAllMinimum = 3;
    private const double NearlyAllShare = 0.9;

    // Deletions found by live passes, waiting for the tree to stop losing things. Owned by the event loop.
    private readonly Dictionary<NodeId, string> _settlingDeletes = [];
    private long _settlingDueMs;
    private readonly Queue<ScanRequest> _scanRequests = new();
    private volatile HeldSet? _hold;
    private string? _lastConfirmedToken;
    private long _nextHeldRecheckMs;

    /// <summary>How many local deletions are waiting for <c>drive confirm-deletes</c>.</summary>
    public long HeldDeletes => _hold?.Total ?? 0;

    /// <summary>The token naming the held set, which a confirmation must quote; null when nothing is held.</summary>
    public string? HeldToken => _hold?.Token;

    /// <summary>
    /// Applies exactly the held set named by <paramref name="heldToken"/>: looks at the whole tree again and deletes on
    /// the server whatever of that set is still missing. A token for a set that has since changed is refused, so a
    /// confirmation never releases deletions the user was not shown. Confirmations queue: two callers each get an
    /// answer. Returns how many nodes were deleted.
    /// </summary>
    public async Task<int> ConfirmDeletesAsync(string heldToken, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(heldToken);
        var request = new ScanRequest(heldToken, new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously));
        lock (_eventLock)
        {
            _scanRequests.Enqueue(request);
        }

        _eventSignal.Set();
        return await request.Done!.Task.WaitAsync(ct).ConfigureAwait(false);
    }

    /// <summary>A whole-tree look the event loop should run before its next batch, if one is due.</summary>
    private ScanRequest? TakeScanRequest(long now)
    {
        lock (_eventLock)
        {
            if (_scanRequests.TryDequeue(out var request))
            {
                return request;
            }
        }

        if (_hold is not null && now >= Interlocked.Read(ref _nextHeldRecheckMs))
        {
            // Held deletions are looked at again now and then: a volume that came back, or files that were restored,
            // clear the hold by themselves.
            return new ScanRequest(null, null);
        }

        return null;
    }

    private async Task RunScanRequestAsync(ScanRequest request, CancellationToken ct)
    {
        try
        {
            HashSet<NodeId>? confirmed = null;
            if (request.HeldToken is { } token)
            {
                var hold = _hold;
                if (hold is null || hold.Token != token)
                {
                    if (token == _lastConfirmedToken)
                    {
                        // Another confirmation of the same set got there first.
                        request.Done?.TrySetResult(0);
                        return;
                    }

                    throw new SyncRequestException(
                        Control.ControlErrors.BadRequest,
                        hold is null
                            ? "No deletions are held for this mount now."
                            : $"The held deletions have changed since that confirmation was shown; `drive status` shows the current set ({hold.Total}, confirm with {hold.Token}).");
                }

                confirmed = hold.Members;
            }

            // A whole-tree look finds everything that is missing, so it supersedes the deletions still settling.
            _settlingDeletes.Clear();
            var applied = await ReconcileTreeAsync(confirmed, ct).ConfigureAwait(false);
            if (request.HeldToken is { } done && _hold?.Token != done)
            {
                _lastConfirmedToken = done;
            }

            request.Done?.TrySetResult(applied);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            request.Done?.TrySetCanceled(ct);
            throw;
        }
        catch (SyncRequestException ex)
        {
            request.Done?.TrySetException(ex);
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
    private async Task NoteLocalMissingAsync(NodeRow node, string path, CancellationToken ct, DeletePass? pass)
    {
        if (_viewReset)
        {
            await RestoreMissingAsync(node, path, ct).ConfigureAwait(false);
            return;
        }

        if (pass is not null)
        {
            pass.Missing[node.NodeId] = path;
            return;
        }

        QueuePath(path);
    }

    /// <summary>
    /// Applies a pass's deletions, unless the local view cannot vouch for them or together they look like a lost folder
    /// rather than a user's choice. First the root must still be this mount's: a root that went away while the mount ran
    /// holds everything, however little. Then the deletions are held when they cover at least
    /// <see cref="DriveSyncOptions.BulkDeleteMinimum"/> nodes and half of the mount, or at least
    /// <see cref="NearlyAllMinimum"/> nodes and nearly all of it. Held deletions show the mount as paused with a token,
    /// and nothing reaches the server until the files come back or the user confirms that exact set. The caller holds
    /// the tree lock. Returns how many nodes were deleted.
    /// </summary>
    private async Task<int> CommitPassAsync(DeletePass pass, CancellationToken ct, StartupScan? scan = null)
    {
        var missing = new List<(NodeRow Row, string Path)>();
        foreach (var nodeId in pass.Missing.Keys.ToArray())
        {
            if (Store.GetNode(MountId, nodeId) is not { } row || !Store.IsShown(MountId, nodeId)
                || row.State is NodeState.Conflict or NodeState.Hydrating or NodeState.Collided
                || Store.GetPath(MountId, nodeId) is not { } path)
            {
                continue;
            }

            // Looked at again: anything that came back during the pass, or that cannot be read now, is not deleted.
            var local = await _adapter.GetStateAsync(path, ct).ConfigureAwait(false);
            if (!local.Exists && local.MovedTo is null && !local.Unavailable)
            {
                if (_adapter.GetPathForNode(nodeId) is { } movedTo && !string.Equals(path, movedTo, StringComparison.Ordinal)
                    && !_rules.IsIgnored(movedTo) && FindByPath(movedTo) is null)
                {
                    // The catalog already moved the item. Its event may be on the way, so the old name is not a deletion.
                    if (row.Kind == NodeKind.Folder && scan is { ProcessLiveEvents: true })
                    {
                        await ReconcileRenameAsync(path, movedTo, ct, pass, traverseNewFolders: false).ConfigureAwait(false);
                        if (string.Equals(Store.GetPath(MountId, nodeId), movedTo, StringComparison.Ordinal))
                        {
                            pass.Missing.Remove(nodeId);
                        }
                    }
                    else
                    {
                        QueuePath(movedTo);
                    }

                    continue;
                }

                missing.Add((row, path));
            }
        }

        if (scan is { MovedFolders.Count: > 0 })
        {
            // A newly discovered move may bring more missing paths into the same pass.
            return 0;
        }

        var ids = missing.Select(m => m.Row.NodeId).ToHashSet();
        var top = missing.Where(m => !HasAncestorIn(m.Row, ids)).ToList();
        if (top.Count == 0)
        {
            if (pass.FullScan)
            {
                ClearHold();
            }

            return 0;
        }

        var root = await _adapter.CheckRootAsync(ct).ConfigureAwait(false);
        if (root.Status != LocalRootStatus.Ready)
        {
            // The view the deletions came from cannot be trusted: nothing is deleted, whatever the count.
            Hold(top, root.Detail ?? "the mount folder cannot be vouched for");
            return 0;
        }

        if (pass.Confirmed is null && _hold is { } current)
        {
            // While deletions are held, more of them join the hold instead of being judged one pass at a time, so a loss
            // that arrives piece by piece cannot leak through after the first piece was held. A whole-tree look sees
            // everything still missing, so it replaces the held set; a live pass adds to it.
            var joined = pass.FullScan
                ? top
                : top.Concat(current.Top
                        .Where(id => !ids.Contains(id))
                        .Select(id => (Row: Store.GetNode(MountId, id), Path: Store.GetPath(MountId, id)))
                        .Where(h => h.Row is not null && h.Path is not null)
                        .Select(h => (h.Row!, h.Path!)))
                    .ToList();
            Hold(joined, "more went missing while deletions were held");
            return 0;
        }

        // A confirmed set is applied exactly as it was shown: a top node whose subtree has gained nodes since (another
        // device added a file under the missing folder) is not part of what was confirmed, and stays held. A confirming
        // pass deletes nothing else either; whatever else is missing is judged by the next ordinary pass.
        if (pass.Confirmed is { } set)
        {
            var exact = top.Where(m => Store.GetSubtree(MountId, m.Row.NodeId).All(r => set.Contains(r.NodeId))).ToList();
            var appliedConfirmed = ApplyDeletes(exact);
            var changed = top.Where(m => set.Contains(m.Row.NodeId)).Except(exact).ToList();
            if (changed.Count > 0)
            {
                Hold(changed, "the set changed since it was shown");
            }
            else
            {
                ClearHold();
            }

            foreach (var (_, otherPath) in top.Where(m => !set.Contains(m.Row.NodeId)))
            {
                QueuePath(otherPath);
            }

            return (int)appliedConfirmed;
        }

        List<(NodeRow Row, string Path)> confirmed = [];
        var rest = top.Except(confirmed).ToList();
        var restTotal = rest.Sum(m => (long)Store.GetSubtree(MountId, m.Row.NodeId).Count);
        var mountTotal = Math.Max(1, Store.CountNodes(MountId) - 1);
        var bulk = (restTotal >= _ctx.Options.BulkDeleteMinimum && restTotal * 2 >= mountTotal)
            || (restTotal >= NearlyAllMinimum && restTotal >= mountTotal * NearlyAllShare);
        var apply = bulk ? confirmed : top;

        var applied = ApplyDeletes(apply);
        if (bulk)
        {
            Hold(rest, string.Create(CultureInfo.InvariantCulture, $"{restTotal} of the mount's {mountTotal}"));
        }
        else if (pass.FullScan || pass.Confirmed is not null)
        {
            ClearHold();
        }

        return (int)applied;
    }

    /// <summary>
    /// Forgets the given nodes with their subtrees and queues their server deletes, each carrying what this device saw:
    /// a file's version, or exactly which nodes it knew beneath a folder. The server deletes that and nothing it added
    /// since. Returns how many nodes were forgotten.
    /// </summary>
    private long ApplyDeletes(IReadOnlyList<(NodeRow Row, string Path)> tops)
    {
        var applied = 0L;
        foreach (var (row, _) in tops)
        {
            var rows = Store.GetSubtree(MountId, row.NodeId);
            applied += rows.Count;
            var reachedServer = row.RemoteCreated
                || Store.ListTransfersForNode(MountId, row.NodeId).Any(t => t.State == TransferState.Running);
            var evidence = JsonSerializer.Serialize(EvidenceFor(row, rows), DriveJsonContext.Default.DeleteNodeRequest);
            Store.InTransaction(() =>
            {
                Store.DeleteNodes(MountId, rows.Select(r => r.NodeId));
                if (reachedServer)
                {
                    Store.Enqueue(MountId, TransferKind.Delete, row.NodeId, 1, _ctx.NowMs, FreedKey(row.ParentId, row.Name), evidence);
                }
            });
        }

        if (applied > 0)
        {
            _workSignal.Set();
        }

        return applied;
    }

    private static DeleteNodeRequest EvidenceFor(NodeRow top, IReadOnlyList<NodeRow> subtree)
    {
        if (top.Kind == NodeKind.File)
        {
            return new DeleteNodeRequest(false, ExpectedVersion: top.VersionNumber);
        }

        // Only what the server has: a node this device made and never sent is not part of the server's subtree.
        var below = subtree.Where(r => r.NodeId != top.NodeId && r.RemoteCreated).ToList();
        return below.Count == 0
            ? new DeleteNodeRequest(false)
            : new DeleteNodeRequest(
                true,
                ExpectedDescendantCount: below.Count,
                ExpectedSubtreeDigest: SubtreeDigest.Compute(below.Select(r => (r.NodeId, r.Kind == NodeKind.File ? r.VersionNumber : 0L))));
    }

    /// <summary>
    /// Sends no server delete while the root cannot vouch for the local view. Checked again by the dispatcher just before
    /// a delete goes out, because the root can go away between a pass and the send.
    /// </summary>
    private async Task<bool> RootVouchesForDeletesAsync(CancellationToken ct) =>
        (await _adapter.CheckRootAsync(ct).ConfigureAwait(false)).Status == LocalRootStatus.Ready;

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

    private void Hold(IReadOnlyList<(NodeRow Row, string Path)> top, string why)
    {
        var members = top.SelectMany(m => Store.GetSubtree(MountId, m.Row.NodeId)).Select(r => r.NodeId).ToHashSet();
        var total = members.Count;
        var ids = top.Select(m => m.Row.NodeId).ToHashSet();
        var token = TokenFor(members);
        _hold = new HeldSet(total, ids, token, members);
        Interlocked.Exchange(ref _nextHeldRecheckMs, _ctx.NowMs + (long)_ctx.Options.RootRecheckInterval.TotalMilliseconds);
        _state = "paused";
        _error = string.Create(
            CultureInfo.InvariantCulture,
            $"{total} files and folders are missing from '{LocalPath}' ({why}). Nothing was deleted on the server. If you deleted them, run `drive confirm-deletes {MountName} {token}`; if not, put them back and they sync as before.");
        _log.LogWarning("{Error}", _error);
    }

    /// <summary>A short name for a held set: the same nodes give the same token, any change gives another.</summary>
    private static string TokenFor(IEnumerable<NodeId> ids)
    {
        var text = string.Join(',', ids.Select(i => i.ToString()).Order(StringComparer.Ordinal));
        return Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..10];
    }

    private void ClearHold()
    {
        if (_hold is not null)
        {
            _hold = null;
            if (_state == "paused")
            {
                _state = "ready";
                _error = null;
            }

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
        var (chunks, generation) = await HashWithGenerationAsync(path, ct).ConfigureAwait(false);
        if (newer is not null && chunks.Hash == newer.Hash)
        {
            await AdoptAsync(row, path, newer.Id, newer.Number, newer.Hash, newer.Size, chunks, generation, ct).ConfigureAwait(false);
            return;
        }

        if (row.VersionNumber > 0 && chunks.Hash == row.Hash)
        {
            if (await AdoptAsync(row, path, row.VersionId, row.VersionNumber, row.Hash, row.Size, chunks, generation, ct).ConfigureAwait(false)
                && newer is not null)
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

    /// <summary>
    /// Hashes the file at <paramref name="path"/> and returns the content generation those bytes had, or null when the
    /// file changed while it was hashed (then no claim about its content can be made).
    /// </summary>
    private async Task<(Chunking.FileChunks Chunks, string? Generation)> HashWithGenerationAsync(string path, CancellationToken ct)
    {
        var before = await _adapter.GetStateAsync(path, ct).ConfigureAwait(false);
        var chunks = await HashLocalAsync(path, ct).ConfigureAwait(false);
        var after = await _adapter.GetStateAsync(path, ct).ConfigureAwait(false);
        var stable = before.Generation is not null && string.Equals(before.Generation, after.Generation, StringComparison.Ordinal);
        return (chunks, stable ? after.Generation : null);
    }

    private async Task<bool> AdoptAsync(
        NodeRow row, string path, VersionId? versionId, long number, ContentHash hash, long size, Chunking.FileChunks chunks, string? generation,
        CancellationToken ct)
    {
        if (!await _adapter.MarkCleanAsync(path, chunks.Hash, generation, ct).ConfigureAwait(false))
        {
            // It changed after it was hashed: not adopted. The next look sees a written-into placeholder again.
            QueuePath(path, TimeSpan.Zero);
            return false;
        }

        NoteRetentionChange(path);
        Store.InTransaction(() =>
        {
            Store.SetContent(MountId, row.NodeId, NodeState.Hot, versionId, number, hash, size, _ctx.NowMs);
            Store.ReplaceChunks(MountId, row.NodeId, ToRefs(chunks));
            Store.DeleteQueuedTransfers(MountId, row.NodeId, TransferKind.Upload);
        });
        AskForAdoptedLease(row.NodeId);
        return true;
    }

    /// <summary>
    /// Bytes found on disk were taken as the server's version without the server granting this device anything. The
    /// lease is marked unknown, so an open asks before it trusts the copy, and the renewal pass is woken to ask now: it
    /// either takes the lease or, when another device is uploading or has a newer version, gives the copy up.
    /// </summary>
    private void AskForAdoptedLease(NodeId nodeId)
    {
        Store.SetLeaseUntil(MountId, nodeId, 0);
        _renewSignal.Set();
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
    private NodeRow? FindTwin(NodeId parentId, string name, NodeId self) =>
        Store.FindByNameKey(MountId, parentId, _adapter.NameKey(name), name, self);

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
            if (row.State == NodeState.Collided || !Store.IsShown(MountId, row.NodeId)
                || Store.GetPath(MountId, row.NodeId) is not { } path || _rules.IsIgnored(path))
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

    /// <summary>
    /// Puts on disk the nodes that were recorded but never shown here (they were ignored, or arrived inside an ignored
    /// folder) and are no longer ignored. Runs at start, after the rules change, and when the feed moves a folder out of an
    /// ignored path. Never reads their empty paths as deletions.
    /// </summary>
    private async Task ShowUnshownAsync(CancellationToken ct) =>
        await WithTreeLockAsync(() => ShowNodesAsync(
            Store.ListUnshown(MountId)
                .Select(r => (Row: r, Depth: Store.GetPath(MountId, r.NodeId)?.Count(c => c == '/') ?? 0))
                .OrderBy(x => x.Depth)
                .Select(x => x.Row)
                .ToList(),
            ct), ct, invalidatesRetention: false).ConfigureAwait(false);

    /// <summary>Shows the given nodes, parents first, as the feed would have when they arrived. The caller holds the tree lock.</summary>
    private async Task ShowNodesAsync(IReadOnlyList<NodeRow> rows, CancellationToken ct)
    {
        foreach (var listed in rows)
        {
            if (Store.GetNode(MountId, listed.NodeId) is not { } row || Store.IsShown(MountId, row.NodeId)
                || row.State == NodeState.Collided || Store.GetPath(MountId, row.NodeId) is not { } path || _rules.IsIgnored(path))
            {
                continue;
            }

            if (row.Kind == NodeKind.File && row.VersionNumber == 0)
            {
                // No committed version yet: there is no content to show, and the first version shows it.
                continue;
            }

            NoteRetentionChange(path);
            if (row.Kind == NodeKind.Folder)
            {
                await MaterializeServerFolderAsync(path, row.NodeId, ct).ConfigureAwait(false);
            }
            else if (await MaterializeServerFileAsync(path, row, ct).ConfigureAwait(false) is { } adopted)
            {
                Store.InTransaction(() =>
                {
                    Store.SetState(MountId, row.NodeId, NodeState.Hot);
                    Store.Touch(MountId, row.NodeId, _ctx.NowMs);
                    Store.ReplaceChunks(MountId, row.NodeId, ToRefs(adopted));
                });
                AskForAdoptedLease(row.NodeId);
            }

            Store.SetShown(MountId, row.NodeId, true);
        }
    }

    /// <summary>
    /// Marks, once per mount, the nodes the rules ignore as never shown: rows written before that was recorded were
    /// stored for ignored server nodes as if they were on disk.
    /// </summary>
    private void BackfillUnshown()
    {
        var key = "shown-backfilled:" + MountId;
        if (Store.GetMeta(key) is not null)
        {
            return;
        }

        Store.InTransaction(() =>
        {
            foreach (var row in Store.ListAll(MountId))
            {
                if (row.ParentId is not null && Store.GetPath(MountId, row.NodeId) is { } path && _rules.IsIgnored(path))
                {
                    Store.SetShown(MountId, row.NodeId, false);
                }
            }
        });
        Store.SetMeta(key, "1");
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
        if (row.Kind == NodeKind.File && row.VersionNumber == 0)
        {
            // Nothing to show until its first version commits, which shows it.
            Store.SetState(MountId, row.NodeId, NodeState.Placeholder);
            Store.SetShown(MountId, row.NodeId, false);
            return;
        }

        await _adapter.MaterializePlaceholderAsync(SpecFor(path, row), ct).ConfigureAwait(false);
        Store.SetState(MountId, row.NodeId, row.Kind == NodeKind.Folder ? NodeState.Hot : NodeState.Placeholder);
        Store.SetShown(MountId, row.NodeId, true);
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
