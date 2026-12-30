using Drive.Contracts;
using Drive.Contracts.Errors;
using Drive.Contracts.Nodes;
using Drive.Contracts.Sync;
using Drive.Sync.Control;
using Drive.Sync.Folder;
using Drive.Sync.Platform;
using Drive.Sync.State;
using Microsoft.Extensions.Logging;

namespace Drive.Sync.Engine;

internal sealed partial class MountEngine
{
    // ---- download ----

    private async Task DownloadAsync(PrefetchedLease? prefetched, TransferRow transfer, CancellationToken ct)
    {
        BeginLeaseUse(transfer.NodeId);
        try
        {
            var node = Store.GetNode(MountId, transfer.NodeId);
            if (node is not { Kind: NodeKind.File, State: NodeState.Placeholder })
            {
                return;
            }

            var path = PathOf(node);
            if (_rules.IsIgnored(path))
            {
                return;
            }

            // An eviction drops the downloads queued for a file it takes back to a placeholder: they were queued for a
            // copy that has since been made, and running one now would bring back a file the user just made cold. A
            // lease granted for it in a batch is not wanted either.
            if (!Store.TransferExists(transfer.Id))
            {
                await AfterDiscardedDownloadAsync(node.NodeId, path, prefetched?.Grant ?? 0, ct).ConfigureAwait(false);
                return;
            }

            var (lease, grant) = await AcquireLeaseAsync(node.NodeId, path, prefetched, ct).ConfigureAwait(false);
            await StepAsync("download:leased", ct).ConfigureAwait(false);
            if (await HydrateAsync(node, path, lease, ct, transfer.Id).ConfigureAwait(false))
            {
                await AfterDiscardedDownloadAsync(node.NodeId, path, grant, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            EndLeaseUse(transfer.NodeId);
            await StepAsync("download:finished", ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// A queued download an eviction removed does nothing, and leaves nothing behind: the lease granted for it goes back
    /// unless an open or another download has asked since or is still under way, and the path is looked at again, so
    /// whatever the user did to the file meanwhile is acted on.
    /// </summary>
    private async Task AfterDiscardedDownloadAsync(NodeId nodeId, string path, long grant, CancellationToken ct)
    {
        QueuePath(path, TimeSpan.Zero);
        if (IsReader || grant <= 0)
        {
            return;
        }

        try
        {
            // Inside the write gate, where every grant is noted: a grant after this one, or another hydration of the
            // file in progress, means the lease is wanted, and it is kept.
            await MountWriteAsync(
                async () =>
                {
                    if (Store.GetNode(MountId, nodeId) is { State: NodeState.Placeholder }
                        && _grants.GetValueOrDefault(nodeId) == grant
                        && _leaseUsers.GetValueOrDefault(nodeId) <= 1)
                    {
                        await Api.ReleaseLeaseAsync(nodeId, ct).ConfigureAwait(false);
                    }

                    return 0;
                },
                0,
                ct).ConfigureAwait(false);
        }
        catch (DriveApiException ex)
        {
            _log.LogWarning(ex, "Could not release the lease on {Path} after dropping its download; it will expire.", path);
        }
        catch (HttpRequestException ex)
        {
            _log.LogWarning(ex, "Could not release the lease on {Path} after dropping its download; it will expire.", path);
        }
    }

    /// <summary>
    /// Downloads the lease's version into a temp file, verifying every chunk and the whole file, then hands it to the
    /// adapter. Chunks the file's previous local content already has are copied from disk instead of fetched.
    /// </summary>
    /// <remarks><paramref name="transferId"/> names the queued download this runs for; it is null for an open or a refresh.</remarks>
    /// <returns>Whether the queued download was found removed by an eviction, and nothing was done.</returns>
    private async Task<bool> HydrateAsync(NodeRow node, string path, LeaseInfo lease, CancellationToken ct, long? transferId = null)
    {
        // One hydration of a file at a time: a pull and a queued download of the same file would otherwise both
        // write it, the second after the user had already started editing the first one's result.
        var gate = _hydrationGates.GetOrAdd(node.NodeId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var current = Store.GetNode(MountId, node.NodeId);
            if (current is null || (node.State == NodeState.Placeholder && current.State != NodeState.Placeholder))
            {
                return false;
            }

            return await HydrateGuardedAsync(current, path, lease, transferId, ct).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<bool> HydrateGuardedAsync(NodeRow node, string path, LeaseInfo lease, long? transferId, CancellationToken ct)
    {
        var wasPlaceholder = node.State == NodeState.Placeholder;
        var version = lease.Version;
        if (GrantRevoked(node.NodeId, lease))
        {
            // Another device took the file after this grant was handed out (a batch grant waits for its turn): nothing
            // is fetched under it, and the file stays as it is.
            _log.LogInformation("Not downloading {Path}: the lease it was granted under has been taken.", path);
            return false;
        }

        // Recorded before the download starts: a revocation of an older grant that arrives meanwhile is then stale,
        // not the loss of the lease this download runs under.
        if (lease.Generation > 0)
        {
            Store.SetLeaseGeneration(MountId, node.NodeId, lease.Generation);
        }

        _revokedWhileBusy.TryRemove(node.NodeId, out _);
        _hydratingVersion[node.NodeId] = version?.Number ?? 0;
        if (transferId is { } queued)
        {
            // Decided once, under the tree lock an eviction holds while it drops downloads, and before the file is
            // marked as downloading or anything is fetched: a download the eviction removed never starts, and one that
            // starts cannot be removed, since only a hot file is evicted.
            var kept = await WithTreeLockAsync(
                () =>
                {
                    if (!Store.TransferExists(queued))
                    {
                        return Task.FromResult(false);
                    }

                    if (wasPlaceholder)
                    {
                        Store.SetState(MountId, node.NodeId, NodeState.Hydrating);
                    }

                    return Task.FromResult(true);
                },
                ct).ConfigureAwait(false);
            if (!kept)
            {
                _hydratingVersion.TryRemove(node.NodeId, out _);
                return true;
            }
        }
        else if (wasPlaceholder)
        {
            Store.SetState(MountId, node.NodeId, NodeState.Hydrating);
        }

        Directory.CreateDirectory(_ctx.TempDirectory);
        var temp = Path.Combine(_ctx.TempDirectory, $"{Guid.NewGuid():N}.part");
        try
        {
            VersionChunkList? list = null;
            if (version is not null)
            {
                list = await Api.GetVersionChunksAsync(version.Id, ct).ConfigureAwait(false);
            }

            if (list is null)
            {
                await using var empty = File.Create(temp);
            }
            else
            {
                PreviousContentChunkSource? previous = null;
                try
                {
                    var known = wasPlaceholder ? [] : Store.GetChunks(MountId, node.NodeId);
                    if (known.Count > 0)
                    {
                        var stream = await _adapter.OpenReadAsync(path, ct).ConfigureAwait(false);
                        if (stream.CanSeek)
                        {
                            previous = new PreviousContentChunkSource(stream, known);
                        }
                        else
                        {
                            await stream.DisposeAsync().ConfigureAwait(false);
                        }
                    }

                    await _downloader.DownloadAsync(MountId, list, temp, previous, ct).ConfigureAwait(false);
                }
                finally
                {
                    previous?.Dispose();
                }
            }

            await WithTreeLockAsync(async () =>
            {
                var fresh = Store.GetNode(MountId, node.NodeId);
                if (fresh is null)
                {
                    return;
                }

                var currentPath = PathOf(fresh);
                if (_revokedWhileBusy.TryRemove(node.NodeId, out _) | GrantRevoked(node.NodeId, lease))
                {
                    // Another device took the file while it downloaded; what arrived is already stale.
                    if (wasPlaceholder)
                    {
                        Store.SetState(MountId, node.NodeId, NodeState.Placeholder);
                    }

                    return;
                }

                if (transferId is { } id && !Store.TransferExists(id))
                {
                    // Not reached while the decision above holds (only a hot file is evicted); kept so a download whose
                    // transfer is gone never installs, and the path is looked at again for anything written meanwhile.
                    if (wasPlaceholder)
                    {
                        Store.SetState(MountId, node.NodeId, NodeState.Placeholder);
                    }

                    QueuePath(currentPath, TimeSpan.Zero);
                    return;
                }

                var local = await _adapter.GetStateAsync(currentPath, ct).ConfigureAwait(false);
                if (local.Unavailable)
                {
                    // Not reachable right now: neither installed nor taken for a deletion; the download is tried again.
                    throw new IOException($"'{currentPath}' cannot be reached right now.");
                }

                if (!local.Exists)
                {
                    // The user deleted or moved the file while it downloaded. Installing it would bring it back and lose
                    // that deletion; the look at the path decides what happened instead.
                    if (wasPlaceholder)
                    {
                        Store.SetState(MountId, node.NodeId, NodeState.Placeholder);
                    }

                    QueuePath(currentPath, TimeSpan.Zero);
                    return;
                }

                if (local.Exists && local.IsMaterialized && local.IsDirty)
                {
                    // Someone wrote to the file while it downloaded. Their edit is the only copy of it: keep it,
                    // and let the next look at the path upload it.
                    if (wasPlaceholder)
                    {
                        Store.SetState(MountId, node.NodeId, NodeState.Placeholder);
                    }

                    QueuePath(currentPath, TimeSpan.Zero);
                    return;
                }

                try
                {
                    await using var content = File.OpenRead(temp);
                    await _adapter.HydrateAsync(currentPath, content, version?.Number ?? 0, ct).ConfigureAwait(false);
                }
                catch (ConcurrentEditException)
                {
                    // The same protection one step later: an edit landed while the file was being swapped in.
                    if (wasPlaceholder)
                    {
                        Store.SetState(MountId, node.NodeId, NodeState.Placeholder);
                    }

                    QueuePath(currentPath, TimeSpan.Zero);
                    return;
                }

                NoteRetentionChange(currentPath);
                Store.InTransaction(() =>
                {
                    Store.SetContent(
                        MountId, node.NodeId, NodeState.Hot, version?.Id, version?.Number ?? 0,
                        version?.Hash ?? default, version?.Size ?? 0, _ctx.NowMs);
                    Store.ReplaceChunks(MountId, node.NodeId, list?.Chunks ?? []);
                });
                RememberLease(node.NodeId, IsReader ? null : lease.ExpiresAt, lease.Generation);
            }, ct).ConfigureAwait(false);
        }
        catch
        {
            if (wasPlaceholder && Store.GetNode(MountId, node.NodeId) is { State: NodeState.Hydrating })
            {
                Store.SetState(MountId, node.NodeId, NodeState.Placeholder);
            }

            throw;
        }
        finally
        {
            _hydratingVersion.TryRemove(node.NodeId, out _);
            DeleteQuietly(temp);
        }
        return false;
    }

    /// <summary>Whether the feed has said this device lost the lease at or after the generation <paramref name="lease"/> was granted as.</summary>
    private bool GrantRevoked(NodeId nodeId, LeaseInfo lease) =>
        lease.Generation > 0 && Store.GetLeaseLost(MountId, nodeId) >= lease.Generation;

    private void DeleteQuietly(string file)
    {
        try
        {
            File.Delete(file);
        }
        catch (IOException ex)
        {
            _log.LogWarning(ex, "Could not delete the temporary file {File}.", file);
        }
        catch (UnauthorizedAccessException ex)
        {
            _log.LogWarning(ex, "Could not delete the temporary file {File}.", file);
        }
    }

    // ---- pull ----

    /// <summary>
    /// Pulls a path. For a file that is cold and <paramref name="wait"/> is set, the file itself is hydrated before
    /// this returns (and fails with <see cref="Platform.PendingUploadException"/> while another device is uploading
    /// it); the rest of its project, up to the nearest root marker, is queued for download behind it.
    /// </summary>
    public async Task<PullResult> PullAsync(string path, bool wait, CancellationToken ct, bool fromPlatform = false)
    {
        // A placeholder appears on disk a moment before its node is stored (in that order on purpose: a crash in
        // between leaves a placeholder nothing owns, never a stored node whose path is missing, which would read as a
        // deletion). Whatever is applying the server's tree holds the tree lock across both, so waiting for it closes
        // the gap for an open that names the new file.
        var node = FindByPath(path)
            ?? await WithTreeLockAsync(() => Task.FromResult(FindByPath(path)), ct).ConfigureAwait(false)
            ?? throw new SyncRequestException(ControlErrors.PathNotFound, $"'{path}' is not in this mount.");
        if (_rules.IsIgnored(path))
        {
            throw new SyncRequestException(ControlErrors.BadRequest, $"'{path}' is ignored by this mount's rules.");
        }

        NoteRetentionChange(path);
        Store.Touch(MountId, node.NodeId, _ctx.NowMs);
        var hydrated = false;
        string scope;
        var recursive = true;

        if (node.Kind == NodeKind.File)
        {
            while (wait && node.State == NodeState.Hydrating)
            {
                // A queued download of this file is under way. Waiting for it, rather than answering at once, is what
                // keeps an open from being answered without content; afterwards the file is decided as it is then.
                var gate = _hydrationGates.GetOrAdd(node.NodeId, _ => new SemaphoreSlim(1, 1));
                await gate.WaitAsync(ct).ConfigureAwait(false);
                gate.Release();
                node = Store.GetNode(MountId, node.NodeId)
                    ?? throw new SyncRequestException(ControlErrors.PathNotFound, $"'{path}' is not in this mount.");
            }

            if (node.State == NodeState.Hot)
            {
                var onDisk = await _adapter.GetStateAsync(path, ct).ConfigureAwait(false);
                if (!onDisk.Exists && !onDisk.Unavailable)
                {
                    // Deleted or moved since the engine last looked: an open must not be told it has content. The look
                    // at the path decides which it was.
                    QueuePath(path, TimeSpan.Zero);
                    throw new SyncRequestException(ControlErrors.PathNotFound, $"'{path}' is no longer there.");
                }

                if (onDisk.Exists && (!onDisk.IsMaterialized || (!fromPlatform && _adapter.PrepareLocalPull(path))))
                {
                    // The platform dropped the content by itself (the user, or low disk space); what the engine
                    // calls hot is a placeholder again, so it is downloaded like one.
                    Store.InTransaction(() =>
                    {
                        Store.SetState(MountId, node.NodeId, NodeState.Placeholder);
                        Store.ReplaceChunks(MountId, node.NodeId, []);
                    });
                    node = node with { State = NodeState.Placeholder };
                }
            }

            if (node.State == NodeState.Placeholder)
            {
                if (wait)
                {
                    await HydrateNowAsync(node, path, ct).ConfigureAwait(false);

                    // A hydration can end without content: another device took the file while it downloaded, or
                    // bytes were written into the placeholder meanwhile. An open is never answered as if it had
                    // content; it fails and can be tried again.
                    if (Store.GetNode(MountId, node.NodeId) is not { State: NodeState.Hot or NodeState.Dirty or NodeState.Uploading })
                    {
                        throw new SyncRequestException(
                            ControlErrors.NotLocal, $"'{path}' could not be made local just now (another device or another write got to it first); try again.");
                    }

                    hydrated = true;
                }
                else
                {
                    Store.Enqueue(MountId, TransferKind.Download, node.NodeId, 10, _ctx.NowMs);
                    _workSignal.Set();
                }
            }
            else if (node.State == NodeState.Hot)
            {
                hydrated = true;
                if (wait && LeaseNeedsCheckOnOpen(node))
                {
                    await RefreshIfStaleAsync(node, path, ct).ConfigureAwait(false);
                }
            }
            else
            {
                hydrated = node.State is NodeState.Dirty or NodeState.Uploading;
            }

            if (FindProjectRoot(path) is not { } project)
            {
                return new PullResult(path, hydrated, 0, 0);
            }

            (scope, recursive) = project;
        }
        else
        {
            scope = path;
        }

        var (queued, already) = QueueSubtree(scope, node.NodeId, recursive, renew: node.Kind == NodeKind.Folder);
        return new PullResult(path, hydrated, queued, already);
    }

    private async Task HydrateNowAsync(NodeRow node, string path, CancellationToken ct)
    {
        await _interactiveSlots.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            BeginLeaseUse(node.NodeId);
            try
            {
                var (lease, _) = await AcquireLeaseAsync(node.NodeId, path, null, ct).ConfigureAwait(false);
                await HydrateAsync(node, path, lease, ct).ConfigureAwait(false);
                // A queued download for the same file has nothing left to do.
                Store.DeleteQueuedTransfers(MountId, node.NodeId, TransferKind.Download);
            }
            finally
            {
                EndLeaseUse(node.NodeId);
            }
        }
        finally
        {
            _interactiveSlots.Release();
        }
    }

    /// <summary>
    /// Opening a hot file is a read of what is on disk and needs no answer from the server while the lease is believed
    /// good: the feed tells this device when it is not. Only a file whose lease may have lapsed (or was never recorded)
    /// asks, to learn of a newer version the feed has not yet delivered. A refusal or an unreachable server leaves the
    /// local copy in use: an upload by another device supersedes it through the feed, never by failing the open.
    /// </summary>
    private bool LeaseNeedsCheckOnOpen(NodeRow node) =>
        !IsReader && Store.GetLeaseUntil(MountId, node.NodeId) <= _ctx.NowMs + (long)_ctx.Options.LeaseRenewBefore.TotalMilliseconds;

    private async Task RefreshIfStaleAsync(NodeRow node, string path, CancellationToken ct)
    {
        var local = await _adapter.GetStateAsync(path, ct).ConfigureAwait(false);
        if (local.IsDirty)
        {
            return;
        }

        await _interactiveSlots.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (Store.GetLeaseGeneration(MountId, node.NodeId) is var generation and > 0)
            {
                // The grant this device holds is renewed as itself, never taken back from another device. A refusal
                // does not fail the open: the copy is the last one this device synced, and the next renewal pass (or
                // the feed's notice) settles it, evicting a clean copy and keeping an edit as a conflict copy.
                var renewal = await MountWriteAsync(
                    () => Api.RenewLeaseAsync(node.NodeId, new RenewLeaseRequest(generation), ct), 0, ct, urgent: true).ConfigureAwait(false);
                if (renewal.Lease is { } renewed)
                {
                    if (renewed.Version is { } newer && newer.Number > node.VersionNumber)
                    {
                        await HydrateAsync(node, path, renewed, ct).ConfigureAwait(false);
                    }
                    else
                    {
                        RememberLease(node.NodeId, renewed.ExpiresAt, renewed.Generation);
                    }

                    return;
                }

                if (renewal.ErrorCode != ErrorCodes.LeaseNotHeld
                    && !(renewal.ErrorCode == ErrorCodes.LeaseLapsed && renewal.CurrentGeneration == generation))
                {
                    if (renewal.ErrorCode != ErrorCodes.NotFound)
                    {
                        Store.SetLeaseUntil(MountId, node.NodeId, 0);
                    }

                    return;
                }
            }

            var (lease, taken, _) = await RequestLeaseInGateAsync(node.NodeId, path, ct).ConfigureAwait(false);
            if (lease.Version is { } version && version.Number > node.VersionNumber)
            {
                await HydrateAsync(node, path, lease, ct).ConfigureAwait(false);
            }
            else if (taken)
            {
                // The open took the lease back from another device; an edit made meanwhile is not the file's.
                await WithTreeLockAsync(() => KeepCopyAfterTakeoverAsync(node.NodeId, lease, ct), ct).ConfigureAwait(false);
            }
            else
            {
                RememberLease(node.NodeId, lease.ExpiresAt, lease.Generation);
            }
        }
        catch (Exception ex) when (Failure.IsOffline(ex) || ex is PendingUploadException)
        {
            // The file is already here and usable; staleness is only checked when the server can say.
            _log.LogInformation(ex, "Could not check whether {Path} is up to date; using the local copy.", path);
        }
        finally
        {
            _interactiveSlots.Release();
        }
    }

    /// <summary>
    /// What to pull along with a file. The nearest folder up the tree that holds a root marker, with everything under
    /// it. A file with no project around it (for instance one at the top of a mount that holds many) pulls only the
    /// files beside it, never the folders below. A folder that holds a no-pull marker is never a project, whatever
    /// else it holds: a file opened in it pulls nothing along (null), and the search from further down stops there,
    /// so it cannot reach a larger project above.
    /// </summary>
    private (string Scope, bool Recursive)? FindProjectRoot(string filePath)
    {
        var fallback = RelPath.Parent(filePath);
        var folder = fallback;
        while (true)
        {
            if (FindByPath(folder) is { Kind: NodeKind.Folder } row)
            {
                var names = Store.ListChildren(MountId, row.NodeId).Select(c => c.Name).ToList();
                if (names.Any(_rules.IsNoPullMarker))
                {
                    return folder == fallback ? null : (fallback, false);
                }

                if (names.Any(_rules.IsRootMarker))
                {
                    return (folder, true);
                }
            }

            if (folder.Length == 0)
            {
                return (fallback, false);
            }

            folder = RelPath.Parent(folder);
        }
    }

    private (int Queued, int AlreadyLocal) QueueSubtree(string rootPath, NodeId exclude, bool recursive, bool renew)
    {
        var root = FindByPath(rootPath);
        if (root is null)
        {
            return (0, 0);
        }

        var queued = 0;
        var already = 0;
        var folders = new Stack<(NodeRow Row, string Path)>();
        folders.Push((root, rootPath));
        while (folders.TryPop(out var folder))
        {
            var children = Store.ListChildren(MountId, folder.Row.NodeId);
            // Avoid probing a whole project on every File Provider fetch. Only explicit folder pulls
            // recheck hot children, outside the store transaction and without opening file contents.
            var dropped = new HashSet<NodeId>();
            if (renew)
            {
                foreach (var file in children)
                {
                    if (file.Kind == NodeKind.File && file.State == NodeState.Hot)
                    {
                        var path = RelPath.Combine(folder.Path, file.Name);
                        if (!_rules.IsIgnored(path) && _adapter.PrepareLocalPull(path))
                        {
                            dropped.Add(file.NodeId);
                        }
                    }
                }
            }

            Store.InTransaction(() =>
            {
                var now = _ctx.NowMs;
                if (renew)
                {
                    NoteRetentionChange(folder.Path);
                    Store.Touch(MountId, folder.Row.NodeId, now);
                }

                foreach (var child in children)
                {
                    var childPath = RelPath.Combine(folder.Path, child.Name);
                    if (_rules.IsIgnored(childPath))
                    {
                        continue;
                    }

                    if (child.Kind == NodeKind.Folder)
                    {
                        if (recursive)
                        {
                            folders.Push((child, childPath));
                        }
                    }
                    else if (child.NodeId == exclude || !Store.IsShown(MountId, child.NodeId))
                    {
                        // A file still waiting for its first version is not on disk, and has nothing to download.
                        continue;
                    }
                    else if (dropped.Contains(child.NodeId) && Store.GetNode(MountId, child.NodeId) == child
                        && Store.GetPath(MountId, child.NodeId) == childPath
                        && !Store.ListTransfersForNode(MountId, child.NodeId).Any(t => t.Kind != TransferKind.Download))
                    {
                        Store.SetState(MountId, child.NodeId, NodeState.Placeholder);
                        Store.ReplaceChunks(MountId, child.NodeId, []);
                        Store.Enqueue(MountId, TransferKind.Download, child.NodeId, 0, now);
                        queued++;
                    }
                    else if (child.State == NodeState.Placeholder)
                    {
                        Store.Enqueue(MountId, TransferKind.Download, child.NodeId, 0, _ctx.NowMs);
                        queued++;
                    }
                    else
                    {
                        already++;
                        if (renew && child.State is NodeState.Hot or NodeState.Dirty or NodeState.Uploading)
                        {
                            Store.Touch(MountId, child.NodeId, now);
                        }
                    }
                }
            });
        }

        _workSignal.Set();
        return (queued, already);
    }

    // ---- evict ----

    /// <summary>Returns clean files at or under <paramref name="path"/> to placeholders.</summary>
    public async Task<EvictResult> EvictAsync(string path, CancellationToken ct)
    {
        var node = FindByPath(path) ?? throw new SyncRequestException(ControlErrors.PathNotFound, $"'{path}' is not in this mount.");
        var evicted = 0;
        var skipped = 0;
        foreach (var file in Store.GetSubtree(MountId, node.NodeId).Where(r => r.Kind == NodeKind.File))
        {
            switch (file.State)
            {
                case NodeState.Placeholder:
                    break;
                case NodeState.Hot:
                    if (await EvictNodeAsync(file.NodeId, ct).ConfigureAwait(false))
                    {
                        evicted++;
                    }
                    else
                    {
                        skipped++;
                    }

                    break;
                default:
                    skipped++;
                    break;
            }
        }

        if (node.Kind == NodeKind.File && evicted == 0 && skipped > 0)
        {
            throw new SyncRequestException(ControlErrors.Dirty, $"'{path}' has changes that are not uploaded yet.");
        }

        return new EvictResult(evicted, skipped);
    }

    /// <summary>Evicts one clean, fully uploaded file and lets the server know the device no longer holds it.</summary>
    private async Task<bool> EvictNodeAsync(NodeId nodeId, CancellationToken ct, RetentionPass? pass = null, ColdCandidate? candidate = null)
    {
        var evictedGeneration = 0L;
        var grantsBefore = _grants.GetValueOrDefault(nodeId);
        var done = await WithTreeLockAsync(async () =>
        {
            var row = Store.GetNode(MountId, nodeId);
            // Only work that carries a change of this device's (an upload, a rename, a delete) keeps the copy. A download
            // still queued for a hot file was queued while it was a placeholder, for the copy that is now here.
            if (row is not { State: NodeState.Hot, Kind: NodeKind.File }
                || Store.ListTransfersForNode(MountId, nodeId).Any(t => t.Kind != TransferKind.Download))
            {
                return false;
            }

            var path = PathOf(row);
            if (pass is not null && (candidate is null || path != candidate.Path || !RetentionCurrent(pass)
                || row.LastAccessMs >= pass.ColdCutoff || candidate.Project?.Eligible(pass.ColdCutoff) == false
                || !SafeColdPath(pass, path) || !RetentionCandidateCurrent(pass, path, candidate.Project)))
            {
                return false;
            }

            var local = await _adapter.GetStateAsync(path, ct).ConfigureAwait(false);
            if (local.IsDirty || (pass is not null && (local.Unavailable || local.MovedFrom is not null || local.MovedTo is not null)))
            {
                if (candidate?.Project is { } project)
                {
                    project.Blocked = true;
                }

                return false;
            }

            if (pass is not null)
            {
                if (!RetentionCurrent(pass) || !SafeColdPath(pass, path) || !RetentionCandidateCurrent(pass, path, candidate?.Project))
                {
                    return false;
                }

                if (pass.ReliableReads)
                {
                    if (local.AccessedAt is not { } accessed)
                    {
                        return false;
                    }

                    if (accessed.ToUnixTimeMilliseconds() >= pass.ColdCutoff)
                    {
                        if (candidate?.Project is { } project)
                        {
                            project.LastActivity = Math.Max(project.LastActivity, Math.Min(pass.Now, accessed.ToUnixTimeMilliseconds()));
                        }

                        Store.Touch(MountId, nodeId, Math.Min(pass.Now, accessed.ToUnixTimeMilliseconds()));
                        return false;
                    }
                }
            }

            evictedGeneration = Store.GetLeaseGeneration(MountId, nodeId);
            if (local.Exists && local.IsMaterialized)
            {
                try
                {
                    if (pass is null)
                    {
                        await _adapter.EvictAsync(SpecFor(path, row), ct).ConfigureAwait(false);
                    }
                    else
                    {
                        var expectedRoot = pass.Root is { } root && pass.Fs is { } verifiedFs
                            ? (verifiedFs.Root, root.Device, root.Inode) : ((string, long, long)?)null;
                        await _adapter.EvictForMaintenanceAsync(SpecFor(path, row), expectedRoot, ct).ConfigureAwait(false);
                    }
                }
                catch (LocalContentUnreadableException ex)
                {
                    if (candidate?.Project is { } project)
                    {
                        project.Blocked = true;
                    }

                    // Cannot be compared with what the server has while the platform refuses the read: not an edit, so
                    // nothing is evicted and no conflict copy is made. It is looked at again later.
                    QueuePath(path, DeferUnreadable(path, ex));
                    return false;
                }
                catch (IOException ex)
                {
                    if (candidate?.Project is { } project)
                    {
                        project.Blocked = true;
                    }

                    // Not evictable now: written to after the look above (ConcurrentEditException), or the adapter has
                    // edits of its own it has not handed over. Nothing changed; the file stays as it is and is looked
                    // at again, which uploads an edit if there is one.
                    _log.LogInformation(ex, "{Path} was not evicted; looking at it again.", path);
                    QueuePath(path, TimeSpan.Zero);
                    return false;
                }
            }

            if (pass?.Fs is { } fs)
            {
                pass.EvictionEchoes[RetentionPathKey(path)] = FolderFs.EntryId(fs.FullPath(path));
            }

            Store.InTransaction(() =>
            {
                Store.SetState(MountId, nodeId, NodeState.Placeholder);
                Store.ReplaceChunks(MountId, nodeId, []);
                Store.DeleteTransfers(MountId, nodeId, TransferKind.Download);
            });
            return true;
        }, ct, invalidatesRetention: pass is null).ConfigureAwait(false);

        if (done && !IsReader)
        {
            await StepAsync("evict:released-tree", ct).ConfigureAwait(false);
            try
            {
                // Only the lease that was held when the copy went. A pull or a queued download of the same file since
                // the eviction began has been granted it again, and the server cannot tell the two apart. Every lease
                // request goes through the write gate and notes its grant there, so the look and the release, made
                // inside the gate too, cannot fall either side of one.
                await MountWriteAsync(
                    async () =>
                    {
                        if (Store.GetNode(MountId, nodeId) is { State: NodeState.Placeholder }
                            && Store.GetLeaseGeneration(MountId, nodeId) == evictedGeneration
                            && _grants.GetValueOrDefault(nodeId) == grantsBefore)
                        {
                            await Api.ReleaseLeaseAsync(nodeId, ct).ConfigureAwait(false);
                        }

                        return 0;
                    },
                    0,
                    ct).ConfigureAwait(false);
            }
            catch (DriveApiException ex)
            {
                _log.LogWarning(ex, "Could not release the lease on {Node} after evicting it; it will expire.", nodeId);
            }
            catch (HttpRequestException ex)
            {
                _log.LogWarning(ex, "Could not release the lease on {Node} after evicting it; it will expire.", nodeId);
            }
        }

        return done;
    }

    private async Task MaintenanceLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(_ctx.Options.ColdSweepInterval, _ctx.Options.TimeProvider, ct).ConfigureAwait(false);
                await ColdSweepAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "The cold-file pass failed; it will run again at the next interval.");
            }
        }
    }

    // ---- status ----

    public MountStatus GetStatus()
    {
        var counts = Store.FileTotals(MountId);
        long? local = 0;
        long? cloud = 0;
        foreach (var (fileState, totals) in counts)
        {
            // A download only becomes local once the complete file has been installed.
            if (fileState == NodeState.Conflict)
            {
                // During a conflict the same bytes may already be registered under the new name.
                local = null;
            }
            else if (fileState is NodeState.Placeholder or NodeState.Hydrating or NodeState.Collided)
            {
                cloud += totals.Bytes;
            }
            else
            {
                local += totals.Bytes;
            }
        }

        var states = Enum.GetValues<NodeState>()
            .ToDictionary(s => s.ToString().ToLowerInvariant(), s => counts.GetValueOrDefault(s).Count);
        var failed = Store.ListTransfers(MountId, TransferState.Failed, 100)
            .Select(t => new FailedItem(
                Store.GetPath(MountId, t.NodeId) ?? $"(node {t.NodeId})", t.Kind.ToString().ToLowerInvariant(), t.Error ?? "unknown", t.Attempts))
            .ToList();

        // Nodes not shown because their name is a sibling's on this file system are listed with the failures: the
        // user has to rename one of them, on another device or here, before both can be seen.
        failed.AddRange(Store.ListByState(MountId, NodeState.Collided)
            .Where(r => r.ParentId is { } parent && Store.GetNode(MountId, parent)?.State != NodeState.Collided)
            .Take(100)
            .Select(r => new FailedItem(
                Store.GetPath(MountId, r.NodeId) ?? $"(node {r.NodeId})",
                "show",
                "Not shown: another item in the same folder has a name this file system treats as the same. Rename one of them.",
                0)));
        var depth = Store.CountTransfers(MountId, TransferState.Queued) + Store.CountTransfers(MountId, TransferState.Running);
        var cursor = Store.GetAttachment(MountId)?.Cursor ?? 0;
        var state = _state;
        var error = _error;
        if (state is not ("error" or "stopping") && HasDiskPressure())
        {
            if (state == "paused")
            {
                error = $"The local disk is full. Free disk space. Deletions still require confirmation. {error}";
            }
            else
            {
                state = "disk-full";
                error = error is null ? DiskFullMessage : $"{DiskFullMessage} {error}";
            }
        }

        return new MountStatus(MountId, MountName, LocalPath, state, error, cursor, depth, states, failed)
        {
            StartupScan = _startupScan?.Progress,
            LocalBytes = local,
            CloudOnlyBytes = cloud,
        };
    }

    public PathStatus GetPathStatus(string path)
    {
        var node = FindByPath(path) ?? throw new SyncRequestException(ControlErrors.PathNotFound, $"'{path}' is not in this mount.");
        var transfers = Store.ListTransfersForNode(MountId, node.NodeId);
        var failure = transfers.FirstOrDefault(t => t.State == TransferState.Failed)?.Error;
        return new PathStatus(
            MountName, path, node.Kind.ToString().ToLowerInvariant(), node.State.ToString().ToLowerInvariant(),
            node.VersionNumber, node.Size, transfers.Count(t => t.State != TransferState.Failed), failure);
    }

    public int RetryFailed()
    {
        var count = Store.RequeueFailed(MountId, _ctx.NowMs);
        _workSignal.Set();
        return count;
    }
}
