using System.Diagnostics;
using Drive.Contracts;
using Drive.Contracts.Errors;
using Drive.Contracts.Mounts;
using Drive.Contracts.Nodes;
using Drive.Contracts.Sync;
using Drive.Sync.Platform;
using Drive.Sync.State;
using Microsoft.Extensions.Logging;

namespace Drive.Sync.Engine;

/// <summary>Raised when a change refers to a node the engine has never seen, so the tree must be listed again.</summary>
internal sealed class FeedGapException(string message) : Exception(message);

internal sealed partial class MountEngine
{
    private sealed record ServerNode(NodeId Id, NodeId? ParentId, string Name, NodeKind Kind, VersionInfo? Version);

    /// <summary>What a row being uploaded carries in its aux field once its lease has been taken.</summary>
    internal const string LeaseLostMarker = "lease-lost";

    private long Cursor => Store.GetAttachment(MountId)?.Cursor ?? 0;

    // ---- bootstrap and catch-up ----

    private async Task EnsureBootstrappedAsync(CancellationToken ct)
    {
        var attachment = Store.GetAttachment(MountId) ?? throw new InvalidOperationException("The mount is not attached.");
        if (!attachment.Bootstrapped)
        {
            await ReListAsync(first: true, ct).ConfigureAwait(false);
        }
        else
        {
            await CatchUpAsync(ct).ConfigureAwait(false);
        }
    }

    /// <summary>Reads the feed up to the mount's current head without waiting for new changes.</summary>
    private async Task CatchUpAsync(CancellationToken ct)
    {
        try
        {
            var head = await ReadMountAsync(ct).ConfigureAwait(false);
            while (Cursor < head)
            {
                var page = await Api.GetChangesAsync(MountId, Cursor, DriveLimits.PageSize, ct).ConfigureAwait(false);
                await ApplyPageAsync(page, ct).ConfigureAwait(false);
                if (page.Changes.Count == 0)
                {
                    break;
                }
            }
        }
        catch (Exception ex) when (ex is FeedGapException || ex is DriveApiException { Code: ErrorCodes.CursorTooOld })
        {
            await ReListAsync(first: false, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Lists the whole tree from the server and brings the local rows and placeholders in line with it, then restarts
    /// the feed from the head the mount had when listing began, so changes made while listing are replayed.
    /// </summary>
    private async Task ReListAsync(bool first, CancellationToken ct)
    {
        var head = await ReadMountAsync(ct).ConfigureAwait(false);
        var epoch = Store.NextEpoch(MountId);
        EnsureRootRow(epoch);

        var folders = new Stack<NodeId>();
        folders.Push(RootId);
        while (folders.TryPop(out var folderId))
        {
            string? pageCursor = null;
            do
            {
                var page = await Api.ListChildrenAsync(folderId, pageCursor, DriveLimits.PageSize, ct).ConfigureAwait(false);
                await WithTreeLockAsync(async () =>
                {
                    foreach (var item in page.Items)
                    {
                        await ApplyServerNodeAsync(FromInfo(item), epoch, ct).ConfigureAwait(false);
                    }
                }, ct).ConfigureAwait(false);

                foreach (var item in page.Items.Where(i => i.Kind == NodeKind.Folder))
                {
                    folders.Push(item.Id);
                }

                pageCursor = page.NextCursor;
            }
            while (pageCursor is not null);
        }

        if (!first)
        {
            foreach (var unseen in Store.ListUnseen(MountId, epoch))
            {
                await WithTreeLockAsync(() => ApplyRemoteDeleteKeepingMovedAsync(unseen.NodeId, ct), ct).ConfigureAwait(false);
            }
        }

        Store.SetBootstrapped(MountId, head);
    }

    /// <summary>Reads the mount for its head and for the caller's role, which decides whether this device may write.</summary>
    private async Task<long> ReadMountAsync(CancellationToken ct)
    {
        var mount = await Api.GetMountAsync(MountId, ct).ConfigureAwait(false);
        var wasReader = IsReader;
        _role = mount.Role;
        if (wasReader && !IsReader)
        {
            // Changes refused while this device could only read can go up now.
            var requeued = Store.RequeueFailed(MountId, _ctx.NowMs);
            if (requeued > 0)
            {
                _log.LogInformation("This device may write to {Mount} again; trying {Count} refused changes again.", MountName, requeued);
                _workSignal.Set();
            }
        }

        return mount.HeadSeq;
    }

    private void EnsureRootRow(long epoch)
    {
        if (Store.GetNode(MountId, RootId) is null)
        {
            Store.UpsertNode(new NodeRow(
                MountId, RootId, null, string.Empty, NodeKind.Folder, null, 0, default, 0, NodeState.Hot, true, 0, epoch, null));
        }
    }

    private static ServerNode FromInfo(NodeInfo info) => new(info.Id, info.ParentId, info.Name, info.Kind, info.Version);

    // ---- the feed ----

    // Set when the server refused a delete because it has something this device never saw; the feed loop lists the
    // tree again, which brings those nodes back.
    private int _relistWanted;

    private async Task FeedLoopAsync(CancellationToken ct)
    {
        var failures = 0;
        string? deferredPath = null;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (Interlocked.Exchange(ref _relistWanted, 0) == 1)
                {
                    await RelistWithBackoffAsync(ct).ConfigureAwait(false);
                }

                var started = Stopwatch.GetTimestamp();
                var page = await Api.GetChangesAsync(MountId, Cursor, DriveLimits.PageSize, ct).ConfigureAwait(false);
                await ApplyPageAsync(page, ct).ConfigureAwait(false);
                ClearDiskPressure("feed");
                failures = 0;
                if (deferredPath is not null)
                {
                    // The page went through, so the read that was refused has succeeded, unless the path came under an
                    // ignore rule meanwhile and the page went through without reading it.
                    if (!_rules.IsIgnored(deferredPath))
                    {
                        ReadableAgain(deferredPath);
                    }

                    deferredPath = null;
                }
                if (page.Changes.Count == 0 && !page.HasMore && Stopwatch.GetElapsedTime(started) < TimeSpan.FromMilliseconds(100))
                {
                    // A server that answers an empty page at once would otherwise be polled in a tight loop.
                    await Task.Delay(TimeSpan.FromMilliseconds(100), ct).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex) when (ex is FeedGapException || ex is DriveApiException { Code: ErrorCodes.CursorTooOld })
            {
                _log.LogInformation("The change feed cannot continue from the stored position; listing the tree again.");
                await RelistWithBackoffAsync(ct).ConfigureAwait(false);
                ClearDiskPressure("feed");
            }
            catch (Exception ex) when (DiskPressure.IsFull(ex))
            {
                await WaitForDiskAsync("feed", ex, ct).ConfigureAwait(false);
            }
            catch (LocalContentUnreadableException ex)
            {
                // A change could not be settled against the local copy because the platform refuses the read. Nothing was
                // decided from it; the page is applied again after a wait.
                deferredPath = ex.Path;
                await Task.Delay(DeferUnreadable(ex.Path, ex), _ctx.Options.TimeProvider, ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                var delay = Backoff.Delay(failures++, _ctx.Options.BackoffInitial, _ctx.Options.BackoffCap);
                if (Failure.RetryAfter(ex) is { } asked && asked > delay)
                {
                    delay = asked;
                }

                _log.LogWarning(ex, "The change feed failed; retrying in {Delay}.", delay);
                await Task.Delay(delay, _ctx.Options.TimeProvider, ct).ConfigureAwait(false);
            }
        }
    }

    private Task RelistWithBackoffAsync(CancellationToken ct) =>
        RetryForeverAsync("list the tree", token => ReListAsync(first: false, token), ct);

    private Task ApplyPageAsync(ChangePage page, CancellationToken ct) =>
        WithTreeLockAsync(async () =>
        {
            var cursor = Cursor;
            var ordered = page.Changes.OrderBy(c => c.Seq).ToList();

            // Sequences have no gaps, so a page that does not pick up where the cursor left off, or skips inside
            // itself, is missing changes. Applying it would lose them for good; listing the tree again recovers.
            if (ordered.Count > 0 && (ordered[0].Seq != cursor + 1
                || ordered.Zip(ordered.Skip(1), (a, b) => b.Seq != a.Seq + 1).Any(gap => gap)))
            {
                throw new FeedGapException(
                    $"The change feed jumped from {cursor} to {ordered[0].Seq}, or skipped inside a page; listing the tree again.");
            }

            foreach (var change in ordered)
            {
                if (change.Seq <= cursor)
                {
                    continue;
                }

                await ApplyChangeAsync(change, ct).ConfigureAwait(false);
            }

            if (page.NextSeq > cursor)
            {
                Store.SetCursor(MountId, page.NextSeq);
            }
        }, ct, invalidatesRetention: page.Changes.Count > 0);

    private async Task ApplyChangeAsync(Change change, CancellationToken ct)
    {
        switch (change.Kind)
        {
            case ChangeKind.NodeCreated:
                if (change.NodeId is { } created && change.Name is { } createdName && change.NodeKind is { } createdKind)
                {
                    if (_activeRetention is not null && change.ParentId is { } parent && Store.GetPath(MountId, parent) is { } parentPath)
                    {
                        NoteRetentionChange(RelPath.Combine(parentPath, createdName));
                    }

                    await ApplyServerNodeAsync(new ServerNode(created, change.ParentId, createdName, createdKind, change.Version), null, ct)
                        .ConfigureAwait(false);
                }

                break;

            case ChangeKind.NodeUpdated:
                if (change.NodeId is { } updated && change.ParentId is { } parentId && change.Name is { } name)
                {
                    var row = Store.GetNode(MountId, updated)
                        ?? throw new FeedGapException($"Node {updated} was renamed before it was ever seen.");
                    if (change.OriginDeviceId == _ctx.DeviceId && LocalRenamePending(updated))
                    {
                        // This device's own rename on its way (possibly through a stand-in name): the row already says
                        // where the node is going, and moving the file to each name in between would only churn it.
                        break;
                    }

                    if (row.ParentId != parentId || row.Name != name)
                    {
                        NoteIndexedRetentionChange(updated);
                        if (_activeRetention is not null && Store.GetPath(MountId, parentId) is { } parentPath)
                        {
                            NoteRetentionChange(RelPath.Combine(parentPath, name));
                        }

                        await ApplyServerPlaceAsync(row, parentId, name, ct).ConfigureAwait(false);
                    }
                }

                break;

            case ChangeKind.VersionCommitted:
                if (change.NodeId is { } versioned && change.Version is { } version)
                {
                    var row = Store.GetNode(MountId, versioned)
                        ?? throw new FeedGapException($"Node {versioned} got a version before it was ever seen.");
                    NoteIndexedRetentionChange(versioned);
                    await ApplyVersionAsync(row, version, change.OriginDeviceId == _ctx.DeviceId, ct).ConfigureAwait(false);
                }

                break;

            case ChangeKind.NodeDeleted:
                if (change.NodeId is { } deleted)
                {
                    NoteIndexedRetentionChange(deleted);
                    await ApplyRemoteDeleteKeepingMovedAsync(deleted, ct).ConfigureAwait(false);
                }

                break;

            case ChangeKind.LeaseRevoked:
                if (change.TargetDeviceId == _ctx.DeviceId && change.NodeId is { } lost && change.LeaseGeneration is { } lostGeneration)
                {
                    // Noted whatever state the file is in: a placeholder whose download already holds a grant ignores the
                    // notice below, and only this lets the download see that its grant is gone.
                    Store.NoteLeaseLost(MountId, lost, lostGeneration);
                }

                if (change.TargetDeviceId == _ctx.DeviceId && change.NodeId is { } revoked
                    && Store.GetNode(MountId, revoked) is { } revokedRow)
                {
                    if (change.LeaseGeneration is { } revokedGeneration && revokedGeneration < Store.GetLeaseGeneration(MountId, revoked))
                    {
                        // A notice for a grant that has since been replaced by a newer one to this device: the lease it
                        // holds now is not the one that was taken.
                        _log.LogInformation("Ignoring the revocation of an older lease (generation {Generation}) on {Node}.", revokedGeneration, revoked);
                        break;
                    }

                    if (change.OriginDeviceId == default && revokedRow is { Kind: NodeKind.File, State: NodeState.Hot or NodeState.Dirty or NodeState.Uploading })
                    {
                        // The server's sweep took back a lease that lapsed, and it names no device: nobody else has the
                        // file. The copy stays, an edit of it is still uploaded (the declare takes the lease again), and
                        // the lease is asked for again on the next renewal pass.
                        Store.SetLeaseUntil(MountId, revokedRow.NodeId, 0);
                        _renewSignal.Set();
                    }
                    else
                    {
                        NoteIndexedRetentionChange(revoked);
                        await HandleLeaseLostAsync(revokedRow, null, ct).ConfigureAwait(false);
                    }
                }

                break;

            case ChangeKind.MembershipChanged:
                _log.LogInformation("Membership of mount {Mount} changed.", MountName);
                await ReadMountAsync(ct).ConfigureAwait(false);
                break;

            default:
                _log.LogWarning("Ignoring a change of unknown kind {Kind}.", change.Kind);
                break;
        }
    }

    // ---- applying server state ----

    private bool LocalRenamePending(NodeId nodeId) => FirstPendingRename(nodeId) is not null;

    private TransferRow? FirstPendingRename(NodeId nodeId) =>
        Store.ListTransfersForNode(MountId, nodeId)
            .Where(t => t.Kind == TransferKind.Rename && t.State != TransferState.Failed)
            .OrderBy(t => t.Id)
            .FirstOrDefault();

    // Nodes the server has in a folder other than the one their row keeps, because the user moved them and that move
    // has not reached the server yet: the server's folder for each. Dropped once the move is sent.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<NodeId, NodeId> _serverHasElsewhere = new();

    /// <summary>
    /// Removes a node the server deleted, and what is under it here, except a node the user moved into it whose own
    /// move has not reached the server: the server has that one in another folder, so it goes there first, keeping its
    /// name. The caller holds the tree lock.
    /// </summary>
    private async Task ApplyRemoteDeleteKeepingMovedAsync(NodeId deleted, CancellationToken ct)
    {
        var subtree = Store.GetSubtree(MountId, deleted);
        var going = subtree.Select(r => r.NodeId).ToHashSet();
        foreach (var inside in subtree)
        {
            if (_serverHasElsewhere.TryGetValue(inside.NodeId, out var serverParent)
                && !going.Contains(serverParent)
                && Store.GetNode(MountId, serverParent) is not null
                && Store.GetNode(MountId, inside.NodeId) is { } row)
            {
                await MoveRowAsync(row, serverParent, row.Name, ct).ConfigureAwait(false);
                _serverHasElsewhere.TryRemove(inside.NodeId, out _);
            }
        }

        await ApplyRemoteDeleteAsync(deleted, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Puts a known node where the server says it is. A rename made here and still on its way to the server is newer
    /// than the name the server gives (a creation change read late, a listing made before the rename was sent, another
    /// device's move), so the local name is kept and the queued rename carries it. Its folder is the server's unless the
    /// user's own pending change moved it to another folder: then the user's move, sent after, decides. The caller holds
    /// the tree lock.
    /// </summary>
    private async Task ApplyServerPlaceAsync(NodeRow row, NodeId parentId, string name, CancellationToken ct)
    {
        if (FirstPendingRename(row.NodeId) is not { } pending)
        {
            _serverHasElsewhere.TryRemove(row.NodeId, out _);
            await MoveRowAsync(row, parentId, name, ct).ConfigureAwait(false);
            return;
        }

        // The first queued rename names the folder the node was in on the server before the user's first unsent change.
        var userMoved = pending.Payload is { } freed && !freed.StartsWith(row.ParentId + "|", StringComparison.Ordinal);
        if (userMoved)
        {
            if (row.ParentId != parentId)
            {
                _serverHasElsewhere[row.NodeId] = parentId;
            }
            else
            {
                _serverHasElsewhere.TryRemove(row.NodeId, out _);
            }

            return;
        }

        _serverHasElsewhere.TryRemove(row.NodeId, out _);

        if (row.ParentId != parentId)
        {
            // Another device moved it (and may delete the folder it left): it follows, under the user's name, and the
            // queued rename then renames it there. The name it frees on the server is now in that folder.
            await MoveRowAsync(row, parentId, row.Name, ct).ConfigureAwait(false);
            Store.SetPayload(pending.Id, FreedKey(parentId, name));
        }
    }

    /// <summary>Makes the local rows and placeholders include the server's node. The caller holds the tree lock.</summary>
    private async Task ApplyServerNodeAsync(ServerNode server, long? epoch, CancellationToken ct)
    {
        var existing = Store.GetNode(MountId, server.Id);
        if (existing is not null)
        {
            if (server.ParentId is { } parentId && (existing.ParentId != parentId || existing.Name != server.Name))
            {
                await ApplyServerPlaceAsync(existing, parentId, server.Name, ct).ConfigureAwait(false);
            }

            if (!existing.RemoteCreated)
            {
                Store.SetRemoteCreated(MountId, existing.NodeId);
            }

            if (epoch is { } seen)
            {
                Store.SetEpoch(MountId, existing.NodeId, seen);
            }

            if (server.Version is { } version && server.Kind == NodeKind.File)
            {
                var current = Store.GetNode(MountId, server.Id) ?? existing;
                await ApplyVersionAsync(current, version, false, ct).ConfigureAwait(false);
            }

            return;
        }

        if (server.ParentId is not { } parent)
        {
            return;
        }

        var parentRow = Store.GetNode(MountId, parent)
            ?? throw new FeedGapException($"Node {server.Id} arrived before its parent {parent}.");
        var parentPath = PathOf(parentRow);
        var path = RelPath.Combine(parentPath, server.Name);

        var clash = Store.FindChild(MountId, parent, server.Name);
        if (clash is not null)
        {
            await FreeNameAsync(clash, ct).ConfigureAwait(false);
        }

        var ignored = _rules.IsIgnored(path);
        var version2 = server.Version;
        var row = new NodeRow(
            MountId, server.Id, parent, server.Name, server.Kind, version2?.Id, version2?.Number ?? 0,
            version2?.Hash ?? default, version2?.Size ?? 0,
            server.Kind == NodeKind.Folder ? NodeState.Hot : NodeState.Placeholder,
            true, 0, epoch ?? 0, null);
        IReadOnlyList<ChunkRef>? adoptedChunks = null;

        if (parentRow.State == NodeState.Collided)
        {
            // Inside a folder that is not shown here, so not shown either.
            Store.UpsertNode(row with { State = NodeState.Collided });
            return;
        }

        // A file whose first version has not committed has no content to show yet, and a placeholder of size 0 would be
        // opened as an empty file. It is recorded and shown when the version arrives.
        var awaitingFirstVersion = server.Kind == NodeKind.File && version2 is null;
        var hidden = ignored || awaitingFirstVersion;

        if (!hidden && (await _adapter.GetStateAsync(path, ct).ConfigureAwait(false)).Exists
            && FindTwin(parent, server.Name, server.Id) is { } twin)
        {
            // What is at this path is a sibling whose name this file system cannot tell from this one. Showing both
            // would mix their content, so this one is recorded and kept off the disk until the clash goes away.
            LogCollided(path, twin);
            Store.UpsertNode(row with { State = NodeState.Collided });
            return;
        }

        if (!hidden)
        {
            if (server.Kind == NodeKind.Folder)
            {
                await MaterializeServerFolderAsync(path, row.NodeId, ct).ConfigureAwait(false);
            }
            else
            {
                var adopted = await MaterializeServerFileAsync(path, row, ct).ConfigureAwait(false);
                if (adopted is not null)
                {
                    row = row with { State = NodeState.Hot, LastAccessMs = _ctx.NowMs };
                    adoptedChunks = ToRefs(adopted);
                }
            }
        }

        Store.UpsertNode(row);
        if (hidden)
        {
            // Recorded but not put on disk: its empty path says nothing about the user, now or once it is shown.
            Store.SetShown(MountId, row.NodeId, false);
        }

        if (adoptedChunks is not null)
        {
            Store.ReplaceChunks(MountId, row.NodeId, adoptedChunks);
            AskForAdoptedLease(row.NodeId);
        }
    }

    private async Task MaterializeServerFolderAsync(string path, NodeId nodeId, CancellationToken ct)
    {
        var local = await _adapter.GetStateAsync(path, ct).ConfigureAwait(false);
        if (local.Exists && local.Kind == NodeKind.File)
        {
            await RelocateUnregisteredAsConflictAsync(path, ct).ConfigureAwait(false);
            local = LocalState.Missing;
        }

        if (!local.Exists)
        {
            await _adapter.MaterializePlaceholderAsync(new PlaceholderSpec(path, NodeKind.Folder, 0, 0, nodeId), ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Shows a server file locally. Returns the file's chunks when the path already held identical content, which is
    /// then adopted as the clean copy; returns null when a placeholder was materialised. Different content that
    /// happens to sit at the path is moved aside as a conflict copy, never overwritten.
    /// </summary>
    private async Task<Chunking.FileChunks?> MaterializeServerFileAsync(string path, NodeRow row, CancellationToken ct)
    {
        var local = await _adapter.GetStateAsync(path, ct).ConfigureAwait(false);
        if (local.Exists && local.Kind == NodeKind.Folder)
        {
            await RelocateUnregisteredAsConflictAsync(path, ct).ConfigureAwait(false);
            local = LocalState.Missing;
        }

        if (local.Exists && local.IsMaterialized)
        {
            var (chunks, generation) = await HashWithGenerationAsync(path, ct).ConfigureAwait(false);
            var identical = row.VersionNumber == 0 ? chunks.Size == 0 : chunks.Hash == row.Hash;
            if (identical && await _adapter.MarkCleanAsync(path, chunks.Hash, generation, ct).ConfigureAwait(false))
            {
                return chunks;
            }

            await RelocateUnregisteredAsConflictAsync(path, ct).ConfigureAwait(false);
        }

        await _adapter.MaterializePlaceholderAsync(SpecFor(path, row), ct).ConfigureAwait(false);
        return null;
    }

    private async Task ApplyVersionAsync(NodeRow row, VersionInfo version, bool fromThisDevice, CancellationToken ct)
    {
        if (row.Kind != NodeKind.File)
        {
            return;
        }

        if (version.Number <= row.VersionNumber)
        {
            // The version was recorded before the file could be shown (the show failed, and the feed brought the same
            // change again): the show is done again, now that the record can no longer say it is new.
            if (version.Number == row.VersionNumber && row.State == NodeState.Placeholder && !Store.IsShown(MountId, row.NodeId)
                && PathOf(row) is var path && !_rules.IsIgnored(path))
            {
                await ShowFirstVersionAsync(row, path, version, ct).ConfigureAwait(false);
            }

            return;
        }

        if (row.State == NodeState.Collided)
        {
            Store.SetServerVersion(MountId, row.NodeId, version.Id, version.Number, version.Hash, version.Size);
            return;
        }

        if (row.State == NodeState.Placeholder)
        {
            var path = PathOf(row);
            if (_rules.IsIgnored(path))
            {
                Store.SetServerVersion(MountId, row.NodeId, version.Id, version.Number, version.Hash, version.Size);
                return;
            }

            if (!Store.IsShown(MountId, row.NodeId))
            {
                await ShowFirstVersionAsync(row, path, version, ct).ConfigureAwait(false);
                return;
            }

            // The store says placeholder, but the disk decides: the catch-up runs before the local scan, and a write
            // can land inside the quiet period, so bytes may already sit in the placeholder.
            var local = await _adapter.GetStateAsync(path, ct).ConfigureAwait(false);
            if (local.Exists && local.IsMaterialized)
            {
                await SettleWrittenPlaceholderAsync(row, path, version, ct).ConfigureAwait(false);
                return;
            }

            if (!local.Exists)
            {
                // The user moved or deleted the placeholder; the local look at the path decides which. Putting a new
                // one here would undo either.
                Store.SetServerVersion(MountId, row.NodeId, version.Id, version.Number, version.Hash, version.Size);
                return;
            }

            // A placeholder still there gets the new size and version. The adapter never creates one here, so a move or
            // delete that lands after the look above is not undone either.
            try
            {
                await _adapter.UpdatePlaceholderAsync(
                    new PlaceholderSpec(path, NodeKind.File, version.Size, version.Number, row.NodeId), ct).ConfigureAwait(false);
            }
            catch (ConcurrentEditException)
            {
                // Written into between the look and the update; the adapter changed nothing.
                await SettleWrittenPlaceholderAsync(row, path, version, ct).ConfigureAwait(false);
                return;
            }

            Store.SetServerVersion(MountId, row.NodeId, version.Id, version.Number, version.Hash, version.Size);
            return;
        }

        if (fromThisDevice)
        {
            // Our own commit. An upload in flight records the version itself; one whose answer was lost left the file
            // dirty against the old version, and the next upload must be based on the one the server now has.
            if (row.State is NodeState.Dirty or NodeState.Uploading)
            {
                Store.SetServerVersion(MountId, row.NodeId, version.Id, version.Number, version.Hash, version.Size);
            }

            return;
        }

        await HandleLeaseLostAsync(row, version, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Puts a file on disk for the first time, now that it has content. The version is recorded first, so a stop before
    /// the file is shown leaves a node that the next start shows; a placeholder is created, never updated, because
    /// nothing was there to update.
    /// </summary>
    private async Task ShowFirstVersionAsync(NodeRow row, string path, VersionInfo version, CancellationToken ct)
    {
        Store.SetServerVersion(MountId, row.NodeId, version.Id, version.Number, version.Hash, version.Size);
        if (row.ParentId is { } parent && FindTwin(parent, row.Name, row.NodeId) is { } twin
            && (await _adapter.GetStateAsync(path, ct).ConfigureAwait(false)).Exists)
        {
            LogCollided(path, twin);
            Store.SetState(MountId, row.NodeId, NodeState.Collided);
            return;
        }

        if (Store.GetNode(MountId, row.NodeId) is { } current)
        {
            await ShowNodesAsync([current], ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Another device has taken the file, or committed a newer version of it. A clean copy goes back to a
    /// placeholder; a copy with undeclared edits is kept as a conflict copy, never destroyed.
    /// </summary>
    private async Task HandleLeaseLostAsync(NodeRow row, VersionInfo? newer, CancellationToken ct)
    {
        if (row.Kind != NodeKind.File)
        {
            return;
        }

        switch (row.State)
        {
            case NodeState.Placeholder:
            case NodeState.Collided:
                return;

            case NodeState.Hydrating:
                if (newer is not null && _hydratingVersion.TryGetValue(row.NodeId, out var fetching) && newer.Number <= fetching)
                {
                    // The feed is announcing the version this download already carries (the lease answer was ahead of it).
                    return;
                }

                _revokedWhileBusy[row.NodeId] = 0;
                return;

            case NodeState.Uploading:
                // The lease went while an upload was being prepared. Written on the row, so the upload (and a restart of
                // it) knows before it declares that this edit was made without the lease. A newer version is kept on its
                // own: the upload's completion rewrites the row, and must still find it.
                Store.InTransaction(() =>
                {
                    Store.SetState(MountId, row.NodeId, NodeState.Uploading, LeaseLostMarker);
                    if (newer is not null && newer.Number > (Store.GetRemoteNewer(MountId, row.NodeId)?.Number ?? 0))
                    {
                        Store.SetRemoteNewer(MountId, row.NodeId, newer);
                    }
                });

                return;

            case NodeState.Conflict:
                // A conflict is already being handled.
                return;
        }

        if (Store.GetRemoteNewer(MountId, row.NodeId) is { } pending
            && pending.Number > row.VersionNumber && pending.Number > (newer?.Number ?? 0))
        {
            newer = pending;
        }

        var path = PathOf(row);
        if (_rules.IsIgnored(path))
        {
            return;
        }

        var local = await _adapter.GetStateAsync(path, ct).ConfigureAwait(false);
        if (!local.Exists || !local.IsMaterialized)
        {
            ResetToPlaceholder(row, newer);
            return;
        }

        var dirty = row.State == NodeState.Dirty || local.IsDirty;
        if (dirty && IsReader)
        {
            // A reader's local edit can never be uploaded, so it is not turned into a conflict copy that would fail
            // the same way; the file is left as the user has it and the refused upload stays in the failed list.
            _log.LogInformation("A newer version of {Path} exists but this device cannot write; keeping the local edit.", path);
            return;
        }

        if (dirty)
        {
            // Hash the bytes: an adapter can call a file dirty after a touch that changed nothing.
            var (chunks, generation) = await HashWithGenerationAsync(path, ct).ConfigureAwait(false);
            if (newer is not null && chunks.Hash == newer.Hash
                && await _adapter.MarkCleanAsync(path, chunks.Hash, generation, ct).ConfigureAwait(false))
            {
                // The local bytes are the newer version itself (for instance our own commit seen again after a
                // re-list): adopt it instead of making a copy of a file that already is the server's.
                Store.InTransaction(() =>
                {
                    Store.SetContent(MountId, row.NodeId, NodeState.Hot, newer.Id, newer.Number, newer.Hash, newer.Size, _ctx.NowMs);
                    Store.SetRemoteNewer(MountId, row.NodeId, null);
                    Store.ReplaceChunks(MountId, row.NodeId, ToRefs(chunks));
                    Store.DeleteQueuedTransfers(MountId, row.NodeId, TransferKind.Upload);
                });
                AskForAdoptedLease(row.NodeId);
                return;
            }

            // Eviction checks the adapter's clean record. Refresh it for a touch only if the exact
            // generation we hashed is still there. A later save must survive as a conflict copy.
            dirty = row.VersionNumber == 0 || chunks.Hash != row.Hash
                || !await _adapter.MarkCleanAsync(path, chunks.Hash, generation, ct).ConfigureAwait(false);
        }

        if (!dirty)
        {
            var spec = new PlaceholderSpec(path, NodeKind.File, newer?.Size ?? row.Size, newer?.Number ?? row.VersionNumber, row.NodeId);
            try
            {
                await _adapter.EvictAsync(spec, ct).ConfigureAwait(false);
                Store.DeleteQueuedTransfers(MountId, row.NodeId, TransferKind.Upload);
                ResetToPlaceholder(row, newer);
                return;
            }
            catch (ConcurrentEditException)
            {
                // Written to after it was hashed: the adapter kept it, and it is an edit made without the lease now.
                _log.LogInformation("{Path} changed while it was being evicted; keeping it as a conflict copy.", path);
            }
        }

        await ConflictCopyAsync(row, newer, ct).ConfigureAwait(false);
    }

    private void ResetToPlaceholder(NodeRow row, VersionInfo? newer)
    {
        Store.InTransaction(() =>
        {
            Store.SetState(MountId, row.NodeId, NodeState.Placeholder);
            Store.ReplaceChunks(MountId, row.NodeId, []);
            Store.SetRemoteNewer(MountId, row.NodeId, null);
            if (newer is not null)
            {
                Store.SetServerVersion(MountId, row.NodeId, newer.Id, newer.Number, newer.Hash, newer.Size);
            }
        });
    }

    private async Task MoveRowAsync(NodeRow row, NodeId newParentId, string newName, CancellationToken ct)
    {
        var newParent = Store.GetNode(MountId, newParentId)
            ?? throw new FeedGapException($"Node {row.NodeId} moved under unknown folder {newParentId}.");
        var oldPath = PathOf(row);
        var newPath = RelPath.Combine(PathOf(newParent), newName);

        var clash = Store.FindChild(MountId, newParentId, newName);
        if (clash is not null && clash.NodeId != row.NodeId)
        {
            await FreeNameAsync(clash, ct).ConfigureAwait(false);
        }

        var oldParentId = row.ParentId;
        var oldIgnored = _rules.IsIgnored(oldPath);
        var newIgnored = _rules.IsIgnored(newPath);
        var newParentCollided = newParent.State == NodeState.Collided;
        var twin = newIgnored || newParentCollided ? null : FindTwin(newParentId, newName, row.NodeId);
        var lands = twin is not null && (await _adapter.GetStateAsync(newPath, ct).ConfigureAwait(false)).Exists;

        if (row.State == NodeState.Collided)
        {
            Store.SetParentAndName(MountId, row.NodeId, newParentId, newName);
            if (!newParentCollided && !lands && !newIgnored)
            {
                await ReviveCollidedAsync(newParentId, ct).ConfigureAwait(false);
            }

            return;
        }

        if (newParentCollided || lands)
        {
            // The new name is a sibling's on this file system (or lies inside a folder not shown here): the node's
            // local copy goes, keeping any edit as a new file, and the node is recorded without being shown.
            var subtree = Store.GetSubtree(MountId, row.NodeId);
            if (!oldIgnored)
            {
                await RemoveLocalCopyAsync(subtree, ct).ConfigureAwait(false);
            }

            Store.InTransaction(() =>
            {
                Store.SetParentAndName(MountId, row.NodeId, newParentId, newName);
                foreach (var item in subtree)
                {
                    Store.SetState(MountId, item.NodeId, NodeState.Collided);
                    Store.ReplaceChunks(MountId, item.NodeId, []);
                }
            });
            if (twin is not null)
            {
                LogCollided(newPath, twin);
            }
        }
        else
        {
            if (!Store.IsShown(MountId, row.NodeId) && row.Kind == NodeKind.File && !oldIgnored)
            {
                // Waiting for its first version: nothing is on disk to move, and it appears at its new place.
                Store.SetParentAndName(MountId, row.NodeId, newParentId, newName);
            }
            else if (!oldIgnored && !newIgnored)
            {
                await _adapter.MoveAsync(oldPath, newPath, ct).ConfigureAwait(false);
                Store.SetParentAndName(MountId, row.NodeId, newParentId, newName);
                ScheduleMovedFolder(row);
            }
            else if (!oldIgnored)
            {
                // Into an ignored path: what is on disk goes with its node, so the old name is not left holding files that
                // would read as new ones there.
                try
                {
                    await _adapter.MoveAsync(oldPath, newPath, ct).ConfigureAwait(false);
                }
                catch (IOException ex) when (!DiskPressure.IsFull(ex))
                {
                    _log.LogWarning(ex, "Could not move {Path} into the ignored {NewPath}; leaving it where it is.", oldPath, newPath);
                }

                Store.SetParentAndName(MountId, row.NodeId, newParentId, newName);
            }
            else
            {
                Store.SetParentAndName(MountId, row.NodeId, newParentId, newName);
                if (!newIgnored)
                {
                    // Out of an ignored path: the node and everything under it were never put on disk; they are now.
                    await ShowNodesAsync(Store.GetSubtree(MountId, row.NodeId).Reverse().ToList(), ct).ConfigureAwait(false);
                }
            }
        }

        if (oldParentId is { } previous)
        {
            await ReviveCollidedAsync(previous, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Removes a node the server no longer has, with its subtree. Placeholders and clean files are removed from disk;
    /// a file with edits not yet uploaded stays and is registered again as a new file.
    /// </summary>
    private async Task ApplyRemoteDeleteAsync(NodeId nodeId, CancellationToken ct)
    {
        var subtree = Store.GetSubtree(MountId, nodeId);
        if (subtree.Count == 0)
        {
            return;
        }

        var paths = new Dictionary<NodeId, string>(subtree.Count);
        foreach (var row in subtree)
        {
            if (Store.GetPath(MountId, row.NodeId) is { } path)
            {
                paths[row.NodeId] = path;
            }
        }

        var kept = new List<string>();
        foreach (var row in subtree)
        {
            if (row.State == NodeState.Collided || !Store.IsShown(MountId, row.NodeId)
                || !paths.TryGetValue(row.NodeId, out var path) || _rules.IsIgnored(path))
            {
                // A collided node has nothing on disk: what is at its path belongs to its sibling. A node never shown
                // has none either, and the same path may now hold another node's file.
                continue;
            }

            if (row.Kind == NodeKind.File)
            {
                var keep = row.State is NodeState.Dirty or NodeState.Uploading or NodeState.Conflict;
                if (!keep && row.State is NodeState.Hot or NodeState.Placeholder)
                {
                    // Placeholders are looked at too: something may have been written into one.
                    var local = await _adapter.GetStateAsync(path, ct).ConfigureAwait(false);
                    keep = local.IsDirty;
                }

                if (keep)
                {
                    kept.Add(path);
                    continue;
                }
            }

            try
            {
                await _adapter.RemoveAsync(path, ct).ConfigureAwait(false);
            }
            catch (ConcurrentEditException)
            {
                // Written to after the look above; the adapter removed nothing, and the edit is kept as a new file.
                kept.Add(path);
            }
        }

        var parentId = subtree[^1].ParentId;
        Store.DeleteNodes(MountId, subtree.Select(r => r.NodeId));
        foreach (var path in kept)
        {
            QueuePath(path);
        }

        if (parentId is { } parent)
        {
            await ReviveCollidedAsync(parent, ct).ConfigureAwait(false);
        }
    }
}
