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
public sealed record NodeLite(Guid Id, NodeKind Kind, Guid? CurrentVersionId, long CurrentVersionNumber, long LeaseGeneration, Guid? CreatedByDeviceId);

/// <summary>Nodes, leases and versions loaded once so a batch decides every item from memory.</summary>
public sealed class LeaseWorkset
{
    public Dictionary<Guid, NodeLite> Nodes { get; } = [];

    public Dictionary<Guid, Lease> Leases { get; } = [];

    public Dictionary<Guid, FileVersion> Versions { get; } = [];

    /// <summary>Nodes whose lease generation moved, to be written in one statement by <see cref="LeaseService.FlushAsync"/>.</summary>
    public Dictionary<Guid, long> GenerationChanges { get; } = [];

    /// <summary>Sessions of leases taken over after they lapsed, to be expired in one statement.</summary>
    public HashSet<Guid> SessionsToExpire { get; } = [];

    /// <summary>Files with no recorded maker that a device claimed by declaring an upload, to be written in one statement.</summary>
    public Dictionary<Guid, Guid> MakersClaimed { get; } = [];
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
            .Select(n => new NodeLite(n.Id, n.Kind, n.CurrentVersionId, n.CurrentVersionNumber, n.LeaseGeneration, n.CreatedByDeviceId))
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
            results.Add(GrantOne(txn, set, nodeId, deviceId));
        }

        await FlushAsync(txn, set, ct).ConfigureAwait(false);
        return results;
    }

    /// <summary>
    /// Writes what the grants of a batch decided in two statements, however many files it covered: the new lease
    /// generations, and the expiry of the sessions that belonged to leases taken over after they lapsed.
    /// </summary>
    public async Task FlushAsync(MountTxn txn, LeaseWorkset set, CancellationToken ct)
    {
        if (set.GenerationChanges.Count > 0)
        {
            var json = System.Text.Json.JsonSerializer.Serialize(set.GenerationChanges.Select(c => new { id = c.Key, g = c.Value }));
            await txn.Db.Database.ExecuteSqlAsync($"""
                UPDATE n SET LeaseGeneration = j.g
                FROM Nodes n
                JOIN OPENJSON({json}) WITH (id uniqueidentifier '$.id', g bigint '$.g') AS j ON n.Id = j.id
                """, ct).ConfigureAwait(false);
            set.GenerationChanges.Clear();
        }

        if (set.MakersClaimed.Count > 0)
        {
            var json = System.Text.Json.JsonSerializer.Serialize(set.MakersClaimed.Select(c => new { id = c.Key, d = c.Value }));
            await txn.Db.Database.ExecuteSqlAsync($"""
                UPDATE n SET CreatedByDeviceId = j.d
                FROM Nodes n
                JOIN OPENJSON({json}) WITH (id uniqueidentifier '$.id', d uniqueidentifier '$.d') AS j ON n.Id = j.id
                WHERE n.CreatedByDeviceId IS NULL
                """, ct).ConfigureAwait(false);
            set.MakersClaimed.Clear();
        }

        if (set.SessionsToExpire.Count > 0)
        {
            var json = System.Text.Json.JsonSerializer.Serialize(set.SessionsToExpire);
            await txn.Db.Database.ExecuteSqlAsync($"""
                UPDATE UploadSessions SET State = {(int)UploadState.Expired}
                WHERE State = {(int)UploadState.Open}
                  AND Id IN (SELECT CONVERT(uniqueidentifier, [value]) FROM OPENJSON({json}))
                """, ct).ConfigureAwait(false);
            set.SessionsToExpire.Clear();
        }
    }

    /// <summary>
    /// Extends leases the device already holds at the generation it presents, and changes nothing else: a renewal can
    /// neither grant a lease nor take one, and a refusal says why and leaves every row as it was.
    /// </summary>
    public async Task<IReadOnlyList<RenewLeaseItem>> RenewAsync(
        MountTxn txn,
        IReadOnlyList<(Guid NodeId, long Generation)> entries,
        Guid deviceId,
        CancellationToken ct)
    {
        var set = await LoadAsync(txn, entries.Select(e => e.NodeId).ToList(), ct).ConfigureAwait(false);
        var expires = txn.Now.AddHours(options.Value.LeaseHours);
        var results = new List<RenewLeaseItem>(entries.Count);
        foreach (var (nodeId, presented) in entries)
        {
            var id = NodeId.From(nodeId);
            if (!set.Nodes.TryGetValue(nodeId, out var node))
            {
                results.Add(new RenewLeaseItem(id, null, ErrorCodes.NotFound));
                continue;
            }

            if (node.Kind != NodeKind.File)
            {
                results.Add(new RenewLeaseItem(id, null, ErrorCodes.InvalidRequest));
                continue;
            }

            var current = node.LeaseGeneration;
            if (!set.Leases.TryGetValue(nodeId, out var lease))
            {
                // Generation 0 means the file was never leased at all; anything above it was held and has since lapsed or been released.
                results.Add(new RenewLeaseItem(id, null, current == 0 ? ErrorCodes.LeaseNotHeld : ErrorCodes.LeaseLapsed, null, current));
                continue;
            }

            if (lease.DeviceId != deviceId)
            {
                results.Add(new RenewLeaseItem(id, null, ErrorCodes.LeaseTaken, DeviceId.From(lease.DeviceId), current));
                continue;
            }

            if (current != presented)
            {
                results.Add(new RenewLeaseItem(id, null, ErrorCodes.LeaseStale, DeviceId.From(lease.DeviceId), current));
                continue;
            }

            // A declared lease runs to its upload's expiry, which the upload routes move.
            if (lease.State == LeaseState.Held)
            {
                lease.ExpiresAt = expires;
            }

            results.Add(new RenewLeaseItem(id, ToInfo(set, node, lease, null), null, DeviceId.From(lease.DeviceId), current));
        }

        return results;
    }

    /// <summary>
    /// Grants, renews or takes the lease on one node of the workset, writing a <c>LeaseRevoked</c> when it is taken.
    /// <paramref name="declaring"/> says the lease is wanted to upload content, not to read it.
    /// </summary>
    public LeaseOutcome GrantOne(MountTxn txn, LeaseWorkset set, Guid nodeId, Guid deviceId, bool declaring = false)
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

        if (node.CurrentVersionId is null && node.CreatedByDeviceId != deviceId
            && !(node.CreatedByDeviceId is null && lease?.DeviceId == deviceId))
        {
            // A file with no version yet has its content only on the device that made it. Anyone else granted the lease
            // would be handed an empty file in place of content that is on its way, and would take the lease from under
            // that upload. It waits as for a declared upload, whatever state the maker's lease is in (held after an
            // aborted session, lapsed, unlocked or swept); deleting the file is always open to a writer. Only where the
            // maker is unknown does a device that already holds the lease keep it, as the likeliest maker; a lease another
            // device was given before makers were recorded is not renewed into a grant here.
            //
            // When the maker could not be recorded, the first device to declare an upload while nobody holds a live lease
            // becomes the maker: it brings content, so nothing empty is handed out, and the maker's own retry is not shut
            // out after its lease has gone. Asking only to read is still refused.
            var claimable = declaring && node.CreatedByDeviceId is null && (lease is null || lease.ExpiresAt <= txn.Now);
            if (!claimable)
            {
                return new LeaseOutcome(nodeId, null, ErrorCodes.PendingUpload);
            }

            set.MakersClaimed[nodeId] = deviceId;
            node = node with { CreatedByDeviceId = deviceId };
            set.Nodes[nodeId] = node;
        }

        long generation = Math.Max(node.LeaseGeneration, 1);
        if (lease is null)
        {
            generation = node.LeaseGeneration + 1;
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
            Bump(set, node, generation);
        }
        else if (lease.DeviceId == deviceId)
        {
            if (lease.State == LeaseState.Declared && lease.ExpiresAt <= txn.Now)
            {
                Expire(set, lease);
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
            Expire(set, lease);
            generation = node.LeaseGeneration + 1;
            Bump(set, node, generation);
            lease.DeviceId = deviceId;
            lease.State = LeaseState.Held;
            lease.UploadSessionId = null;
            lease.ExpiresAt = expires;
            lease.CreatedAt = txn.Now;
            txn.Append(new ChangeSpec(ChangeKind.LeaseRevoked, deviceId, nodeId, TargetDeviceId: previous, LeaseGeneration: node.LeaseGeneration));
        }

        return new LeaseOutcome(nodeId, ToInfo(set, set.Nodes[nodeId], lease, previous), null);
    }

    public static LeaseInfo ToInfo(LeaseWorkset set, NodeLite node, Lease lease, Guid? previous) =>
        new(
            NodeId.From(node.Id),
            DeviceId.From(lease.DeviceId),
            lease.State,
            lease.ExpiresAt,
            node.CurrentVersionId is { } vid && set.Versions.TryGetValue(vid, out var v) ? v.ToInfo() : null,
            previous is { } p ? DeviceId.From(p) : null,
            node.LeaseGeneration);

    private static void Bump(LeaseWorkset set, NodeLite node, long generation)
    {
        set.Nodes[node.Id] = node with { LeaseGeneration = generation };
        set.GenerationChanges[node.Id] = generation;
    }

    private static void Expire(LeaseWorkset set, Lease lease)
    {
        if (lease.UploadSessionId is { } sessionId)
        {
            set.SessionsToExpire.Add(sessionId);
        }
    }
}
