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

    private sealed record PrefetchedLease(LeaseInfo? Lease, string? ErrorCode);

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
                if (running.Count >= _ctx.Options.TransferConcurrency * 2)
                {
                    await _doneSignal.WaitAsync(TimeSpan.FromSeconds(1), ct).ConfigureAwait(false);
                    continue;
                }

                IReadOnlyList<TransferRow> claimed;
                lock (_busyLock)
                {
                    claimed = Store.Claim(MountId, _ctx.NowMs, _ctx.Options.LeaseBatchSize, _busy);
                    foreach (var transfer in claimed)
                    {
                        _busy.Add(transfer.NodeId);
                    }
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

                var leases = await PrefetchLeasesAsync(claimed, ct).ConfigureAwait(false);
                foreach (var transfer in claimed)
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

        foreach (var transfer in claimed.Where(t => t.Kind is TransferKind.Download or TransferKind.Upload))
        {
            var node = Store.GetNode(MountId, transfer.NodeId);
            if (node is { Kind: NodeKind.File, RemoteCreated: true }
                && (transfer.Kind == TransferKind.Upload || node.State == NodeState.Placeholder))
            {
                wanted.Add(node.NodeId);
            }
        }

        var result = new Dictionary<NodeId, PrefetchedLease>();
        foreach (var slice in wanted.Distinct().Chunk(_ctx.Options.LeaseBatchSize))
        {
            try
            {
                var response = await Api.RequestLeasesAsync(MountId, new BatchLeaseRequest(slice), ct).ConfigureAwait(false);
                foreach (var item in response.Items)
                {
                    result[item.NodeId] = new PrefetchedLease(item.Lease, item.ErrorCode);
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                _log.LogWarning(ex, "Batch lease request for {Count} files failed; they will ask one at a time.", slice.Length);
            }
        }

        return result;
    }

    private async Task<LeaseInfo> AcquireLeaseAsync(NodeId nodeId, string path, PrefetchedLease? prefetched, CancellationToken ct)
    {
        if (IsReader)
        {
            // A reader may download but never write, so it takes no lease (the API refuses it one). What the lease
            // would have said, the file's current version, is read from the node instead.
            var node = await Api.GetNodeAsync(nodeId, ct).ConfigureAwait(false);
            return new LeaseInfo(nodeId, _ctx.DeviceId, LeaseState.Held, _ctx.Now.AddHours(1), node.Version, null);
        }

        if (prefetched is not null)
        {
            if (prefetched.Lease is { } lease && lease.ExpiresAt > _ctx.Now + LeaseSafetyMargin)
            {
                return lease;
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

        try
        {
            return await Api.RequestLeaseAsync(nodeId, ct).ConfigureAwait(false);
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
                    case TransferKind.Upload:
                        await UploadAsync(transfer, prefetched, ct).ConfigureAwait(false);
                        break;
                    case TransferKind.Download:
                        await DownloadAsync(prefetched, transfer, ct).ConfigureAwait(false);
                        break;
                    case TransferKind.CreateFolder:
                        await CreateRemoteAsync(transfer, ct).ConfigureAwait(false);
                        break;
                    case TransferKind.Delete:
                        await Api.DeleteNodeAsync(transfer.NodeId, ct).ConfigureAwait(false);
                        break;
                    case TransferKind.Rename:
                        await RenameRemoteAsync(transfer, ct).ConfigureAwait(false);
                        break;
                    default:
                        throw new InvalidOperationException($"Unknown transfer kind {transfer.Kind}.");
                }

                Store.Complete(transfer);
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
            Store.Retry(transfer, reschedule.NotBeforeMs, countAttempt: false, error: null);
            RestoreIdleState(transfer);
        }
        catch (Exception ex)
        {
            HandleTransferFailure(transfer, ex);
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

    private void HandleTransferFailure(TransferRow transfer, Exception ex)
    {
        var reason = Failure.Describe(ex);
        var retryable = Failure.IsOffline(ex) || ex is PendingUploadException
            || ex is DriveApiException { Code: ErrorCodes.PendingUpload };
        var giveUp = Failure.IsPermanent(ex) || (!retryable && transfer.Attempts + 1 >= _ctx.Options.MaxAttempts);

        if (giveUp)
        {
            _log.LogError(ex, "Transfer {Kind} for node {Node} failed for good.", transfer.Kind, transfer.NodeId);
            Store.Fail(transfer, reason);
        }
        else
        {
            var delay = Backoff.Delay(transfer.Attempts, _ctx.Options.BackoffInitial, _ctx.Options.BackoffCap);
            _log.LogWarning(ex, "Transfer {Kind} for node {Node} failed; retrying in {Delay}.", transfer.Kind, transfer.NodeId, delay);
            Store.Retry(transfer, _ctx.NowMs + (long)delay.TotalMilliseconds, countAttempt: !retryable, reason);
        }

        RestoreIdleState(transfer);
    }

    /// <summary>A transfer that stopped without finishing leaves its file in a state the next run can pick up from.</summary>
    private void RestoreIdleState(TransferRow transfer)
    {
        var node = Store.GetNode(MountId, transfer.NodeId);
        if (node is null)
        {
            return;
        }

        if (transfer.Kind == TransferKind.Upload && node.State == NodeState.Uploading)
        {
            Store.SetState(MountId, node.NodeId, NodeState.Dirty);
        }
    }

    // ---- creating, renaming ----

    private async Task CreateRemoteAsync(TransferRow transfer, CancellationToken ct)
    {
        if (Store.GetNode(MountId, transfer.NodeId) is { } node)
        {
            await EnsureRemoteCreatedAsync(node, ct).ConfigureAwait(false);
        }
    }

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
                await Api.CreateNodeAsync(
                    MountId,
                    new CreateNodeRequest(current.NodeId, current.ParentId ?? RootId, current.Name, current.Kind),
                    ct).ConfigureAwait(false);
                Store.SetRemoteCreated(MountId, current.NodeId);
                return Store.GetNode(MountId, current.NodeId);
            }
            catch (DriveApiException ex) when (ex.Code == ErrorCodes.NameConflict)
            {
                // Someone else made a node with this name first. Ours moves aside under a conflict name.
                await WithTreeLockAsync(() => RelocateRowAsConflictAsync(current, ct), ct).ConfigureAwait(false);
            }
        }

        throw new InvalidOperationException($"Could not create node {node.NodeId} on the server.");
    }

    private async Task RenameRemoteAsync(TransferRow transfer, CancellationToken ct)
    {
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
                await Api.UpdateNodeAsync(row.NodeId, new UpdateNodeRequest(row.Name, parentId), ct).ConfigureAwait(false);
                return;
            }
            catch (DriveApiException ex) when (ex.Code == ErrorCodes.NotFound)
            {
                return;
            }
            catch (DriveApiException ex) when (ex.Code == ErrorCodes.NameConflict)
            {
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

    // ---- upload ----

    private async Task UploadAsync(TransferRow transfer, PrefetchedLease? prefetched, CancellationToken ct)
    {
        var node = Store.GetNode(MountId, transfer.NodeId);
        if (node is null)
        {
            return;
        }

        if (node.State is NodeState.Placeholder or NodeState.Hydrating or NodeState.Conflict or NodeState.Collided)
        {
            // Only an edit of content this device holds is uploaded as a version; bytes found in a placeholder go
            // through the conflict path instead (SettleWrittenPlaceholderAsync), so a leftover upload does nothing.
            return;
        }

        if (node.Kind == NodeKind.Folder)
        {
            await EnsureRemoteCreatedAsync(node, ct).ConfigureAwait(false);
            return;
        }

        var created = await EnsureRemoteCreatedAsync(node, ct).ConfigureAwait(false);
        if (created is null || Store.GetPath(MountId, created.NodeId) is not { } path || _rules.IsIgnored(path))
        {
            return;
        }

        node = created;
        var before = await _adapter.GetStateAsync(path, ct).ConfigureAwait(false);
        if (!before.Exists || !before.IsMaterialized)
        {
            return;
        }

        var quietUntil = before.ModifiedAt.ToUnixTimeMilliseconds() + (long)_ctx.Options.QuietPeriod.TotalMilliseconds;
        if (_ctx.NowMs < quietUntil)
        {
            throw new RescheduleException(quietUntil);
        }

        var chunks = await HashLocalAsync(path, ct).ConfigureAwait(false);
        var after = await _adapter.GetStateAsync(path, ct).ConfigureAwait(false);
        if (after.ModifiedAt != before.ModifiedAt || after.Size != before.Size)
        {
            throw new RescheduleException(_ctx.NowMs + (long)_ctx.Options.QuietPeriod.TotalMilliseconds);
        }

        if (node.VersionNumber > 0 && chunks.Hash == node.Hash)
        {
            // The bytes are what the server has; whatever made the file look modified changed nothing.
            await _adapter.MarkCleanAsync(path, ct).ConfigureAwait(false);
            Store.InTransaction(() =>
            {
                Store.SetState(MountId, node.NodeId, NodeState.Hot);
                Store.ReplaceChunks(MountId, node.NodeId, ToRefs(chunks));
            });
            return;
        }

        var plan = LoadPlan(transfer.Id);
        if (plan is null || plan.Hash != chunks.Hash || plan.BaseVersion != node.VersionNumber)
        {
            plan = new UploadPlan(UploadSessionId.New(), node.VersionNumber, chunks.Hash, chunks.Size, ToRefs(chunks), false);
        }

        // The session id is written down before the server hears of it, so a crash resumes the same session.
        SavePlan(transfer.Id, plan);
        Store.SetState(MountId, node.NodeId, NodeState.Uploading);
        await AcquireLeaseAsync(node.NodeId, path, prefetched, ct).ConfigureAwait(false);

        UploadStatus? status = null;
        if (plan.Declared)
        {
            try
            {
                status = await Api.GetUploadAsync(plan.SessionId, ct).ConfigureAwait(false);
            }
            catch (DriveApiException ex) when (ex.Code is ErrorCodes.NotFound or ErrorCodes.UploadExpired)
            {
                plan = plan with { SessionId = UploadSessionId.New(), Declared = false };
                SavePlan(transfer.Id, plan);
            }
        }

        if (status is { State: UploadState.Committed, CommittedVersion: { } committed })
        {
            await FinishUploadAsync(node.NodeId, committed, chunks, after, ct).ConfigureAwait(false);
            return;
        }

        IReadOnlyList<ContentHash> missing;
        if (status is { State: UploadState.Open })
        {
            missing = status.MissingChunks;
        }
        else
        {
            if (status is not null)
            {
                plan = plan with { SessionId = UploadSessionId.New(), Declared = false };
                SavePlan(transfer.Id, plan);
            }

            DeclareIntentResponse intent;
            try
            {
                intent = await Api.DeclareIntentAsync(
                    node.NodeId,
                    new DeclareIntentRequest(plan.SessionId, plan.BaseVersion, plan.Hash, plan.Size, plan.Chunks),
                    ct).ConfigureAwait(false);
            }
            catch (DriveApiException ex) when (ex.Code is ErrorCodes.VersionConflict or ErrorCodes.NotFound)
            {
                await ResolveUploadConflictAsync(node.NodeId, ct).ConfigureAwait(false);
                return;
            }

            plan = plan with { Declared = true };
            SavePlan(transfer.Id, plan);
            missing = intent.MissingChunks;
        }

        await SendChunksAsync(plan.SessionId, chunks, path, missing, ct).ConfigureAwait(false);

        CommitUploadResponse commit;
        try
        {
            commit = await Api.CommitUploadAsync(plan.SessionId, ct).ConfigureAwait(false);
        }
        catch (DriveApiException ex) when (ex.Code == ErrorCodes.VersionConflict)
        {
            await ResolveUploadConflictAsync(node.NodeId, ct).ConfigureAwait(false);
            return;
        }

        await FinishUploadAsync(node.NodeId, commit.Version, chunks, after, ct).ConfigureAwait(false);
    }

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

    /// <summary>
    /// Sends the chunks the server lacks, in file order, packed up to the request limit. Each chunk is re-read and
    /// re-hashed on the way out, so a file edited since it was chunked is caught instead of uploaded corrupt.
    /// </summary>
    private async Task SendChunksAsync(
        UploadSessionId session, FileChunks file, string path, IReadOnlyList<ContentHash> missing, CancellationToken ct)
    {
        if (missing.Count == 0)
        {
            return;
        }

        var wanted = new HashSet<ContentHash>(missing);
        var sent = new HashSet<ContentHash>();
        await using var stream = await _adapter.OpenReadAsync(path, ct).ConfigureAwait(false);
        var writer = new ChunkPackWriter();
        var position = 0L;
        ChunkUploadResponse? last = null;

        foreach (var span in file.Chunks)
        {
            if (!wanted.Contains(span.Hash) || !sent.Add(span.Hash))
            {
                continue;
            }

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

            if (!writer.TryAdd(span.Hash, bytes))
            {
                last = await FlushAsync(session, writer, ct).ConfigureAwait(false);
                writer = new ChunkPackWriter();
                if (!writer.TryAdd(span.Hash, bytes))
                {
                    throw new InvalidOperationException("A chunk does not fit an empty pack.");
                }
            }
        }

        if (writer.Count > 0)
        {
            last = await FlushAsync(session, writer, ct).ConfigureAwait(false);
        }

        if (last is { MissingChunks.Count: > 0 })
        {
            throw new InvalidOperationException("The server still lacks chunks after every one was sent.");
        }
    }

    private async Task<ChunkUploadResponse> FlushAsync(UploadSessionId session, ChunkPackWriter writer, CancellationToken ct)
    {
        using var body = new MemoryStream(checked((int)writer.EncodedLength));
        await writer.WriteToAsync(body, ct).ConfigureAwait(false);
        body.Position = 0;
        return await Api.UploadChunksAsync(session, body, ct).ConfigureAwait(false);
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

    private async Task FinishUploadAsync(NodeId nodeId, VersionInfo version, FileChunks chunks, LocalState snapshot, CancellationToken ct)
    {
        await WithTreeLockAsync(async () =>
        {
            var row = Store.GetNode(MountId, nodeId);
            if (row is null)
            {
                return;
            }

            var path = PathOf(row);
            var now = await _adapter.GetStateAsync(path, ct).ConfigureAwait(false);
            var unchanged = now.Exists && now.ModifiedAt == snapshot.ModifiedAt && now.Size == snapshot.Size;
            Store.InTransaction(() =>
            {
                Store.SetContent(
                    MountId, nodeId, unchanged ? NodeState.Hot : NodeState.Dirty,
                    version.Id, version.Number, version.Hash, version.Size, _ctx.NowMs);
                if (unchanged)
                {
                    Store.ReplaceChunks(MountId, nodeId, ToRefs(chunks));
                }
                else
                {
                    Store.Enqueue(
                        MountId, TransferKind.Upload, nodeId, 0, _ctx.NowMs + (long)_ctx.Options.QuietPeriod.TotalMilliseconds);
                }
            });

            if (unchanged)
            {
                await _adapter.MarkCleanAsync(path, ct).ConfigureAwait(false);
            }
            else
            {
                _workSignal.Set();
            }
        }, ct).ConfigureAwait(false);
    }
}
