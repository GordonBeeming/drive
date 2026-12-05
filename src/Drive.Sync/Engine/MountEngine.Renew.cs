using Drive.Contracts;
using Drive.Contracts.Errors;
using Drive.Contracts.Nodes;
using Drive.Contracts.Sync;
using Drive.Sync.State;
using Microsoft.Extensions.Logging;

namespace Drive.Sync.Engine;

internal sealed partial class MountEngine
{
    private readonly Signal _renewSignal = new();

    /// <summary>
    /// Whether another device held the file between this device's last recorded grant and the grant just received
    /// (which the caller has not recorded yet). The answer may name the old holder; when it does not, a generation other
    /// than the one this device believed it still held (unexpired) says the same. A lease that had lapsed by its own time
    /// is not counted: the server's sweep takes those back with nobody else involved. A grant route that can take a lease
    /// over hands this device a lease that was someone else's a moment ago, so what it holds locally is judged as content
    /// made without the lease.
    /// </summary>
    private bool LeaseTakenMeanwhile(NodeId nodeId, LeaseInfo? granted)
    {
        if (granted is null)
        {
            return false;
        }

        if (granted.PreviousHolder is { } previous && previous != _ctx.DeviceId)
        {
            return true;
        }

        var held = Store.GetLeaseGeneration(MountId, nodeId);
        return granted.Generation > 0 && held > 0 && granted.Generation != held
            && Store.GetLeaseUntil(MountId, nodeId) > _ctx.NowMs;
    }

    /// <summary>
    /// A lease came back to this device after another device held it. A copy that still is the content this device last
    /// synced is the file as it was and stays, under the new grant. A copy edited meanwhile was edited without the lease:
    /// it becomes a conflict copy, uploaded as a new file, and the lease that was taken back for it is let go again.
    /// The caller holds the tree lock.
    /// </summary>
    private async Task<bool> KeepCopyAfterTakeoverAsync(NodeId nodeId, LeaseInfo granted, CancellationToken ct)
    {
        if (Store.GetNode(MountId, nodeId) is not { Kind: NodeKind.File, State: NodeState.Hot } row
            || Store.GetPath(MountId, nodeId) is not { } path)
        {
            return false;
        }

        var local = await _adapter.GetStateAsync(path, ct).ConfigureAwait(false);
        if (local.Exists && local.IsMaterialized && local.IsDirty)
        {
            var (chunks, _) = await HashWithGenerationAsync(path, ct).ConfigureAwait(false);
            if (row.VersionNumber == 0 || chunks.Hash != row.Hash)
            {
                _log.LogInformation("{Path} was edited while another device held its lease; keeping the edit as a conflict copy.", path);
                await ConflictCopyAsync(row, granted.Version, ct).ConfigureAwait(false);
                try
                {
                    await Api.ReleaseLeaseAsync(nodeId, ct).ConfigureAwait(false);
                }
                catch (DriveApiException ex)
                {
                    _log.LogWarning(ex, "Could not release the lease on {Path}; it will expire.", path);
                }

                return false;
            }
        }

        RememberLease(nodeId, granted.ExpiresAt, granted.Generation);
        return true;
    }

    private void RememberLease(NodeId nodeId, DateTimeOffset? expiresAt, long generation = 0)
    {
        Store.SetLeaseUntil(MountId, nodeId, expiresAt?.ToUnixTimeMilliseconds() ?? 0);
        if (generation > 0)
        {
            Store.SetLeaseGeneration(MountId, nodeId, generation);
        }
    }

    /// <summary>
    /// Keeps the leases of files that stay hot. A lease lapses after a day, and the server's sweep takes lapsed ones
    /// back with a notice that makes a device give the file up; without renewal every file pulled would be a
    /// placeholder again a day later. Files whose lease lapses within <see cref="DriveSyncOptions.LeaseRenewBefore"/> are
    /// renewed in batches, so a device that was off for days renews them all on its first pass.
    /// </summary>
    private async Task RenewLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var interval = _ctx.Options.LeaseRenewInterval;
            var jittered = interval * (0.8 + (Random.Shared.NextDouble() * 0.4));
            try
            {
                await _renewSignal.WaitAsync(jittered, ct).ConfigureAwait(false);
                await RenewLeasesAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex) when (Failure.IsOffline(ex) || Failure.IsRateLimited(ex) || Failure.IsUnauthorized(ex))
            {
                _log.LogInformation(ex, "Could not renew leases now; the next pass will.");
            }
        }
    }

    /// <summary>One renewal pass. Returns how many leases were renewed.</summary>
    internal async Task<int> RenewLeasesAsync(CancellationToken ct)
    {
        if (IsReader)
        {
            return 0;
        }

        var renewed = 0;
        var horizon = _ctx.NowMs + (long)_ctx.Options.LeaseRenewBefore.TotalMilliseconds;

        // Each file is asked about once a pass: a lease the server grants for less than the renewal window would
        // otherwise still be due after its renewal, and the pass would never end.
        var asked = new HashSet<NodeId>();
        while (!ct.IsCancellationRequested)
        {
            var due = Store.ListHotFilesLeaseDueBefore(MountId, horizon, _ctx.Options.LeaseBatchSize + asked.Count)
                .Where(r => asked.Add(r.NodeId))
                .Take(_ctx.Options.LeaseBatchSize)
                .ToList();
            if (due.Count == 0)
            {
                return renewed;
            }

            // A lease this device holds at a known generation is renewed only as that grant: the renewal never takes the
            // lease from anyone. A file whose lease this device never recorded (bytes adopted as the server's) asks for
            // one the ordinary way, and what it holds is judged against the answer.
            var held = due.Where(r => Store.GetLeaseGeneration(MountId, r.NodeId) > 0).ToList();
            var unknown = due.Where(r => Store.GetLeaseGeneration(MountId, r.NodeId) == 0).ToList();
            if (held.Count > 0)
            {
                var entries = held.Select(r => new RenewLeaseEntry(r.NodeId, Store.GetLeaseGeneration(MountId, r.NodeId))).ToList();
                var answer = await MountWriteAsync(() => Api.RenewLeasesAsync(MountId, new BatchRenewRequest(entries), ct), 0, ct)
                    .ConfigureAwait(false);
                for (var i = 0; i < held.Count && i < answer.Items.Count; i++)
                {
                    var row = held[i];
                    var item = answer.Items[i];
                    if (item.Lease is { } lease && (lease.Version is not { } newer || newer.Number <= row.VersionNumber))
                    {
                        RememberLease(row.NodeId, lease.ExpiresAt, lease.Generation);
                        renewed++;
                    }
                    else if (item.ErrorCode == ErrorCodes.NotFound)
                    {
                        // Gone on the server; the feed's delete will say so. Do not ask again until it does.
                        Store.SetLeaseUntil(MountId, row.NodeId, long.MaxValue);
                    }
                    else if (item.ErrorCode == ErrorCodes.LeaseNotHeld
                        || (item.ErrorCode == ErrorCodes.LeaseLapsed && item.CurrentGeneration == entries[i].Generation))
                    {
                        // Nobody else has held it since this device did: asking for it again takes it from nobody.
                        unknown.Add(row);
                    }
                    else
                    {
                        // Taken by another device, held since at another generation, or a newer version exists: what
                        // is on disk was not held under this lease. A clean copy goes back to a placeholder; an edit is
                        // kept as a conflict copy.
                        await LeaseRefusedAsync(row, item.Lease?.Version, horizon, ct).ConfigureAwait(false);
                    }
                }
            }

            if (unknown.Count == 0)
            {
                continue;
            }

            var response = await MountWriteAsync(
                () => Api.RequestLeasesAsync(MountId, new BatchLeaseRequest(unknown.Select(r => r.NodeId).ToList()), ct), 0, ct)
                .ConfigureAwait(false);
            for (var i = 0; i < unknown.Count && i < response.Items.Count; i++)
            {
                var row = unknown[i];
                var item = response.Items[i];
                if (item.Lease is { } lease && (lease.Version is not { } newer || newer.Number <= row.VersionNumber))
                {
                    if (LeaseTakenMeanwhile(row.NodeId, lease))
                    {
                        // The grant took the lease back from another device; what is on disk is judged before it is owned.
                        if (await WithTreeLockAsync(() => KeepCopyAfterTakeoverAsync(row.NodeId, lease, ct), ct).ConfigureAwait(false))
                        {
                            renewed++;
                        }

                        continue;
                    }

                    RememberLease(row.NodeId, lease.ExpiresAt, lease.Generation);
                    renewed++;
                    continue;
                }

                if (item.ErrorCode == ErrorCodes.NotFound)
                {
                    Store.SetLeaseUntil(MountId, row.NodeId, long.MaxValue);
                    continue;
                }

                // Another device has a newer version, or is uploading one: this copy is no longer the file's.
                await LeaseRefusedAsync(row, item.Lease?.Version, horizon, ct).ConfigureAwait(false);
            }
        }

        return renewed;
    }

    private async Task LeaseRefusedAsync(NodeRow row, VersionInfo? newer, long horizon, CancellationToken ct)
    {
        var fresh = Store.GetNode(MountId, row.NodeId);
        if (fresh is { State: NodeState.Hot })
        {
            await WithTreeLockAsync(() => HandleLeaseLostAsync(fresh, newer, ct), ct).ConfigureAwait(false);
        }

        if (Store.GetNode(MountId, row.NodeId) is { State: NodeState.Hot })
        {
            // Still hot after that (a local edit is being kept): stop asking about it this pass.
            Store.SetLeaseUntil(MountId, row.NodeId, horizon + 1);
        }
    }
}
