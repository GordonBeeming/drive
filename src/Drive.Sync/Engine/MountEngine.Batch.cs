using System.Collections.Concurrent;
using Drive.Contracts;
using Drive.Contracts.Errors;
using Drive.Contracts.Nodes;
using Drive.Contracts.Sync;
using Drive.Sync.Chunking;
using Drive.Sync.Platform;
using Drive.Sync.State;
using Microsoft.Extensions.Logging;

namespace Drive.Sync.Engine;

/// <summary>
/// The upload path. Everything that is ready at once (a folder import, a clone into the folder, one edited file)
/// is handled as one batch: missing folders are created in order, the uploads are declared together (which also
/// creates new files and takes their leases), the chunks the mount lacks travel in packs that mix files, and the
/// commits go in one call. Each item is judged on its own: one that conflicts or has to wait never fails or delays
/// the others. Every step is repeatable, so a batch interrupted anywhere is declared again with the same session
/// ids and sends only what is still missing.
/// </summary>
internal sealed partial class MountEngine
{
    // A file this big goes in a batch of its own so one slow transfer does not hold a hundred small ones.
    private const long LargeFileBytes = 64L * 1024 * 1024;

    // Keeps one batch from growing without bound while its content is read and packed.
    private const long BatchContentBytes = 256L * 1024 * 1024;

    private const int ChunksMissingRounds = 2;

    // Every request body is capped at 8 MiB. Items are sized generously (JSON escaping can turn a character of a name
    // into six bytes) and a batch stops growing well short of the cap; if the server still says it is too large the
    // batch is halved.
    private const long RequestBudgetBytes = 6L * 1024 * 1024;

    private static readonly TimeSpan SlowCall = TimeSpan.FromSeconds(6);
    private static readonly TimeSpan QuickCall = TimeSpan.FromSeconds(2);

    /// <summary>Items per batch call right now: between 10 and the API's limit, adapted to how fast calls are answered.</summary>
    internal int BatchCap => Math.Clamp(Volatile.Read(ref _batchCap), BatchCapFloor, DriveLimits.BatchIntentsMax);

    /// <summary>The fewest items a batch is cut down to however slow the server answers.</summary>
    internal const int BatchCapFloor = 10;

    /// <summary>
    /// Runs one write to the mount on its own: the API serialises writes per mount, so sending another while one is in
    /// flight only makes it queue on the server. When <paramref name="items"/> is given the call's duration moves the batch size.
    /// </summary>
    private async Task<T> MountWriteAsync<T>(Func<Task<T>> call, int items, CancellationToken ct, bool urgent = false)
    {
        // A call for a handful of files, or any single write, is what a person is waiting for: it goes ahead of queued batches.
        await _mountWrites.WaitAsync(urgent || items <= 5, ct).ConfigureAwait(false);
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        var timedOut = false;
        try
        {
            return await call().ConfigureAwait(false);
        }
        catch (Exception ex) when (items > 0 && ex is IConnectionFailure { IsTimeout: true })
        {
            // No answer in time: the same batch at the same size would likely time out again, so the retry goes out at
            // half. A failure to reach the server at all says nothing about size and leaves it as it is.
            timedOut = true;
            Volatile.Write(ref _batchCap, Math.Max(10, BatchCap / 2));
            throw;
        }
        finally
        {
            var took = System.Diagnostics.Stopwatch.GetElapsedTime(started);
            if (items > 0 && !timedOut)
            {
                var cap = BatchCap;
                if (took > SlowCall)
                {
                    Volatile.Write(ref _batchCap, Math.Max(10, cap / 2));
                }
                else if (took < QuickCall && items >= cap)
                {
                    Volatile.Write(ref _batchCap, Math.Min(DriveLimits.BatchIntentsMax, cap * 2));
                }
            }

            _mountWrites.Release();
        }
    }

    private static long EstimateBytes(string name, int chunks) => 400 + (6L * name.Length) + (130L * chunks);

    private static bool IsTooLarge(DriveApiException ex) => ex.Code == ErrorCodes.LimitExceeded || ex.Status == 413;

    private sealed class UploadItem(TransferRow transfer, NodeRow node, string path, FileChunks chunks, LocalState snapshot, UploadPlan plan)
    {
        public TransferRow Transfer { get; } = transfer;

        public NodeRow Node { get; set; } = node;

        public string Path { get; } = path;

        public FileChunks Chunks { get; } = chunks;

        public LocalState Snapshot { get; } = snapshot;

        public UploadPlan Plan { get; set; } = plan;

        /// <summary>Whether this device held the file's lease: it had synced content for it before the edit.</summary>
        public bool HeldLease { get; init; }

        /// <summary>When the lease the declare took lapses.</summary>
        public DateTimeOffset? LeaseUntil { get; set; }

        public long LeaseGeneration { get; set; }

        /// <summary>The journal says this edit's lease was taken from another device, so it goes to conflict recovery.</summary>
        public bool LeaseLost => Plan.LeaseLost;
    }

    /// <summary>The transfers of one batch that have reached a final answer, so a batch-wide failure can settle the rest.</summary>
    private sealed class BatchState
    {
        private readonly HashSet<long> _finished = [];

        public void Mark(TransferRow transfer)
        {
            lock (_finished)
            {
                _finished.Add(transfer.Id);
            }
        }

        public bool IsFinished(TransferRow transfer)
        {
            lock (_finished)
            {
                return _finished.Contains(transfer.Id);
            }
        }
    }

    private async Task RunUploadBatchAsync(IReadOnlyList<TransferRow> transfers, CancellationToken ct)
    {
        var state = new BatchState();
        try
        {
            await _slots.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (IsReader)
                {
                    // Refused here, without asking, so the failed list says why and nothing reaches the server.
                    throw ApiError(ErrorCodes.InsufficientRole);
                }

                await ProcessBatchAsync(transfers, state, ct).ConfigureAwait(false);
            }
            finally
            {
                _slots.Release();
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Stopping: unfinished rows stay running in the store and are queued again at the next start.
        }
        catch (Exception ex)
        {
            var unfinished = transfers.Where(t => !state.IsFinished(t));
            if (DiskPressure.IsFull(ex))
            {
                await Task.WhenAll(unfinished.Select(t => RecoverTransferAsync(t, ex, replay: true, ct))).ConfigureAwait(false);
            }
            else
            {
                foreach (var transfer in unfinished)
                {
                    await HandleTransferFailureAsync(transfer, ex, ct).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            lock (_busyLock)
            {
                foreach (var transfer in transfers)
                {
                    _busy.Remove(transfer.NodeId);
                }
            }

            _doneSignal.Set();
            _workSignal.Set();
        }
    }

    private async Task ProcessBatchAsync(IReadOnlyList<TransferRow> transfers, BatchState state, CancellationToken ct)
    {
        var folderTransfers = transfers.Where(t => t.Kind == TransferKind.CreateFolder).ToList();
        var items = await PrepareUploadsAsync(transfers.Where(t => t.Kind == TransferKind.Upload).ToList(), state, ct).ConfigureAwait(false);

        foreach (var lost in items.Where(i => i.LeaseLost).ToList())
        {
            // A restart found the journal entry written before the conflict copy was made: finish that first.
            await GiveUpLostLeaseAsync(lost, state, ct).ConfigureAwait(false);
            items.Remove(lost);
        }

        items = await CreateFoldersAsync(folderTransfers, items, state, ct).ConfigureAwait(false);

        foreach (var group in GroupForUpload(items, BatchCap))
        {
            await UploadGroupAsync(group, state, ct).ConfigureAwait(false);
        }
    }

    // ---- outcomes ----

    private void FinishDone(BatchState state, TransferRow transfer)
    {
        CompleteTransfer(transfer);
        state.Mark(transfer);
    }

    private void FinishRetry(BatchState state, TransferRow transfer, long notBeforeMs, bool countAttempt, string? error)
    {
        RetryTransfer(transfer, notBeforeMs, countAttempt, error);
        state.Mark(transfer);
    }

    private async Task FinishFailedAsync(BatchState state, TransferRow transfer, string reason)
    {
        _log.LogError("Upload of node {Node} failed for good: {Reason}.", transfer.NodeId, reason);
        FailTransfer(transfer, reason, await FailedContentAsync(transfer).ConfigureAwait(false));
        state.Mark(transfer);
    }

    private async Task FinishExceptionAsync(BatchState state, TransferRow transfer, Exception ex, CancellationToken ct)
    {
        await HandleTransferFailureAsync(transfer, ex, ct).ConfigureAwait(false);
        state.Mark(transfer);
    }

    private long RetryAt(TransferRow transfer, bool backoff) =>
        _ctx.NowMs + (backoff ? (long)Backoff.Delay(transfer.Attempts, _ctx.Options.BackoffInitial, _ctx.Options.BackoffCap).TotalMilliseconds : 0);

    // ---- prepare ----

    private async Task<List<UploadItem>> PrepareUploadsAsync(IReadOnlyList<TransferRow> uploads, BatchState state, CancellationToken ct)
    {
        var ready = new ConcurrentBag<UploadItem>();
        await Parallel.ForEachAsync(
            uploads,
            new ParallelOptions { MaxDegreeOfParallelism = _ctx.Options.TransferConcurrency, CancellationToken = ct },
            async (transfer, token) =>
            {
                try
                {
                    if (await PrepareOneAsync(transfer, state, token).ConfigureAwait(false) is { } item)
                    {
                        ready.Add(item);
                    }
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    throw;
                }
                catch (RescheduleException reschedule)
                {
                    FinishRetry(state, transfer, reschedule.NotBeforeMs, false, null);
                }
                catch (Exception ex)
                {
                    // A sibling can cancel the parallel body while this claim still needs to be released.
                    await FinishExceptionAsync(state, transfer, ex, ct).ConfigureAwait(false);
                }
            }).ConfigureAwait(false);

        var items = ready.OrderBy(i => i.Transfer.Id).ToList();
        var dropped = new List<UploadItem>();
        Store.InTransaction(() =>
        {
            foreach (var item in items)
            {
                // Only a file that is still an edit of content this device holds goes up: the feed may have made it a
                // placeholder or a conflict while it was hashed. Its lease-lost mark, if any, is kept.
                if (Store.GetNode(MountId, item.Node.NodeId) is not { State: NodeState.Hot or NodeState.Dirty or NodeState.Uploading } current)
                {
                    dropped.Add(item);
                    continue;
                }

                // The session id is written down before the server hears of it, so a crash resumes the same session.
                SavePlan(item.Transfer.Id, item.Plan);
                // The upload snapshot may predate a newer edit observed while another file was hashing.
                Store.FillMissingLocalSize(MountId, item.Node.NodeId, item.Plan.Size);
                Store.SetState(MountId, item.Node.NodeId, NodeState.Uploading, current.Aux);
            }
        });
        foreach (var item in dropped)
        {
            FinishDone(state, item.Transfer);
            items.Remove(item);
        }

        return items;
    }

    private async Task<UploadItem?> PrepareOneAsync(TransferRow transfer, BatchState state, CancellationToken ct)
    {
        var node = Store.GetNode(MountId, transfer.NodeId);
        if (node is { Kind: NodeKind.File } && (node.Aux == LeaseLostMarker || node.State == NodeState.Conflict
            || Store.GetRemoteNewer(MountId, node.NodeId) is not null))
        {
            // A stored version may need replay or just stale metadata cleanup, decided under the tree lock.
            if (await ReplayPendingLeaseLossAsync(transfer, ct).ConfigureAwait(false))
            {
                FinishDone(state, transfer);
                return null;
            }

            node = Store.GetNode(MountId, transfer.NodeId);
        }

        // Only an edit of content this device holds is uploaded as a version: bytes found in a placeholder go through
        // the conflict path instead (SettleWrittenPlaceholderAsync), so a leftover upload for one does nothing.
        if (node is not { Kind: NodeKind.File } || node.State is NodeState.Placeholder or NodeState.Hydrating or NodeState.Conflict or NodeState.Collided
            || Store.GetPath(MountId, node.NodeId) is not { } path || _rules.IsIgnored(path))
        {
            FinishDone(state, transfer);
            return null;
        }

        var before = await _adapter.GetStateAsync(path, ct).ConfigureAwait(false);
        if (!before.Exists || !before.IsMaterialized)
        {
            if (_startupScan is { ProcessLiveEvents: true }
                || !string.Equals(path, Store.GetPath(MountId, node.NodeId), StringComparison.Ordinal))
            {
                // The startup scan can still find this node at a new path. Keep the persisted upload plan and session.
                throw new RescheduleException(_ctx.NowMs + 1000);
            }

            FinishDone(state, transfer);
            return null;
        }

        var quietUntil = before.ModifiedAt.ToUnixTimeMilliseconds() + (long)_ctx.Options.QuietPeriod.TotalMilliseconds;
        if (_ctx.NowMs < quietUntil)
        {
            throw new RescheduleException(quietUntil);
        }

        var chunks = await HashLocalAsync(path, ct).ConfigureAwait(false);
        var after = await _adapter.GetStateAsync(path, ct).ConfigureAwait(false);

        // The hash is of the content the adapter named before and after it was read only if the names agree: a save that
        // keeps the length and time (an atomic replace, a time put back) changes only the generation, and the hash of the
        // old bytes must never be recorded as the new ones' (which would mark them clean, or commit them as uploaded).
        if (after.ModifiedAt != before.ModifiedAt || after.Size != before.Size
            || !string.Equals(after.Generation, before.Generation, StringComparison.Ordinal))
        {
            throw new RescheduleException(_ctx.NowMs + (long)_ctx.Options.QuietPeriod.TotalMilliseconds);
        }

        if (node.VersionNumber > 0 && chunks.Hash == node.Hash
            && await _adapter.MarkCleanAsync(path, chunks.Hash, after.Generation, ct).ConfigureAwait(false))
        {
            // The bytes are what the server has; whatever made the file look modified changed nothing.
            Store.InTransaction(() =>
            {
                Store.SetState(MountId, node.NodeId, NodeState.Hot);
                Store.ReplaceChunks(MountId, node.NodeId, ToRefs(chunks));
            });
            FinishDone(state, transfer);
            return null;
        }

        var plan = LoadPlan(transfer.Id);
        if (plan is { Declared: true } && (plan.Hash != chunks.Hash || plan.BaseVersion != node.VersionNumber))
        {
            // A session was declared for older bytes and its outcome may never have reached us: it may have committed.
            // Find out before it is forgotten, so the new edit is based on what the server really has.
            node = await SettlePriorSessionAsync(node, plan, ct).ConfigureAwait(false);
        }

        if (plan is null || plan.Hash != chunks.Hash || plan.BaseVersion != node.VersionNumber)
        {
            plan = new UploadPlan(UploadSessionId.New(), node.VersionNumber, chunks.Hash, chunks.Size, ToRefs(chunks), false);
        }

        // Synced content (chunks) or a recorded grant: an empty file has no chunks but was held all the same.
        return new UploadItem(transfer, node, path, chunks, after, plan)
        {
            HeldLease = Store.GetChunks(MountId, node.NodeId).Count > 0 || Store.GetLeaseGeneration(MountId, node.NodeId) > 0,
        };
    }

    /// <summary>
    /// Asks the server what became of an upload session this device declared and is about to replace. A session that
    /// committed advances the file's base version here, without waiting for the feed to say so; one still open is
    /// released so it does not hold the lease.
    /// </summary>
    private async Task<NodeRow> SettlePriorSessionAsync(NodeRow node, UploadPlan plan, CancellationToken ct)
    {
        try
        {
            var status = await Api.GetUploadAsync(plan.SessionId, ct).ConfigureAwait(false);
            if (status is { State: UploadState.Committed, CommittedVersion: { } committed } && committed.Number > node.VersionNumber)
            {
                Store.SetServerVersion(MountId, node.NodeId, committed.Id, committed.Number, committed.Hash, committed.Size);
            }
            else if (status.State == UploadState.Open)
            {
                await Api.AbortUploadAsync(plan.SessionId, ct).ConfigureAwait(false);
            }
        }
        catch (DriveApiException ex) when (ex.Code is ErrorCodes.NotFound or ErrorCodes.UploadExpired)
        {
            // The server no longer has the session; there is nothing to settle.
        }

        return Store.GetNode(MountId, node.NodeId) ?? node;
    }

    // ---- folders ----

    /// <summary>
    /// Creates, in as few calls as the limit allows and parents first, every folder the batch needs that the server
    /// does not have yet: the folders asked for and the missing ancestors of the files. Returns the uploads whose
    /// folders now exist; the others wait for the next attempt.
    /// </summary>
    private async Task<List<UploadItem>> CreateFoldersAsync(
        IReadOnlyList<TransferRow> folderTransfers, List<UploadItem> items, BatchState state, CancellationToken ct)
    {
        var needed = new Dictionary<NodeId, NodeRow>();

        void AddChain(NodeRow? row)
        {
            while (row is { RemoteCreated: false } && needed.TryAdd(row.NodeId, row))
            {
                row = row.ParentId is { } parent ? Store.GetNode(MountId, parent) : null;
            }
        }

        foreach (var transfer in folderTransfers)
        {
            AddChain(Store.GetNode(MountId, transfer.NodeId));
        }

        foreach (var item in items)
        {
            AddChain(item.Node.ParentId is { } parent ? Store.GetNode(MountId, parent) : null);
        }

        var errors = new Dictionary<NodeId, string>();
        for (var round = 0; round < 3 && needed.Count > 0; round++)
        {
            var ordered = needed.Values
                .Select(r => (Row: Store.GetNode(MountId, r.NodeId), Depth: Store.GetPath(MountId, r.NodeId)?.Count(c => c == '/') ?? 0))
                .Where(x => x.Row is { RemoteCreated: false })
                .OrderBy(x => x.Depth)
                .Select(x => x.Row ?? throw new InvalidOperationException())
                .ToList();
            needed.Clear();
            foreach (var slice in SliceByBytes(ordered, BatchCap))
            {
                var results = await CreateNodesSplitAsync(slice, ct).ConfigureAwait(false);
                for (var i = 0; i < slice.Length; i++)
                {
                    var result = results[i];
                    if (result.ErrorCode is null)
                    {
                        Store.SetRemoteCreated(MountId, slice[i].NodeId);
                    }
                    else if (result.ErrorCode == ErrorCodes.NameConflict && TreeOpsPending(slice[i], 0))
                    {
                        // A delete or rename still queued may be about to free the name; try again once it has run.
                        errors[slice[i].NodeId] = ErrorCodes.NameConflict;
                    }
                    else if (result.ErrorCode == ErrorCodes.NameConflict)
                    {
                        // Someone else made a node with this name first. Ours moves aside under a conflict name.
                        var row = Store.GetNode(MountId, slice[i].NodeId);
                        if (row is not null)
                        {
                            await WithTreeLockAsync(() => RelocateRowAsConflictAsync(row, ct), ct).ConfigureAwait(false);
                            needed[row.NodeId] = row;
                        }
                    }
                    else
                    {
                        errors[slice[i].NodeId] = result.ErrorCode;
                    }
                }
            }
        }

        foreach (var transfer in folderTransfers)
        {
            var row = Store.GetNode(MountId, transfer.NodeId);
            if (row is null || row.RemoteCreated)
            {
                FinishDone(state, transfer);
            }
            else
            {
                var reason = errors.TryGetValue(row.NodeId, out var code) ? code : "the folder could not be created";
                var waiting = code is ErrorCodes.NameConflict || (code is not null && Failure.IsTransientCode(code));
                FinishRetry(state, transfer, RetryAt(transfer, true), !waiting, reason);
            }
        }

        var usable = new List<UploadItem>();
        foreach (var item in items)
        {
            var parent = item.Node.ParentId is { } p ? Store.GetNode(MountId, p) : null;
            var fresh = Store.GetNode(MountId, item.Node.NodeId);
            if (fresh is null)
            {
                FinishDone(state, item.Transfer);
            }
            else if (parent is { RemoteCreated: true } or null)
            {
                item.Node = fresh;
                usable.Add(item);
            }
            else
            {
                FinishRetry(state, item.Transfer, RetryAt(item.Transfer, true), true, "the folder it belongs in could not be created");
            }
        }

        return usable;
    }

    private static IEnumerable<NodeRow[]> SliceByBytes(IReadOnlyList<NodeRow> nodes, int cap)
    {
        var slice = new List<NodeRow>();
        var bytes = 0L;
        foreach (var node in nodes)
        {
            var size = EstimateBytes(node.Name, 0);
            if (slice.Count > 0 && (slice.Count >= Math.Min(cap, DriveLimits.BatchNodesMax) || bytes + size > RequestBudgetBytes))
            {
                yield return [.. slice];
                slice.Clear();
                bytes = 0;
            }

            slice.Add(node);
            bytes += size;
        }

        if (slice.Count > 0)
        {
            yield return [.. slice];
        }
    }

    /// <summary>Creates the nodes in one call, or in halves when the server says the request is too large.</summary>
    private async Task<List<BatchCreateNodeItem>> CreateNodesSplitAsync(NodeRow[] slice, CancellationToken ct)
    {
        try
        {
            var request = new BatchCreateNodesRequest(
                slice.Select(n => new CreateNodeRequest(n.NodeId, n.ParentId ?? RootId, n.Name, n.Kind)).ToList());
            return [.. (await MountWriteAsync(() => Api.CreateNodesAsync(MountId, request, ct), slice.Length, ct).ConfigureAwait(false)).Items];
        }
        catch (DriveApiException ex) when (IsTooLarge(ex))
        {
            if (slice.Length == 1)
            {
                return [new BatchCreateNodeItem(slice[0].NodeId, null, ErrorCodes.LimitExceeded)];
            }

            var half = slice.Length / 2;
            var left = await CreateNodesSplitAsync(slice[..half], ct).ConfigureAwait(false);
            left.AddRange(await CreateNodesSplitAsync(slice[half..], ct).ConfigureAwait(false));
            return left;
        }
    }

    // ---- declare, send, commit ----

    private static IEnumerable<List<UploadItem>> GroupForUpload(IReadOnlyList<UploadItem> items, int cap)
    {
        var group = new List<UploadItem>();
        var refs = 0;
        var bytes = 0L;
        var body = 0L;
        foreach (var item in items)
        {
            var big = item.Chunks.Size >= LargeFileBytes;
            var itemBody = EstimateBytes(item.Node.Name, item.Plan.Chunks.Count);
            var wouldOverflow = group.Count >= cap
                || refs + item.Plan.Chunks.Count > DriveLimits.BatchChunkRefsMax
                || bytes + item.Chunks.Size > BatchContentBytes
                || body + itemBody > RequestBudgetBytes;
            if (group.Count > 0 && (big || wouldOverflow))
            {
                yield return group;
                group = [];
                refs = 0;
                bytes = 0;
                body = 0;
            }

            group.Add(item);
            refs += item.Plan.Chunks.Count;
            bytes += item.Chunks.Size;
            body += itemBody;
            if (big)
            {
                yield return group;
                group = [];
                refs = 0;
                bytes = 0;
                body = 0;
            }
        }

        if (group.Count > 0)
        {
            yield return group;
        }
    }

    private async Task UploadGroupAsync(List<UploadItem> group, BatchState state, CancellationToken ct)
    {
        foreach (var lost in group.Where(i => i.HeldLease && Store.GetNode(MountId, i.Node.NodeId)?.Aux == LeaseLostMarker).ToList())
        {
            // The feed said this device's lease was taken before the edit was declared: it goes to a conflict copy.
            await GiveUpLostLeaseAsync(lost, state, ct).ConfigureAwait(false);
            group.Remove(lost);
        }

        if (group.Count == 0)
        {
            return;
        }

        var request = new BatchDeclareIntentsRequest(
            group.Select(i => new BatchIntentItem(
                i.Plan.SessionId,
                i.Node.NodeId,
                i.Node.RemoteCreated ? null : new NewFile(i.Node.ParentId ?? RootId, i.Node.Name),
                i.Plan.BaseVersion,
                i.Plan.Hash,
                i.Plan.Size,
                i.Plan.Chunks)).ToList());
        BatchDeclareIntentsResponse response;
        try
        {
            response = await MountWriteAsync(() => Api.DeclareIntentsAsync(MountId, request, ct), group.Count, ct).ConfigureAwait(false);
        }
        catch (DriveApiException ex) when (IsTooLarge(ex))
        {
            if (group.Count == 1)
            {
                await FinishFailedAsync(state, group[0].Transfer, ex.Code).ConfigureAwait(false);
                return;
            }

            // Too much for one request: the same files go in two, each judged on its own as before.
            var half = group.Count / 2;
            await UploadGroupAsync(group.GetRange(0, half), state, ct).ConfigureAwait(false);
            await UploadGroupAsync(group.GetRange(half, group.Count - half), state, ct).ConfigureAwait(false);
            return;
        }

        var accepted = new List<UploadItem>();
        for (var i = 0; i < group.Count; i++)
        {
            var item = group[i];
            var result = response.Items[i];
            if (result.ErrorCode is null)
            {
                if (item.HeldLease && LeaseTakenMeanwhile(item.Node.NodeId, result.Lease))
                {
                    // Another device held the file just before this declare took it back: ours was taken while this
                    // edit waited. It is kept as a conflict copy, as an edit made without the lease always is.
                    await GiveUpLostLeaseAsync(item, state, ct).ConfigureAwait(false);
                    continue;
                }

                item.Plan = item.Plan with { Declared = true };
                item.LeaseUntil = result.Lease?.ExpiresAt;
                item.LeaseGeneration = result.Lease?.Generation ?? 0;
                accepted.Add(item);
                continue;
            }

            await HandleDeclareErrorAsync(item, result.ErrorCode, state, ct).ConfigureAwait(false);
        }

        Store.InTransaction(() =>
        {
            foreach (var item in accepted)
            {
                SavePlan(item.Transfer.Id, item.Plan);
                if (!item.Node.RemoteCreated)
                {
                    Store.SetRemoteCreated(MountId, item.Node.NodeId);
                }
            }
        });

        var unreadable = await SendChunksAsync(accepted, new HashSet<ContentHash>(response.MissingChunks), state, ct).ConfigureAwait(false);
        await CommitAsync(accepted.Where(i => !unreadable.Contains(i)).ToList(), state, ct).ConfigureAwait(false);
    }

    private async Task GiveUpLostLeaseAsync(UploadItem item, BatchState state, CancellationToken ct)
    {
        // Written down before anything is done about it, so a restart finishes the conflict copy instead of declaring
        // again, which would no longer say the lease had been taken.
        item.Plan = item.Plan with { LeaseLost = true };
        SavePlan(item.Transfer.Id, item.Plan);
        try
        {
            await Api.AbortUploadAsync(item.Plan.SessionId, ct).ConfigureAwait(false);
        }
        catch (DriveApiException ex)
        {
            _log.LogWarning(ex, "Could not abort the upload of {Path} after losing its lease; it will expire.", item.Path);
        }

        await ResolveUploadConflictAsync(item.Node.NodeId, ct).ConfigureAwait(false);
        try
        {
            await Api.ReleaseLeaseAsync(item.Node.NodeId, ct).ConfigureAwait(false);
        }
        catch (DriveApiException ex)
        {
            _log.LogWarning(ex, "Could not release the lease on {Path}; it will expire.", item.Path);
        }

        FinishDone(state, item.Transfer);
    }

    private async Task HandleDeclareErrorAsync(UploadItem item, string code, BatchState state, CancellationToken ct)
    {
        var transfer = item.Transfer;
        switch (code)
        {
            case ErrorCodes.PendingUpload:
                // Another device is uploading this file: wait, as an open of a cold file would.
                FinishRetry(state, transfer, RetryAt(transfer, true), false, code);
                break;

            case ErrorCodes.VersionConflict:
                await ResolveUploadConflictAsync(item.Node.NodeId, ct).ConfigureAwait(false);
                FinishDone(state, transfer);
                break;

            case ErrorCodes.NotFound when !item.Node.RemoteCreated:
                FinishRetry(state, transfer, RetryAt(transfer, true), true, "the folder it belongs in is gone");
                break;

            case ErrorCodes.NotFound:
                // The server deleted the file while we edited it: what we have is all that is left of it.
                await ResolveUploadConflictAsync(item.Node.NodeId, ct).ConfigureAwait(false);
                FinishDone(state, transfer);
                break;

            case ErrorCodes.NameConflict when TreeOpsPending(item.Node, 0):
                // A delete or rename still queued may be about to free the name.
                FinishRetry(state, transfer, _ctx.NowMs + 200, false, code);
                break;

            case ErrorCodes.NameConflict:
                if (Store.GetNode(MountId, item.Node.NodeId) is { } row)
                {
                    await WithTreeLockAsync(() => RelocateRowAsConflictAsync(row, ct), ct).ConfigureAwait(false);
                }

                FinishRetry(state, transfer, _ctx.NowMs, false, code);
                break;

            case ErrorCodes.UploadExpired:
                ReplaceSession(item);
                FinishRetry(state, transfer, _ctx.NowMs, false, code);
                break;

            case ErrorCodes.LimitExceeded or ErrorCodes.InvalidRequest or ErrorCodes.InsufficientRole or ErrorCodes.Forbidden:
                // Nothing a retry changes: the request is refused for what it is, or the role no longer allows writing.
                await FinishFailedAsync(state, transfer, code).ConfigureAwait(false);
                break;

            default:
                if (code is ErrorCodes.Unauthorized)
                {
                    _signedOut = true;
                }

                FinishRetry(state, transfer, RetryAt(transfer, true), !Failure.IsTransientCode(code), code);
                break;
        }
    }

    /// <summary>Starts over with a new session for the same bytes, for when the server no longer has the old one.</summary>
    private void ReplaceSession(UploadItem item) =>
        SavePlan(item.Transfer.Id, item.Plan with { SessionId = UploadSessionId.New(), Declared = false });

    /// <summary>
    /// Sends the chunks the mount lacks, in file order, packed up to the request limit with chunks of different files
    /// side by side. A chunk several files share goes once. Each chunk is read again and hashed on the way out, so a
    /// file edited since it was chunked is caught instead of uploaded corrupt; that file is rescheduled and returned.
    /// </summary>
    private async Task<HashSet<UploadItem>> SendChunksAsync(
        IReadOnlyList<UploadItem> items, HashSet<ContentHash> needed, BatchState state, CancellationToken ct)
    {
        var unreadable = new HashSet<UploadItem>();
        if (needed.Count == 0)
        {
            return unreadable;
        }

        var writer = new ChunkPackWriter();
        var claimed = new List<(ContentHash Hash, TaskCompletionSource Done)>();
        var waits = new List<Task>();

        // A chunk another batch is already sending is not sent twice; this batch waits for that pack to finish
        // before it commits, and a pack that failed only means the commit asks for the chunk again.
        async Task FlushClaimedAsync()
        {
            try
            {
                if (writer.Count > 0)
                {
                    await FlushPackAsync(writer, ct).ConfigureAwait(false);
                }
            }
            finally
            {
                foreach (var (hash, done) in claimed)
                {
                    _sending.TryRemove(hash, out _);
                    done.TrySetResult();
                }

                claimed.Clear();
                writer = new ChunkPackWriter();
            }
        }

        try
        {
            foreach (var item in items)
            {
                if (needed.Count == 0)
                {
                    break;
                }

                var wanted = item.Chunks.Chunks.Where(c => needed.Contains(c.Hash)).ToList();
                if (wanted.Count == 0)
                {
                    continue;
                }

                try
                {
                    await using var stream = await _adapter.OpenReadAsync(item.Path, ct).ConfigureAwait(false);
                    var position = 0L;
                    foreach (var span in wanted)
                    {
                        if (!needed.Contains(span.Hash))
                        {
                            continue;
                        }

                        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                        if (!_sending.TryAdd(span.Hash, done.Task))
                        {
                            if (_sending.TryGetValue(span.Hash, out var other))
                            {
                                waits.Add(other);
                            }

                            needed.Remove(span.Hash);
                            continue;
                        }

                        var added = false;
                        try
                        {
                            var bytes = new byte[span.Length];
                            if (stream.CanSeek)
                            {
                                stream.Seek(span.Offset, SeekOrigin.Begin);
                            }
                            else
                            {
                                await SkipAsync(stream, span.Offset - position, ct).ConfigureAwait(false);
                            }

                            await stream.ReadExactlyAsync(bytes, ct).ConfigureAwait(false);
                            position = span.Offset + span.Length;
                            if (ContentHash.Compute(bytes) != span.Hash)
                            {
                                throw new RescheduleException(_ctx.NowMs + (long)_ctx.Options.QuietPeriod.TotalMilliseconds);
                            }

                            if (writer.Count > 0 && writer.EncodedLength + ChunkPack.EncodedSize(bytes.Length) > DriveLimits.RequestMaxBytes)
                            {
                                await FlushClaimedAsync().ConfigureAwait(false);
                            }

                            if (!writer.TryAdd(span.Hash, bytes))
                            {
                                throw new InvalidOperationException("A chunk does not fit an empty pack.");
                            }

                            claimed.Add((span.Hash, done));
                            added = true;
                            needed.Remove(span.Hash);
                        }
                        finally
                        {
                            if (!added)
                            {
                                _sending.TryRemove(span.Hash, out _);
                                done.TrySetResult();
                            }
                        }
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (RescheduleException reschedule)
                {
                    unreadable.Add(item);
                    FinishRetry(state, item.Transfer, reschedule.NotBeforeMs, false, null);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    unreadable.Add(item);
                    await FinishExceptionAsync(state, item.Transfer, ex, ct).ConfigureAwait(false);
                }
            }

            await FlushClaimedAsync().ConfigureAwait(false);
        }
        finally
        {
            foreach (var (hash, done) in claimed)
            {
                _sending.TryRemove(hash, out _);
                done.TrySetResult();
            }
        }

        await Task.WhenAll(waits).ConfigureAwait(false);
        return unreadable;
    }

    private async Task FlushPackAsync(ChunkPackWriter writer, CancellationToken ct)
    {
        using var body = new MemoryStream(checked((int)writer.EncodedLength));
        await writer.WriteToAsync(body, ct).ConfigureAwait(false);
        body.Position = 0;
        await Api.UploadMountChunksAsync(MountId, body, ct).ConfigureAwait(false);
    }

    private async Task CommitAsync(List<UploadItem> items, BatchState state, CancellationToken ct)
    {
        var pending = items;
        for (var round = 0; round <= ChunksMissingRounds && pending.Count > 0; round++)
        {
            var again = new List<(UploadItem Item, IReadOnlyList<ContentHash> Missing)>();
            foreach (var slice in pending.Chunk(Math.Min(BatchCap, DriveLimits.BatchCommitMax)))
            {
                var response = await MountWriteAsync(
                    () => Api.CommitUploadsAsync(MountId, new BatchCommitRequest(slice.Select(i => i.Plan.SessionId).ToList()), ct),
                    slice.Length,
                    ct).ConfigureAwait(false);
                for (var i = 0; i < slice.Length; i++)
                {
                    var item = slice[i];
                    var result = response.Items[i];
                    if (result.Result is { } commit)
                    {
                        if (await FinishUploadAsync(item.Node.NodeId, commit.Version, item.Chunks, item.Snapshot, item.LeaseGeneration, ct).ConfigureAwait(false))
                        {
                            RememberLease(item.Node.NodeId, item.LeaseUntil, item.LeaseGeneration);
                        }

                        FinishDone(state, item.Transfer);
                    }
                    else if (result.ErrorCode == ErrorCodes.ChunksMissing && result.MissingChunks is { Count: > 0 } missing && round < ChunksMissingRounds)
                    {
                        again.Add((item, missing));
                    }
                    else
                    {
                        await HandleCommitErrorAsync(item, result.ErrorCode ?? "unknown", state, ct).ConfigureAwait(false);
                    }
                }
            }

            pending = [];
            if (again.Count == 0)
            {
                continue;
            }

            var needed = new HashSet<ContentHash>(again.SelectMany(a => a.Missing));
            var unreadable = await SendChunksAsync(again.Select(a => a.Item).ToList(), needed, state, ct).ConfigureAwait(false);
            pending = again.Select(a => a.Item).Where(i => !unreadable.Contains(i)).ToList();
        }
    }

    private async Task HandleCommitErrorAsync(UploadItem item, string code, BatchState state, CancellationToken ct)
    {
        var transfer = item.Transfer;
        switch (code)
        {
            case ErrorCodes.VersionConflict:
                await ResolveUploadConflictAsync(item.Node.NodeId, ct).ConfigureAwait(false);
                FinishDone(state, transfer);
                break;

            case ErrorCodes.InsufficientRole or ErrorCodes.Forbidden:
                await FinishFailedAsync(state, transfer, code).ConfigureAwait(false);
                break;

            case ErrorCodes.LeaseNotHeld or ErrorCodes.UploadExpired or ErrorCodes.NotFound:
                // The session or the lease is gone: declare again with a new session, which also takes the lease again.
                ReplaceSession(item);
                FinishRetry(state, transfer, _ctx.NowMs, false, code);
                break;

            default:
                if (code is ErrorCodes.Unauthorized)
                {
                    _signedOut = true;
                }

                FinishRetry(state, transfer, RetryAt(transfer, true), !Failure.IsTransientCode(code), code);
                break;
        }
    }
}
