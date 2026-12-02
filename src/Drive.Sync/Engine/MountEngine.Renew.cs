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
        while (!ct.IsCancellationRequested)
        {
            var due = Store.ListHotFilesLeaseDueBefore(MountId, horizon, _ctx.Options.LeaseBatchSize);
            if (due.Count == 0)
            {
                return renewed;
            }

            var response = await MountWriteAsync(
                () => Api.RequestLeasesAsync(MountId, new BatchLeaseRequest(due.Select(r => r.NodeId).ToList()), ct), 0, ct)
                .ConfigureAwait(false);
            for (var i = 0; i < due.Count && i < response.Items.Count; i++)
            {
                var row = due[i];
                var item = response.Items[i];
                if (item.Lease is { } lease && (lease.Version is not { } newer || newer.Number <= row.VersionNumber))
                {
                    RememberLease(row.NodeId, lease.ExpiresAt, lease.Generation);
                    renewed++;
                    continue;
                }

                if (item.ErrorCode == ErrorCodes.NotFound)
                {
                    // Gone on the server; the feed's delete will say so. Do not ask again until it does.
                    Store.SetLeaseUntil(MountId, row.NodeId, long.MaxValue);
                    continue;
                }

                // Another device has a newer version, or is uploading one: this copy is no longer the file's.
                var fresh = Store.GetNode(MountId, row.NodeId);
                if (fresh is { State: NodeState.Hot })
                {
                    await WithTreeLockAsync(
                        () => HandleLeaseLostAsync(fresh, item.Lease?.Version, ct), ct).ConfigureAwait(false);
                }

                if (Store.GetNode(MountId, row.NodeId) is { State: NodeState.Hot })
                {
                    // Still hot after that (a local edit is being kept): stop asking about it this pass.
                    Store.SetLeaseUntil(MountId, row.NodeId, horizon + 1);
                }
            }
        }

        return renewed;
    }
}
