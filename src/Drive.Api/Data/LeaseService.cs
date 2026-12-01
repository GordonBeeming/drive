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

/// <summary>The part of a node a lease decision needs.</summary>
public sealed record NodeLite(Guid Id, NodeKind Kind, Guid? CurrentVersionId, long CurrentVersionNumber);

/// <summary>Nodes, leases and versions loaded once so a batch decides every item from memory.</summary>
public sealed class LeaseWorkset
{
    public Dictionary<Guid, NodeLite> Nodes { get; } = [];

    public Dictionary<Guid, Lease> Leases { get; } = [];

    public Dictionary<Guid, FileVersion> Versions { get; } = [];
}

/// <summary>
/// Grants leases inside a mount transaction. A lease is live while <c>ExpiresAt</c> is in the future;
/// the holder is replaced freely unless it has declared an upload that is still live.
/// </summary>
public sealed class LeaseService(IOptions<DriveOptions> options)
{
    public async Task<LeaseWorkset> LoadAsync(MountTxn txn, IReadOnlyCollection<Guid> nodeIds, CancellationToken ct)
    {
        var ids = nodeIds.Distinct().ToList();
        var set = new LeaseWorkset();
        foreach (var n in await txn.Db.Nodes
            .Where(n => ids.Contains(n.Id) && n.MountId == txn.MountId && n.DeletedAt == null)
            .Select(n => new NodeLite(n.Id, n.Kind, n.CurrentVersionId, n.CurrentVersionNumber))
            .ToListAsync(ct).ConfigureAwait(false))
        {
            set.Nodes[n.Id] = n;
        }

        foreach (var l in await txn.Db.Leases.AsTracking().Where(l => ids.Contains(l.NodeId)).ToListAsync(ct).ConfigureAwait(false))
        {
            set.Leases[l.NodeId] = l;
        }

        var versionIds = set.Nodes.Values.Where(n => n.CurrentVersionId is not null).Select(n => n.CurrentVersionId!.Value).ToList();
        foreach (var v in await txn.Db.FileVersions.Where(v => versionIds.Contains(v.Id)).ToListAsync(ct).ConfigureAwait(false))
        {
            set.Versions[v.Id] = v;
        }

        return set;
    }

    public async Task<IReadOnlyList<LeaseOutcome>> GrantAsync(
        MountTxn txn,
        IReadOnlyList<Guid> nodeIds,
        Guid deviceId,
        CancellationToken ct)
    {
        var set = await LoadAsync(txn, nodeIds, ct).ConfigureAwait(false);
        var results = new List<LeaseOutcome>(nodeIds.Count);
        foreach (var nodeId in nodeIds)
        {
            results.Add(await GrantOneAsync(txn, set, nodeId, deviceId, ct).ConfigureAwait(false));
        }

        return results;
    }

    /// <summary>Grants, renews or takes the lease on one node of the workset, writing a <c>LeaseRevoked</c> when it is taken.</summary>
    public async Task<LeaseOutcome> GrantOneAsync(MountTxn txn, LeaseWorkset set, Guid nodeId, Guid deviceId, CancellationToken ct)
    {
        if (!set.Nodes.TryGetValue(nodeId, out var node))
        {
            return new LeaseOutcome(nodeId, null, ErrorCodes.NotFound);
        }

        if (node.Kind != NodeKind.File)
        {
            return new LeaseOutcome(nodeId, null, ErrorCodes.InvalidRequest);
        }

        var expires = txn.Now.AddHours(options.Value.LeaseHours);
        Guid? previous = null;
        set.Leases.TryGetValue(nodeId, out var lease);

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
            set.Leases[nodeId] = lease;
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
                return new LeaseOutcome(nodeId, null, ErrorCodes.PendingUpload);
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

        return new LeaseOutcome(nodeId, ToInfo(set, node, lease, previous), null);
    }

    public static LeaseInfo ToInfo(LeaseWorkset set, NodeLite node, Lease lease, Guid? previous) =>
        new(
            NodeId.From(node.Id),
            DeviceId.From(lease.DeviceId),
            lease.State,
            lease.ExpiresAt,
            node.CurrentVersionId is { } vid && set.Versions.TryGetValue(vid, out var v) ? v.ToInfo() : null,
            previous is { } p ? DeviceId.From(p) : null);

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
