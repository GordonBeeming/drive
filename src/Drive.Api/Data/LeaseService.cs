using Drive.Api.Infrastructure;
using Drive.Contracts;
using Drive.Contracts.Errors;
using Drive.Contracts.Nodes;
using Drive.Contracts.Sync;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Drive.Api.Data;

/// <summary>The result for one node of a lease request: a lease, or the error code that refused it.</summary>
public sealed record LeaseOutcome(Guid NodeId, LeaseInfo? Lease, string? ErrorCode);

/// <summary>
/// Grants leases inside a mount transaction. A lease is live while <c>ExpiresAt</c> is in the future;
/// the holder is replaced freely unless it has declared an upload that is still live.
/// </summary>
public sealed class LeaseService(IOptions<DriveOptions> options)
{
    public async Task<IReadOnlyList<LeaseOutcome>> GrantAsync(
        MountTxn txn,
        IReadOnlyList<Guid> nodeIds,
        Guid deviceId,
        CancellationToken ct)
    {
        var distinct = nodeIds.Distinct().ToList();
        var nodes = await txn.Db.Nodes
            .Where(n => distinct.Contains(n.Id) && n.MountId == txn.MountId && n.DeletedAt == null)
            .Select(n => new { n.Id, n.Kind, n.CurrentVersionId })
            .ToDictionaryAsync(n => n.Id, ct)
            .ConfigureAwait(false);
        var leases = await txn.Db.Leases.AsTracking()
            .Where(l => distinct.Contains(l.NodeId))
            .ToDictionaryAsync(l => l.NodeId, ct)
            .ConfigureAwait(false);
        var versionIds = nodes.Values.Where(n => n.CurrentVersionId is not null).Select(n => n.CurrentVersionId!.Value).ToList();
        var versions = await txn.Db.FileVersions
            .Where(v => versionIds.Contains(v.Id))
            .ToDictionaryAsync(v => v.Id, ct)
            .ConfigureAwait(false);

        var expires = txn.Now.AddHours(options.Value.LeaseHours);
        var results = new List<LeaseOutcome>(nodeIds.Count);

        foreach (var nodeId in nodeIds)
        {
            if (!nodes.TryGetValue(nodeId, out var node))
            {
                results.Add(new LeaseOutcome(nodeId, null, ErrorCodes.NotFound));
                continue;
            }

            if (node.Kind != NodeKind.File)
            {
                results.Add(new LeaseOutcome(nodeId, null, ErrorCodes.InvalidRequest));
                continue;
            }

            Guid? previous = null;
            leases.TryGetValue(nodeId, out var lease);

            if (lease is null)
            {
                lease = new Lease
                {
                    NodeId = nodeId,
                    MountId = txn.MountId,
                    DeviceId = deviceId,
                    State = LeaseState.Held,
                    ExpiresAt = expires,
                    CreatedAt = txn.Now,
                };
                txn.Db.Leases.Add(lease);
                leases[nodeId] = lease;
            }
            else if (lease.DeviceId == deviceId)
            {
                if (lease.State == LeaseState.Declared && lease.ExpiresAt <= txn.Now)
                {
                    await ExpireSessionAsync(txn, lease, ct).ConfigureAwait(false);
                    lease.State = LeaseState.Held;
                    lease.UploadSessionId = null;
                }

                if (lease.State == LeaseState.Held)
                {
                    lease.ExpiresAt = expires;
                }
            }
            else
            {
                if (lease.State == LeaseState.Declared && lease.ExpiresAt > txn.Now)
                {
                    results.Add(new LeaseOutcome(nodeId, null, ErrorCodes.PendingUpload));
                    continue;
                }

                // The old holder is told even if its lease had lapsed: it may still hold local edits.
                previous = lease.DeviceId;
                await ExpireSessionAsync(txn, lease, ct).ConfigureAwait(false);
                lease.DeviceId = deviceId;
                lease.State = LeaseState.Held;
                lease.UploadSessionId = null;
                lease.ExpiresAt = expires;
                lease.CreatedAt = txn.Now;
                txn.Append(new ChangeSpec(ChangeKind.LeaseRevoked, deviceId, nodeId, TargetDeviceId: previous));
            }

            var version = node.CurrentVersionId is { } vid && versions.TryGetValue(vid, out var v) ? v.ToInfo() : null;
            results.Add(new LeaseOutcome(
                nodeId,
                new LeaseInfo(
                    NodeId.From(nodeId),
                    DeviceId.From(lease.DeviceId),
                    lease.State,
                    lease.ExpiresAt,
                    version,
                    previous is { } p ? DeviceId.From(p) : null),
                null));
        }

        return results;
    }

    private static async Task ExpireSessionAsync(MountTxn txn, Lease lease, CancellationToken ct)
    {
        if (lease.UploadSessionId is { } sessionId)
        {
            await txn.Db.UploadSessions
                .Where(s => s.Id == sessionId && s.State == UploadState.Open)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.State, UploadState.Expired), ct)
                .ConfigureAwait(false);
        }
    }
}
