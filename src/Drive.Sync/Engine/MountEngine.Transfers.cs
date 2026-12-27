using System.Collections.Concurrent;
using Drive.Contracts;
using Drive.Contracts.Errors;
using Drive.Contracts.Nodes;
using Drive.Contracts.Sync;
using Drive.Sync.Chunking;
using Drive.Sync.Platform;
using Drive.Sync.State;
using Microsoft.Extensions.Logging;
using System.Text.Json;

namespace Drive.Sync.Engine;

internal sealed partial class MountEngine
{
    private static readonly TimeSpan LeaseSafetyMargin = TimeSpan.FromSeconds(30);

    /// <param name="Lease">The lease the batch request granted, if it did.</param>
    /// <param name="ErrorCode">Why the batch request refused this file, if it did.</param>
    /// <param name="Grant">The grant's count from <see cref="NoteGranted"/>; 0 when nothing was granted.</param>
    private sealed record PrefetchedLease(LeaseInfo? Lease, string? ErrorCode, long Grant);

    /// <summary>The work is not due yet (the file is still being written); try again at <see cref="NotBeforeMs"/>.</summary>
    private sealed class RescheduleException(long notBeforeMs) : Exception("Not due yet.")
    {
        public long NotBeforeMs { get; } = notBeforeMs;
    }

    // ---- dispatcher ----

    private async Task DispatchLoopAsync(CancellationToken ct)
    {
        var running = new ConcurrentDictionary<Task, byte>();
        try
        {
            while (!ct.IsCancellationRequested)
            {
                if (_signedOut)
                {
                    await WaitForSignInAsync(ct).ConfigureAwait(false);
                    continue;
                }

                if (running.Count >= _ctx.Options.TransferConcurrency * 2)
                {
                    await _doneSignal.WaitAsync(TimeSpan.FromSeconds(1), ct).ConfigureAwait(false);
                    continue;
                }

                IReadOnlyList<TransferRow> claimed;
                try
                {
                    await StepAsync("transfers:claim", ct).ConfigureAwait(false);
                    lock (_busyLock)
                    {
                        claimed = Store.Claim(MountId, _ctx.NowMs, Math.Max(_ctx.Options.LeaseBatchSize, DriveLimits.BatchNodesMax), _busy);
                        foreach (var transfer in claimed)
                        {
                            _busy.Add(transfer.NodeId);
                        }
                    }
                    ClearDiskPressure("claim");
                }
                catch (Exception ex) when (DiskPressure.IsFull(ex))
                {
                    await WaitForDiskAsync("claim", ex, ct).ConfigureAwait(false);
                    continue;
                }

                if (claimed.Count == 0)
                {
                    var next = Store.NextDue(MountId);
                    var wait = next is { } due
                        ? TimeSpan.FromMilliseconds(Math.Clamp(due - _ctx.NowMs, 1, 1000))
                        : TimeSpan.FromSeconds(1);
                    await _workSignal.WaitAsync(wait, ct).ConfigureAwait(false);
                    continue;
                }

                // Uploads and folder creations that are ready together travel as one batch. A lone edited file is a
                // batch of one, so it still goes as soon as its quiet period is over.
                var uploads = claimed.Where(t => t.Kind is TransferKind.Upload or TransferKind.CreateFolder).ToList();
                if (uploads.Count > 0)
                {
                    var batchTask = RunUploadBatchAsync(uploads, ct);
                    running[batchTask] = 0;
                    _ = batchTask.ContinueWith(t => running.TryRemove(t, out _), TaskScheduler.Default);
                }

                // Deletes and renames change what names exist, so they run one after another in the order they were
                // queued; run side by side, a create could reach the server before the delete that frees its name.
                var treeOps = claimed.Where(t => t.Kind is TransferKind.Delete or TransferKind.Rename)
                    .OrderByDescending(t => t.Priority).ThenBy(t => t.Id).ToList();
                foreach (var transfer in treeOps)
                {
                    Task chained;
                    lock (_busyLock)
                    {
                        chained = _treeChain = ChainTreeOpAsync(_treeChain, transfer, ct);
                    }

                    running[chained] = 0;
                    _ = chained.ContinueWith(t => running.TryRemove(t, out _), TaskScheduler.Default);
                }

                var singles = claimed.Where(t => t.Kind is not (TransferKind.Upload or TransferKind.CreateFolder
                    or TransferKind.Delete or TransferKind.Rename)).ToList();
                IReadOnlyDictionary<NodeId, PrefetchedLease> leases;
                try
                {
                    await StepAsync("transfers:claimed", ct).ConfigureAwait(false);
                    leases = await PrefetchLeasesAsync(singles, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    try
                    {
                        await Task.WhenAll(singles.Select(t => RecoverTransferAsync(t, ex, DiskPressure.IsFull(ex), ct))).ConfigureAwait(false);
                    }
                    finally
                    {
                        lock (_busyLock)
                        {
                            foreach (var transfer in singles)
                            {
                                _busy.Remove(transfer.NodeId);
                            }
                        }
                    }
                    continue;
                }
                foreach (var transfer in singles)
                {
                    var task = RunTransferAsync(transfer, leases, ct);
                    running[task] = 0;
                    _ = task.ContinueWith(t => running.TryRemove(t, out _), TaskScheduler.Default);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Stopping; the finally block waits for what is in flight.
        }
        finally
        {
            await Task.WhenAll(running.Keys).ConfigureAwait(false);
        }
    }

    private async Task ChainTreeOpAsync(Task previous, TransferRow transfer, CancellationToken ct)
    {
        // RunTransferAsync settles its own failures, so the chain never carries an exception forward.
        await previous.ConfigureAwait(false);
        await RunTransferAsync(transfer, new Dictionary<NodeId, PrefetchedLease>(), ct).ConfigureAwait(false);
    }

    /// <summary>The queue is paused while the session is signed out; it resumes as soon as the API accepts the session again.</summary>
    private async Task WaitForSignInAsync(CancellationToken ct)
    {
        var attempt = 0;
        while (_signedOut && !ct.IsCancellationRequested)
        {
            await Task.Delay(Backoff.Delay(attempt++, _ctx.Options.BackoffInitial, _ctx.Options.BackoffCap), _ctx.Options.TimeProvider, ct)
                .ConfigureAwait(false);
            try
            {
                await Api.WhoAmIAsync(ct).ConfigureAwait(false);
                _signedOut = false;
                _log.LogInformation("The session is signed in again; the queue resumes.");
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                // Whatever the probe fails with (still signed out, offline, throttled, a server error), the queue stays
                // paused and the probe is tried again later; a throttled answer's wait is kept.
                _log.LogInformation(ex, "Still not signed in.");
                if (Failure.RetryAfter(ex) is { } asked)
                {
                    await Task.Delay(asked, _ctx.Options.TimeProvider, ct).ConfigureAwait(false);
                }
            }
        }
    }

    /// <summary>Whether another delete or rename is still queued or running, so a name that looks taken may be about to be free.</summary>
    /// <summary>
    /// Whether a delete or rename still queued or running is about to free the name <paramref name="row"/> wants. Only
    /// an operation that frees that very name counts: waiting on any pending one would let two blocked renames hold
    /// each other up for good.
    /// </summary>
    private bool TreeOpsPending(NodeRow row, long exceptTransferId) =>
        Store.CountPendingTreeOpsFreeing(MountId, FreedKey(row.ParentId, row.Name), exceptTransferId) > 0;

    /// <summary>Names a delete or rename frees, as stored with it: the folder and the name as the server compares names.</summary>
    private string FreedKey(NodeId? parentId, string name) => $"{parentId}|{_adapter.NameKey(name)}";

    /// <summary>
    /// Asks for the leases of a whole claimed batch in as few calls as the limit allows. A node the call refuses is
    /// recorded with its error so its transfer fails the way a single request would; a failed call only means the
    /// transfers ask one by one.
    /// </summary>
    private async Task<IReadOnlyDictionary<NodeId, PrefetchedLease>> PrefetchLeasesAsync(
        IReadOnlyList<TransferRow> claimed, CancellationToken ct)
    {
        var wanted = new List<NodeId>();
        if (IsReader)
        {
            return new Dictionary<NodeId, PrefetchedLease>();
        }

        foreach (var transfer in claimed.Where(t => t.Kind == TransferKind.Download))
        {
            var node = Store.GetNode(MountId, transfer.NodeId);
            if (node is { Kind: NodeKind.File, RemoteCreated: true }
                && node.State == NodeState.Placeholder)
            {
                wanted.Add(node.NodeId);
            }
        }

        var result = new Dictionary<NodeId, PrefetchedLease>();
        foreach (var slice in wanted.Distinct().Chunk(_ctx.Options.LeaseBatchSize))
        {
            try
            {
                var grants = new Dictionary<NodeId, long>();
                var response = await MountWriteAsync(
                    async () =>
                    {
                        var granted = await Api.RequestLeasesAsync(MountId, new BatchLeaseRequest(slice), ct).ConfigureAwait(false);
                        foreach (var item in granted.Items)
                        {
                            grants[item.NodeId] = NoteGranted(item.NodeId, item.Lease);
                        }

                        return granted;
                    },
                    0,
                    ct).ConfigureAwait(false);
                foreach (var item in response.Items)
                {
                    result[item.NodeId] = new PrefetchedLease(item.Lease, item.ErrorCode, grants.GetValueOrDefault(item.NodeId));
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && !DiskPressure.IsFull(ex))
            {
                _log.LogWarning(ex, "Batch lease request for {Count} files failed; they will ask one at a time.", slice.Length);
            }
        }

        return result;
    }

    /// <returns>The lease, and the grant's count from <see cref="NoteGranted"/> (0 for a reader, which takes no lease).</returns>
    private async Task<(LeaseInfo Lease, long Grant)> AcquireLeaseAsync(NodeId nodeId, string path, PrefetchedLease? prefetched, CancellationToken ct)
    {
        if (IsReader)
        {
            // A reader may download but never write, so it takes no lease (the API refuses it one). What the lease
            // would have said, the file's current version, is read from the node instead.
            var node = await Api.GetNodeAsync(nodeId, ct).ConfigureAwait(false);
            if (node.Kind == NodeKind.File && node.Version is null)
            {
                // No content has been committed yet; a writer would be told the same by the lease it asked for. An empty
                // file in its place would read as the content.
                throw new PendingUploadException(path);
            }

            return (new LeaseInfo(nodeId, _ctx.DeviceId, LeaseState.Held, _ctx.Now.AddHours(1), node.Version, null), 0);
        }

        if (prefetched is not null)
        {
            if (prefetched.Lease is { } lease && lease.ExpiresAt > _ctx.Now + LeaseSafetyMargin)
            {
                return (lease, prefetched.Grant);
            }

            if (prefetched.ErrorCode == ErrorCodes.PendingUpload)
            {
                throw new PendingUploadException(path);
            }

            if (prefetched.ErrorCode is { } code && ErrorCatalog.TryGet(code, out _, out _))
            {
                throw ApiError(code);
            }
        }

        var requested = await RequestLeaseInGateAsync(nodeId, path, ct).ConfigureAwait(false);
        return (requested.Lease, requested.Grant);
    }

    /// <summary>
    /// Asks for the lease ahead of queued batches and notes the grant inside the write gate. Also says whether the grant
    /// took the lease back from another device since this device's last grant, judged before the new grant is noted.
    /// </summary>
    private async Task<(LeaseInfo Lease, bool TakenMeanwhile, long Grant)> RequestLeaseInGateAsync(NodeId nodeId, string path, CancellationToken ct)
    {
        try
        {
            return await MountWriteAsync(
                async () =>
                {
                    var granted = await Api.RequestLeaseAsync(nodeId, ct).ConfigureAwait(false);
                    var taken = LeaseTakenMeanwhile(nodeId, granted);
                    var grant = NoteGranted(nodeId, granted);
                    return (granted, taken, grant);
                },
                0,
                ct,
                urgent: true).ConfigureAwait(false);
        }
        catch (DriveApiException ex) when (ex.Code == ErrorCodes.PendingUpload)
        {
            throw new PendingUploadException(path);
        }
    }

    private async Task RunTransferAsync(
        TransferRow transfer, IReadOnlyDictionary<NodeId, PrefetchedLease> leases, CancellationToken ct)
    {
        try
        {
            await _slots.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                leases.TryGetValue(transfer.NodeId, out var prefetched);
                if (IsReader && transfer.Kind != TransferKind.Download)
                {
                    // Refused here, without asking, so the failed list says why and nothing reaches the server.
                    throw ApiError(ErrorCodes.InsufficientRole);
                }

                switch (transfer.Kind)
                {
                    case TransferKind.Download:
                        await DownloadAsync(prefetched, transfer, ct).ConfigureAwait(false);
                        break;
                    case TransferKind.Delete:
                        await MountWriteAsync(async () =>
                        {
                            // Checked once the write gate is held, not before waiting for it: the wait can be long and
                            // the root can go away meanwhile.
                            if (!await RootVouchesForDeletesAsync(ct).ConfigureAwait(false))
                            {
                                throw new RescheduleException(_ctx.NowMs + (long)_ctx.Options.RootRecheckInterval.TotalMilliseconds);
                            }

                            if (transfer.Evidence is { } evidence
                                && JsonSerializer.Deserialize(evidence, DriveJsonContext.Default.DeleteNodeRequest) is { } seen)
                            {
                                try
                                {
                                    await Api.DeleteNodeAsync(transfer.NodeId, seen, ct).ConfigureAwait(false);
                                }
                                catch (DriveApiException ex) when (ex.Code is ErrorCodes.VersionConflict or ErrorCodes.NotEmpty
                                    or ErrorCodes.SubtreeChanged or ErrorCodes.InvalidRequest)
                                {
                                    // The server has something this device never saw (a newer version, a file added
                                    // beneath the folder): nothing was deleted. The tree is listed again, which shows
                                    // what is there now, and the user decides again.
                                    _log.LogWarning(ex, "The server refused to delete node {Node}: it changed since this device looked. Listing the tree again.", transfer.NodeId);
                                    Interlocked.Exchange(ref _relistWanted, 1);
                                }
                            }
                            else
                            {
                                // Queued by a build that kept no record of what it saw: there is nothing to tell the
                                // server, so nothing is deleted. The tree is listed again and the user sees the node
                                // and can delete it once more.
                                _log.LogWarning("A delete of node {Node} was queued without a record of what was seen; not sending it.", transfer.NodeId);
                                Interlocked.Exchange(ref _relistWanted, 1);
                            }

                            return 0;
                        }, 0, ct).ConfigureAwait(false);
                        break;
                    case TransferKind.Rename:
                        await RenameRemoteAsync(transfer, ct).ConfigureAwait(false);
                        break;
                    default:
                        throw new InvalidOperationException($"Unknown transfer kind {transfer.Kind}.");
                }

                CompleteTransfer(transfer);
                _renameWaits.TryRemove(transfer.Id, out _);
                if (transfer.Kind == TransferKind.Rename && !LocalRenamePending(transfer.NodeId))
                {
                    // The user's move has reached the server: where the server has the node is where its row is.
                    _serverHasElsewhere.TryRemove(transfer.NodeId, out _);
                }
            }
            finally
            {
                _slots.Release();
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Stopping: the row stays running in the store and is queued again at the next start.
        }
        catch (RescheduleException reschedule)
        {
            await SettleTransferAsync(transfer, () =>
            {
                RetryTransfer(transfer, reschedule.NotBeforeMs, countAttempt: false, error: null);
                return Task.CompletedTask;
            }, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await HandleTransferFailureAsync(transfer, ex, ct).ConfigureAwait(false);
        }
        finally
        {
            lock (_busyLock)
            {
                _busy.Remove(transfer.NodeId);
            }

            _doneSignal.Set();
            _workSignal.Set();
        }
    }

    /// <summary>
    /// The content a transfer failed with, as the adapter names it, so a later look at the file can tell the same
    /// content (which would only fail again) from a change. Null when there is nothing to name.
    /// </summary>
    private async Task<string?> FailedContentAsync(TransferRow transfer)
    {
        if (transfer.Kind != TransferKind.Upload || Store.GetPath(MountId, transfer.NodeId) is not { } path)
        {
            return null;
        }

        try
        {
            return (await _adapter.GetStateAsync(path, CancellationToken.None).ConfigureAwait(false)).Generation;
        }
        catch (IOException ex) when (!DiskPressure.IsFull(ex))
        {
            _log.LogInformation(ex, "Could not read {Path} while recording its failed upload.", path);
            return null;
        }
    }

    private Task HandleTransferFailureAsync(TransferRow transfer, Exception ex, CancellationToken ct) =>
        DiskPressure.IsFull(ex)
            ? RecoverTransferAsync(transfer, ex, replay: true, ct)
            : SettleTransferAsync(transfer, () => RecordTransferFailureAsync(transfer, ex), ct);

    private async Task RecordTransferFailureAsync(TransferRow transfer, Exception ex)
    {
        var reason = Failure.Describe(ex);
        var unauthorized = Failure.IsUnauthorized(ex);
        if (unauthorized)
        {
            _signedOut = true;
        }

        // Waiting is not failing: being offline, being throttled, being signed out and a file another device is
        // uploading all end by themselves, so none of them uses up an attempt. Nor does a file the platform will not let
        // be read yet: nothing is known about it, so the upload has not failed.
        var retryable = Failure.IsOffline(ex) || ex is PendingUploadException || unauthorized || Failure.IsRateLimited(ex)
            || ex is DriveApiException { Code: ErrorCodes.PendingUpload } || ex is LocalContentUnreadableException;
        var giveUp = Failure.IsPermanent(ex) || (!retryable && transfer.Attempts + 1 >= _ctx.Options.MaxAttempts);

        if (giveUp)
        {
            _log.LogError(ex, "Transfer {Kind} for node {Node} failed for good.", transfer.Kind, transfer.NodeId);
            FailTransfer(transfer, reason, await FailedContentAsync(transfer).ConfigureAwait(false));
        }
        else
        {
            var delay = Backoff.Delay(transfer.Attempts, _ctx.Options.BackoffInitial, _ctx.Options.BackoffCap);
            if (Failure.RetryAfter(ex) is { } asked && asked > delay)
            {
                delay = asked;
            }

            if (ex is LocalContentUnreadableException unreadable)
            {
                // Warned about once per path, and waits longer the longer the refusal lasts.
                delay = DeferUnreadable(Store.GetPath(MountId, transfer.NodeId) ?? unreadable.Path, unreadable);
            }
            else
            {
                _log.LogWarning(ex, "Transfer {Kind} for node {Node} failed; retrying in {Delay}.", transfer.Kind, transfer.NodeId, delay);
            }

            RetryTransfer(transfer, _ctx.NowMs + (long)delay.TotalMilliseconds, countAttempt: !retryable, reason);
        }
    }

    private void CompleteTransfer(TransferRow transfer)
    {
        Store.Complete(transfer);
        ClearTransferPressure(transfer.Id);
    }

    private void RetryTransfer(TransferRow transfer, long notBeforeMs, bool countAttempt, string? error)
    {
        SettleWithIdleReset(transfer, () => Store.Retry(transfer, notBeforeMs, countAttempt, error));
        ClearDiskPressure(new BlockedTransfer(transfer.Id, Replay: false));
    }

    private void FailTransfer(TransferRow transfer, string error, string? contentGeneration)
    {
        SettleWithIdleReset(transfer, () => Store.Fail(transfer, error, _ctx.NowMs, contentGeneration));
        ClearTransferPressure(transfer.Id);
    }

    private void SettleWithIdleReset(TransferRow transfer, Action settle)
    {
        if (transfer.Kind == TransferKind.Upload)
        {
            BeforeIdleReset?.Invoke(transfer.NodeId);
        }

        Store.InTransaction(() =>
        {
            settle();
            RestoreIdleState(transfer);
        });
    }

    /// <summary>A transfer that stopped without finishing leaves its file in a state the next run can pick up from.</summary>
    private void RestoreIdleState(TransferRow transfer)
    {
        if (transfer.Kind != TransferKind.Upload)
        {
            return;
        }

        // The feed marks the lease as taken while an upload is being sent. That stays written on the row until the
        // upload's next turn, which gives the edit up as a conflict copy; turning the row back to dirty would forget it,
        // and the edit would then be declared again for ever against a lease another device holds. The look and the
        // change are one statement, so a mark written at any moment is either seen or written after.
        Store.ResetUploadingToDirtyUnless(MountId, transfer.NodeId, LeaseLostMarker);
    }

    /// <summary>Test seam: runs just before an upload that stopped puts its file back to dirty.</summary>
    internal Action<NodeId>? BeforeIdleReset { get; set; }

    // ---- creating, renaming ----

    /// <summary>Creates the node on the server, ancestors first. Creation is idempotent, so a crash and a repeat are safe.</summary>
    private async Task<NodeRow?> EnsureRemoteCreatedAsync(NodeRow node, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var current = Store.GetNode(MountId, node.NodeId);
            if (current is null || current.RemoteCreated)
            {
                return current;
            }

            if (current.ParentId is { } parentId && Store.GetNode(MountId, parentId) is { RemoteCreated: false } parent)
            {
                await EnsureRemoteCreatedAsync(parent, ct).ConfigureAwait(false);
                continue;
            }

            try
            {
                await MountWriteAsync(
                    async () => await Api.CreateNodeAsync(
                        MountId,
                        new CreateNodeRequest(current.NodeId, current.ParentId ?? RootId, current.Name, current.Kind),
                        ct).ConfigureAwait(false),
                    0, ct).ConfigureAwait(false);
                Store.SetRemoteCreated(MountId, current.NodeId);
                return Store.GetNode(MountId, current.NodeId);
            }
            catch (DriveApiException ex) when (ex.Code == ErrorCodes.NameConflict)
            {
                if (TreeOpsPending(current, 0))
                {
                    // A delete or rename queued before this one may be about to free the name.
                    throw new RescheduleException(_ctx.NowMs + 200);
                }

                // Someone else made a node with this name first. Ours moves aside under a conflict name.
                await WithTreeLockAsync(() => RelocateRowAsConflictAsync(current, ct), ct).ConfigureAwait(false);
            }
        }

        throw new InvalidOperationException($"Could not create node {node.NodeId} on the server.");
    }

    private async Task RenameRemoteAsync(TransferRow transfer, CancellationToken ct)
    {
        await StepAsync("rename:start", ct).ConfigureAwait(false);
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var row = Store.GetNode(MountId, transfer.NodeId);
            if (row is null || !row.RemoteCreated || row.ParentId is not { } parentId)
            {
                return;
            }

            if (Store.GetNode(MountId, parentId) is { RemoteCreated: false } parent)
            {
                await EnsureRemoteCreatedAsync(parent, ct).ConfigureAwait(false);
            }

            try
            {
                await MountWriteAsync(() => Api.UpdateNodeAsync(row.NodeId, new UpdateNodeRequest(row.Name, parentId), ct), 0, ct).ConfigureAwait(false);
                return;
            }
            catch (DriveApiException ex) when (ex.Code == ErrorCodes.NotFound)
            {
                return;
            }
            catch (DriveApiException ex) when (ex.Code == ErrorCodes.NameConflict)
            {
                if (TreeOpsPending(row, transfer.Id))
                {
                    // A delete or rename queued may be about to free the name. If this one waited before and still
                    // finds it taken, the two may be waiting on each other (a swap of two names): this node steps to a
                    // stand-in name on the server first, which frees its old name for the other, and then tries again.
                    if (_renameWaits.AddOrUpdate(transfer.Id, 1, (_, waits) => waits + 1) > 1)
                    {
                        await StepAsideOnServerAsync(row, ct).ConfigureAwait(false);
                        _renameWaits.TryRemove(transfer.Id, out _);
                if (transfer.Kind == TransferKind.Rename && !LocalRenamePending(transfer.NodeId))
                {
                    // The user's move has reached the server: where the server has the node is where its row is.
                    _serverHasElsewhere.TryRemove(transfer.NodeId, out _);
                }
                    }

                    throw new RescheduleException(_ctx.NowMs + 200);
                }

                await WithTreeLockAsync(
                    async () =>
                    {
                        // The feed may already have moved the row aside while this request was in flight (the server
                        // gave its name to another node); then the next attempt carries that name, and nothing moves twice.
                        if (Store.GetNode(MountId, row.NodeId) is { } current && current.Name == row.Name && current.ParentId == row.ParentId)
                        {
                            await RelocateRowAsConflictAsync(current, ct).ConfigureAwait(false);
                        }
                    },
                    ct).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Renames a node on the server to a name nothing else uses, keeping the row's own (desired) name.</summary>
    private async Task StepAsideOnServerAsync(NodeRow row, CancellationToken ct)
    {
        if (row.ParentId is not { } parentId)
        {
            return;
        }

        var standIn = ConflictName(row.Name, "moving " + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            await MountWriteAsync(() => Api.UpdateNodeAsync(row.NodeId, new UpdateNodeRequest(standIn, parentId), ct), 0, ct).ConfigureAwait(false);
        }
        catch (DriveApiException ex) when (ex.Code is ErrorCodes.NameConflict or ErrorCodes.NotFound)
        {
            // Taken by chance, or the node is gone: the next attempt decides again.
            _log.LogInformation(ex, "Could not move {Name} to a stand-in name.", row.Name);
        }
    }

    // ---- upload plans ----

    private UploadPlan? LoadPlan(long transferId) =>
        Store.GetPayload(transferId) is { } json ? JsonSerializer.Deserialize(json, SyncJsonContext.Default.UploadPlan) : null;

    private void SavePlan(long transferId, UploadPlan plan) =>
        Store.SetPayload(transferId, JsonSerializer.Serialize(plan, SyncJsonContext.Default.UploadPlan));

    private async Task ResolveUploadConflictAsync(NodeId nodeId, CancellationToken ct)
    {
        await WithTreeLockAsync(async () =>
        {
            if (Store.GetNode(MountId, nodeId) is { } row)
            {
                await ConflictCopyAsync(row, null, ct).ConfigureAwait(false);
            }
        }, ct).ConfigureAwait(false);
    }

    private static async Task SkipAsync(Stream stream, long count, CancellationToken ct)
    {
        var scratch = new byte[81920];
        while (count > 0)
        {
            var read = await stream.ReadAsync(scratch.AsMemory(0, (int)Math.Min(scratch.Length, count)), ct).ConfigureAwait(false);
            if (read == 0)
            {
                throw new EndOfStreamException("The file is shorter than it was when chunked.");
            }

            count -= read;
        }
    }

    private Task<bool> ReplayPendingLeaseLossAsync(TransferRow transfer, CancellationToken ct) =>
        WithTreeLockAsync(async () =>
        {
            if (Store.GetNode(MountId, transfer.NodeId) is not { } row)
            {
                return false;
            }

            if (row.State == NodeState.Conflict)
            {
                await ResumeConflictAsync(row, ct).ConfigureAwait(false);
                return true;
            }

            var pending = Store.GetRemoteNewer(MountId, row.NodeId);
            if (!HasPendingLeaseLoss(row, pending))
            {
                ClearStaleRemoteNewer(row, pending);
                return false;
            }

            if (row.State == NodeState.Uploading)
            {
                // The commit might have reached the server before the store failed. Establish its version as the
                // base before deciding whether the local copy has edits the server never saw.
                if (LoadPlan(transfer.Id) is { Declared: true } plan)
                {
                    row = await SettlePriorSessionAsync(row, plan, ct).ConfigureAwait(false);
                    if (!HasPendingLeaseLoss(row, pending))
                    {
                        ClearStaleRemoteNewer(row, pending);
                        return false;
                    }
                }

                Store.SetState(MountId, row.NodeId, NodeState.Dirty, LeaseLostMarker);
                row = row with { State = NodeState.Dirty, Aux = LeaseLostMarker };
            }

            await ApplyPendingLeaseLossAsync(row, pending, ct).ConfigureAwait(false);
            return true;
        }, ct);

    private static bool HasPendingLeaseLoss(NodeRow row, VersionInfo? pending) =>
        row.Aux == LeaseLostMarker || pending is { } version && version.Number > row.VersionNumber;

    // Older clients could leave remote_newer behind after the version had already been recorded.
    private void ClearStaleRemoteNewer(NodeRow row, VersionInfo? pending)
    {
        if (pending is not null)
        {
            Store.SetRemoteNewer(MountId, row.NodeId, null);
        }
    }

    private async Task ApplyPendingLeaseLossAsync(NodeRow row, VersionInfo? pending, CancellationToken ct)
    {
        var newer = pending is { } version && version.Number > row.VersionNumber ? version : null;
        if (row.State is NodeState.Placeholder or NodeState.Collided)
        {
            if (newer is not null)
            {
                await ApplyVersionAsync(row, newer, fromThisDevice: false, ct).ConfigureAwait(false);
            }
        }
        else
        {
            await HandleLeaseLostAsync(row, newer, ct).ConfigureAwait(false);
        }

        // On conflict the unfinished transition keeps both the destination and the pending version.
        // Remove any remaining evidence only after the platform has settled the lost lease.
        Store.InTransaction(() =>
        {
            if (Store.GetRemoteNewer(MountId, row.NodeId) is not null)
            {
                Store.SetRemoteNewer(MountId, row.NodeId, null);
            }

            if (Store.GetNode(MountId, row.NodeId) is { Aux: LeaseLostMarker } current)
            {
                Store.SetState(MountId, row.NodeId, current.State);
            }
        });
    }

    /// <summary>
    /// Records a committed upload. The feed may have said, while the commit's answer was on its way, that another device
    /// has since taken the lease (at the generation the upload ran under) or committed a newer version; that was kept
    /// apart from the row, and is applied now, after the commit is recorded: the copy is then the file's old content
    /// held without the lease, and goes back to a placeholder (or, edited meanwhile, to a conflict copy). Returns whether
    /// this device still holds the lease the upload ran under.
    /// </summary>
    private async Task<bool> FinishUploadAsync(
        NodeId nodeId, VersionInfo version, FileChunks chunks, LocalState snapshot, long leaseGeneration, CancellationToken ct)
    {
        return await WithTreeLockAsync(async () =>
        {
            var row = Store.GetNode(MountId, nodeId);
            if (row is null)
            {
                return false;
            }

            var path = PathOf(row);
            var lostMeanwhile = leaseGeneration > 0
                ? Store.GetLeaseLost(MountId, nodeId) >= leaseGeneration
                : row.Aux == LeaseLostMarker;
            var newer = Store.GetRemoteNewer(MountId, nodeId) is { } seen && seen.Number > version.Number ? seen : null;
            var needsLeaseLoss = lostMeanwhile || newer is not null;

            // Clean only if the file still is the content that was committed. The size and time catch a save that
            // landed before this look on any adapter; the adapter then checks the generation and records it in one
            // step, so one that lands after the look is not marked clean either.
            var now = await _adapter.GetStateAsync(path, ct).ConfigureAwait(false);
            var unchanged = now.Exists && now.ModifiedAt == snapshot.ModifiedAt && now.Size == snapshot.Size
                && await _adapter.MarkCleanAsync(path, chunks.Hash, snapshot.Generation, ct).ConfigureAwait(false);
            NoteRetentionChange(path);
            Store.InTransaction(() =>
            {
                Store.SetContent(
                    MountId, nodeId, unchanged ? NodeState.Hot : NodeState.Dirty,
                    version.Id, version.Number, version.Hash, version.Size, _ctx.NowMs);
                if (!unchanged && now.Exists && now.IsMaterialized)
                {
                    Store.ObserveLocalSize(MountId, nodeId, now.Size);
                }

                if (needsLeaseLoss)
                {
                    Store.SetState(MountId, nodeId, unchanged ? NodeState.Hot : NodeState.Dirty, LeaseLostMarker);
                }
                else
                {
                    Store.SetRemoteNewer(MountId, nodeId, null);
                }

                if (unchanged)
                {
                    Store.ReplaceChunks(MountId, nodeId, ToRefs(chunks));
                }
                else if (!needsLeaseLoss)
                {
                    Store.Enqueue(
                        MountId, TransferKind.Upload, nodeId, 0, _ctx.NowMs + (long)_ctx.Options.QuietPeriod.TotalMilliseconds);
                }
            });

            if (needsLeaseLoss)
            {
                _log.LogInformation("{Path} was taken by another device while its upload completed; giving up the local copy.", path);
                if (Store.GetNode(MountId, nodeId) is { } recorded)
                {
                    await ApplyPendingLeaseLossAsync(recorded, newer, ct).ConfigureAwait(false);
                }

                return false;
            }

            if (!unchanged)
            {
                _workSignal.Set();
            }

            return true;
        }, ct).ConfigureAwait(false);
    }
}
