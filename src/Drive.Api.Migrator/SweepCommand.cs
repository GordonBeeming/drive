using System.Data;
using Drive.Api.Data;
using Drive.Api.Storage;
using Drive.Contracts;
using Drive.Contracts.Sync;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Drive.Api.Migrator;

/// <summary>What one sweep removed, for the log and for tests.</summary>
public sealed record SweepReport
{
    public int SessionsExpired { get; set; }

    public int LeasesRemoved { get; set; }

    public long ChangesPruned { get; set; }

    public int VersionsPruned { get; set; }

    public int NodesPurged { get; set; }

    public int SessionsRemoved { get; set; }

    public int ChunksRemoved { get; set; }

    public int BlobsRemoved { get; set; }

    /// <summary>Blobs found by listing the store that no chunk row refers to, left by packs that failed after storing them.</summary>
    public int OrphanBlobsRemoved { get; set; }

    /// <summary>True when another sweep held the lock and this one did nothing.</summary>
    public bool Skipped { get; set; }
}

/// <summary>
/// Housekeeping that has to run outside request handling: expires stale intents and leases, prunes the
/// change feed, old versions and deleted nodes, and deletes chunks nothing references any more.
/// <para>
/// Safe to run twice and to interrupt. Each step works in short transactions of one batch, deletes only
/// what a query run at that moment still finds eligible, and a SQL application lock stops two sweeps
/// overlapping. Everything is system-wide, so items are logged with their mount rather than a caller.
/// </para>
/// </summary>
public sealed class SweepCommand(
    DriveDbContext db,
    IChunkStore chunks,
    TimeProvider clock,
    IOptions<SweepOptions> options,
    ILogger<SweepCommand> logger)
{
    private const string LockName = "drive-sweep";

    private readonly SweepOptions _o = options.Value;

    public async Task<int> RunAsync(CancellationToken ct)
    {
        await RunReportAsync(ct).ConfigureAwait(false);
        return 0;
    }

    public async Task<SweepReport> RunReportAsync(CancellationToken ct)
    {
        var report = new SweepReport();

        // EF keeps a connection it opened itself, so the session-owned lock lives as long as this run.
        await db.Database.OpenConnectionAsync(ct).ConfigureAwait(false);
        try
        {
            if (!await TryLockAsync(ct).ConfigureAwait(false))
            {
                logger.LogWarning("Another sweep holds the lock; this run did nothing.");
                report.Skipped = true;
                return report;
            }

            try
            {
                await ExpireAsync(report, ct).ConfigureAwait(false);
                await PruneChangesAsync(report, ct).ConfigureAwait(false);
                await PruneVersionsAsync(report, ct).ConfigureAwait(false);
                await PurgeDeletedNodesAsync(report, ct).ConfigureAwait(false);
                await RemoveFinishedSessionsAsync(report, ct).ConfigureAwait(false);
                await CollectChunksAsync(report, ct).ConfigureAwait(false);
                await CollectOrphanBlobsAsync(report, ct).ConfigureAwait(false);
            }
            finally
            {
                await ReleaseLockAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            await db.Database.CloseConnectionAsync().ConfigureAwait(false);
        }

        logger.LogInformation(
            OpsConsole.SweepDoneMarker + ": {SessionsExpired} sessions expired, {LeasesRemoved} leases removed, {ChangesPruned} changes pruned, "
            + "{VersionsPruned} versions pruned, {NodesPurged} nodes purged, {SessionsRemoved} sessions removed, "
            + "{ChunksRemoved} chunk rows, {BlobsRemoved} blobs and {OrphanBlobsRemoved} orphan blobs removed",
            report.SessionsExpired,
            report.LeasesRemoved,
            report.ChangesPruned,
            report.VersionsPruned,
            report.NodesPurged,
            report.SessionsRemoved,
            report.ChunksRemoved,
            report.BlobsRemoved,
            report.OrphanBlobsRemoved);
        return report;
    }

    /// <summary>Intents past their expiry stop blocking other devices, and lapsed leases are cleared.</summary>
    private async Task ExpireAsync(SweepReport report, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        int n;
        do
        {
            n = await db.Database.ExecuteSqlAsync($"""
                UPDATE TOP ({_o.BatchSize}) UploadSessions SET State = {(int)UploadState.Expired}
                WHERE State = {(int)UploadState.Open} AND ExpiresAt < {now}
                """, ct).ConfigureAwait(false);
            report.SessionsExpired += n;
        }
        while (n > 0);

        await RevokeLapsedLeasesAsync(report, now, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// A lease that lapsed is not just deleted: its holder may still have the file open and edited, and it would
    /// otherwise never learn the file was given away while the next device is granted the lease. Each one is
    /// announced as a <c>LeaseRevoked</c> to its holder, written like any other change under the mount's lock so the
    /// sequence stays gapless, and removed in the same transaction. The origin is the empty device id: the server.
    /// </summary>
    private async Task RevokeLapsedLeasesAsync(SweepReport report, DateTimeOffset now, CancellationToken ct)
    {
        while (true)
        {
            var mounts = await db.Leases
                .Where(l => l.ExpiresAt < now)
                .Select(l => l.MountId)
                .Distinct()
                .Take(_o.BatchSize)
                .ToListAsync(ct)
                .ConfigureAwait(false);
            if (mounts.Count == 0)
            {
                return;
            }

            foreach (var mountId in mounts)
            {
                await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
                var head = (await db.Database
                    .SqlQuery<long>($"SELECT HeadSeq AS Value FROM Mounts WITH (UPDLOCK, ROWLOCK) WHERE Id = {mountId}")
                    .ToListAsync(ct)
                    .ConfigureAwait(false)).Single();

                // Read again under the lock: a device may have renewed its lease since the list above.
                var lapsed = await db.Leases.AsTracking()
                    .Where(l => l.MountId == mountId && l.ExpiresAt < now)
                    .OrderBy(l => l.NodeId)
                    .Take(_o.BatchSize)
                    .ToListAsync(ct)
                    .ConfigureAwait(false);
                if (lapsed.Count > 0)
                {
                    var lapsedNodes = lapsed.Select(l => l.NodeId).ToList();
                    var generations = await db.Nodes
                        .Where(n => lapsedNodes.Contains(n.Id))
                        .ToDictionaryAsync(n => n.Id, n => n.LeaseGeneration, ct)
                        .ConfigureAwait(false);
                    var specs = lapsed
                        .Select(l => new ChangeSpec(
                            ChangeKind.LeaseRevoked, Guid.Empty, l.NodeId, TargetDeviceId: l.DeviceId, LeaseGeneration: generations.GetValueOrDefault(l.NodeId)))
                        .ToList();
                    await ChangeWriter.AppendAsync(db, mountId, head, now, specs, ct).ConfigureAwait(false);
                    db.Leases.RemoveRange(lapsed);
                    await db.SaveChangesAsync(ct).ConfigureAwait(false);
                }

                await tx.CommitAsync(ct).ConfigureAwait(false);
                report.LeasesRemoved += lapsed.Count;
                logger.LogDebug("Revoked {Count} lapsed lease(s) in mount {MountId}", lapsed.Count, mountId);
            }
        }
    }

    /// <summary>
    /// Removes feed entries that are old enough and that every recently active device has already read.
    /// A device not heard from within the retention window no longer holds anything back; it gets
    /// <c>cursor_too_old</c> and re-lists. Sequence numbers are gapless, so a window of N numbers is
    /// exactly N rows and the pruned watermark can advance with each batch.
    /// </summary>
    private async Task PruneChangesAsync(SweepReport report, CancellationToken ct)
    {
        var cutoff = clock.GetUtcNow().AddDays(-_o.ChangeRetentionDays);
        var mounts = await db.Mounts.Select(m => new { m.Id, m.PrunedThroughSeq }).ToListAsync(ct).ConfigureAwait(false);

        foreach (var mount in mounts)
        {
            var oldEnough = await db.Changes
                .Where(c => c.MountId == mount.Id && c.At < cutoff)
                .MaxAsync(c => (long?)c.Seq, ct)
                .ConfigureAwait(false);
            if (oldEnough is not { } upTo)
            {
                continue;
            }

            var slowestDevice = await db.DeviceCursors
                .Where(c => c.MountId == mount.Id && c.UpdatedAt >= cutoff)
                .MinAsync(c => (long?)c.Since, ct)
                .ConfigureAwait(false);
            if (slowestDevice is { } cursor)
            {
                upTo = Math.Min(upTo, cursor);
            }

            var done = mount.PrunedThroughSeq;
            while (done < upTo)
            {
                var next = Math.Min(done + _o.BatchSize, upTo);
                await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
                var removed = await db.Database.ExecuteSqlAsync(
                    $"DELETE FROM Changes WHERE MountId = {mount.Id} AND Seq > {done} AND Seq <= {next}", ct).ConfigureAwait(false);
                await db.Database.ExecuteSqlAsync(
                    $"UPDATE Mounts SET PrunedThroughSeq = {next} WHERE Id = {mount.Id} AND PrunedThroughSeq < {next}", ct).ConfigureAwait(false);
                await tx.CommitAsync(ct).ConfigureAwait(false);
                report.ChangesPruned += removed;
                done = next;
            }

            logger.LogDebug("Pruned the change feed of mount {MountId} through {Seq}", mount.Id, done);
        }
    }

    /// <summary>Keeps the newest versions of a file and anything younger than the retention age; the current version is always the newest.</summary>
    private async Task PruneVersionsAsync(SweepReport report, CancellationToken ct)
    {
        var cutoff = clock.GetUtcNow().AddDays(-_o.VersionRetentionDays);
        while (true)
        {
            var ids = await db.Database.SqlQuery<Guid>($"""
                SELECT TOP ({_o.BatchSize}) v.Id AS Value
                FROM (SELECT Id, CreatedAt, ROW_NUMBER() OVER (PARTITION BY NodeId ORDER BY Number DESC) AS rn FROM FileVersions) v
                WHERE v.rn > {_o.VersionsToKeep} AND v.CreatedAt < {cutoff}
                """).ToListAsync(ct).ConfigureAwait(false);
            if (ids.Count == 0)
            {
                return;
            }

            await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
            await db.VersionChunks.Where(vc => ids.Contains(vc.VersionId)).ExecuteDeleteAsync(ct).ConfigureAwait(false);
            var removed = await db.FileVersions.Where(v => ids.Contains(v.Id)).ExecuteDeleteAsync(ct).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
            report.VersionsPruned += removed;
        }
    }

    /// <summary>
    /// Removes nodes deleted longer ago than the retention age, with their versions, leases and uploads.
    /// A node goes only once nothing is left beneath it, so a deleted tree is taken apart from its leaves up
    /// over successive passes of this loop.
    /// </summary>
    private async Task PurgeDeletedNodesAsync(SweepReport report, CancellationToken ct)
    {
        var cutoff = clock.GetUtcNow().AddDays(-_o.DeletedNodeRetentionDays);
        while (true)
        {
            var ids = await db.Nodes
                .Where(n => n.DeletedAt < cutoff && !db.Nodes.Any(c => c.ParentId == n.Id))
                .OrderBy(n => n.DeletedAt)
                .Take(_o.BatchSize)
                .Select(n => n.Id)
                .ToListAsync(ct)
                .ConfigureAwait(false);
            if (ids.Count == 0)
            {
                return;
            }

            await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
            await db.Nodes.Where(n => ids.Contains(n.Id)).ExecuteUpdateAsync(s => s.SetProperty(n => n.CurrentVersionId, (Guid?)null), ct).ConfigureAwait(false);
            var versionIds = db.FileVersions.Where(v => ids.Contains(v.NodeId)).Select(v => v.Id);
            await db.VersionChunks.Where(vc => versionIds.Contains(vc.VersionId)).ExecuteDeleteAsync(ct).ConfigureAwait(false);
            await db.FileVersions.Where(v => ids.Contains(v.NodeId)).ExecuteDeleteAsync(ct).ConfigureAwait(false);
            await db.Leases.Where(l => ids.Contains(l.NodeId)).ExecuteDeleteAsync(ct).ConfigureAwait(false);
            var sessionIds = db.UploadSessions.Where(s => ids.Contains(s.NodeId)).Select(s => s.Id);
            await db.UploadSessionChunks.Where(c => sessionIds.Contains(c.SessionId)).ExecuteDeleteAsync(ct).ConfigureAwait(false);
            await db.UploadSessions.Where(s => ids.Contains(s.NodeId)).ExecuteDeleteAsync(ct).ConfigureAwait(false);
            var removed = await db.Nodes.Where(n => ids.Contains(n.Id)).ExecuteDeleteAsync(ct).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
            report.NodesPurged += removed;
        }
    }

    private async Task RemoveFinishedSessionsAsync(SweepReport report, CancellationToken ct)
    {
        var cutoff = clock.GetUtcNow().AddDays(-_o.FinishedSessionRetentionDays);
        while (true)
        {
            var ids = await db.UploadSessions
                .Where(s => s.State != UploadState.Open && s.ExpiresAt < cutoff)
                .OrderBy(s => s.ExpiresAt)
                .Take(_o.BatchSize)
                .Select(s => s.Id)
                .ToListAsync(ct)
                .ConfigureAwait(false);
            if (ids.Count == 0)
            {
                return;
            }

            await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
            await db.UploadSessionChunks.Where(c => ids.Contains(c.SessionId)).ExecuteDeleteAsync(ct).ConfigureAwait(false);
            var removed = await db.UploadSessions.Where(s => ids.Contains(s.Id)).ExecuteDeleteAsync(ct).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
            report.SessionsRemoved += removed;
        }
    }

    /// <summary>
    /// Deletes chunk rows no version lists and no open upload expects, then their blobs. The row goes
    /// first: a blob without a row is only waste, a row without a blob would lose data. The blob is queued in
    /// <c>PendingBlobDeletes</c> by the same transaction that deletes the row, so a stop or a storage failure between
    /// the two cannot lose track of it; the queue is drained here, and again at the start of every sweep. A blob is
    /// deleted only if it has not been rewritten since it was queued, which covers a client that re-uploads the chunk
    /// in between.
    /// </summary>
    private async Task CollectChunksAsync(SweepReport report, CancellationToken ct)
    {
        var cutoff = clock.GetUtcNow().AddHours(-_o.MinChunkAgeHours);
        await DrainBlobDeletesAsync(report, ct).ConfigureAwait(false);
        while (true)
        {
            var candidates = await db.Chunks
                .Where(c => c.CreatedAt < cutoff
                    && !db.VersionChunks.Any(vc => vc.ChunkId == c.Id)
                    && !db.UploadSessionChunks.Any(u => u.Sha256 == c.Sha256
                        && db.UploadSessions.Any(s => s.Id == u.SessionId && s.MountId == c.MountId && s.State == UploadState.Open)))
                .OrderBy(c => c.Id)
                .Take(_o.BatchSize)
                .Select(c => new { c.Id, c.MountId, c.Sha256 })
                .ToListAsync(ct)
                .ConfigureAwait(false);
            if (candidates.Count == 0)
            {
                return;
            }

            var ids = candidates.Select(c => c.Id).ToList();
            int gone;
            await using (var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false))
            {
                // The same test as the query above, evaluated again at delete time.
                await db.Chunks
                    .Where(c => ids.Contains(c.Id)
                        && c.CreatedAt < cutoff
                        && !db.VersionChunks.Any(vc => vc.ChunkId == c.Id)
                        && !db.UploadSessionChunks.Any(u => u.Sha256 == c.Sha256
                            && db.UploadSessions.Any(s => s.Id == u.SessionId && s.MountId == c.MountId && s.State == UploadState.Open)))
                    .ExecuteDeleteAsync(ct)
                    .ConfigureAwait(false);

                var kept = (await db.Chunks.Where(c => ids.Contains(c.Id)).Select(c => c.Id).ToListAsync(ct).ConfigureAwait(false)).ToHashSet();
                var removed = candidates.Where(c => !kept.Contains(c.Id)).ToList();
                db.PendingBlobDeletes.AddRange(removed.Select(c => new PendingBlobDelete
                {
                    MountId = c.MountId,
                    Sha256 = c.Sha256,
                    QueuedAt = clock.GetUtcNow(),
                }));
                await db.SaveChangesAsync(ct).ConfigureAwait(false);
                await tx.CommitAsync(ct).ConfigureAwait(false);
                gone = removed.Count;
            }

            report.ChunksRemoved += gone;
            await DrainBlobDeletesAsync(report, ct).ConfigureAwait(false);
            if (gone == 0)
            {
                // Every candidate was claimed again before the delete; nothing more to do this run.
                return;
            }
        }
    }

    private sealed class PresentRow
    {
        public Guid MountId { get; set; }

        public string Sha256 { get; set; } = string.Empty;
    }

    /// <summary>
    /// A chunk pack stores its blobs first and inserts the rows last, so a pack that fails or is cancelled in between
    /// leaves blobs the database never heard of, which the row-driven collection above cannot see. This lists the store
    /// instead and removes blobs with no row. Only blobs older than the minimum chunk age are looked at, so a pack still
    /// in flight is safe, and the delete is conditional on the blob not having been rewritten since the listing.
    /// </summary>
    private async Task CollectOrphanBlobsAsync(SweepReport report, CancellationToken ct)
    {
        var cutoff = clock.GetUtcNow().AddHours(-_o.MinChunkAgeHours);
        var batch = new List<StoredChunkBlob>(_o.BatchSize);
        await foreach (var blob in chunks.ListOlderThanAsync(cutoff, ct).ConfigureAwait(false))
        {
            batch.Add(blob);
            if (batch.Count >= _o.BatchSize)
            {
                await RemoveOrphansAsync(batch, cutoff, report, ct).ConfigureAwait(false);
                batch.Clear();
            }
        }

        if (batch.Count > 0)
        {
            await RemoveOrphansAsync(batch, cutoff, report, ct).ConfigureAwait(false);
        }
    }

    private async Task RemoveOrphansAsync(List<StoredChunkBlob> batch, DateTimeOffset cutoff, SweepReport report, CancellationToken ct)
    {
        var json = System.Text.Json.JsonSerializer.Serialize(batch.Select(b => new { m = b.MountId, h = b.Hash.Hex }));
        var present = (await db.Database.SqlQuery<PresentRow>($"""
            SELECT c.MountId, c.Sha256
            FROM Chunks c
            JOIN OPENJSON({json}) WITH (m uniqueidentifier '$.m', h char(64) '$.h') j ON c.MountId = j.m AND c.Sha256 = j.h
            """).ToListAsync(ct).ConfigureAwait(false))
            .Select(r => (r.MountId, r.Sha256))
            .ToHashSet();

        foreach (var blob in batch.Where(b => !present.Contains((b.MountId, b.Hash.Hex))))
        {
            if (await chunks.DeleteIfOlderThanAsync(blob.MountId, blob.Hash, cutoff, ct).ConfigureAwait(false))
            {
                report.OrphanBlobsRemoved++;
            }
        }
    }

    /// <summary>Deletes the blobs of removed chunk rows, oldest first, and forgets each only once its blob is gone or was rewritten.</summary>
    private async Task DrainBlobDeletesAsync(SweepReport report, CancellationToken ct)
    {
        while (true)
        {
            var batch = await db.PendingBlobDeletes.OrderBy(p => p.Id).Take(_o.BatchSize).ToListAsync(ct).ConfigureAwait(false);
            if (batch.Count == 0)
            {
                return;
            }

            foreach (var pending in batch)
            {
                // Blob timestamps have one-second resolution; the margin keeps a rewrite in the queueing second visible.
                var unmodifiedSince = pending.QueuedAt.AddSeconds(-5);
                logger.LogDebug("Deleting the blob of chunk {Hash} of mount {MountId}", pending.Sha256, pending.MountId);
                if (await chunks.DeleteIfOlderThanAsync(pending.MountId, ContentHash.FromHex(pending.Sha256), unmodifiedSince, ct).ConfigureAwait(false))
                {
                    report.BlobsRemoved++;
                }

                await db.PendingBlobDeletes.Where(p => p.Id == pending.Id).ExecuteDeleteAsync(ct).ConfigureAwait(false);
            }
        }
    }

    private async Task<bool> TryLockAsync(CancellationToken ct)
    {
        await using var command = db.Database.GetDbConnection().CreateCommand();
        command.CommandText = """
            DECLARE @result int;
            EXEC @result = sp_getapplock @Resource = @name, @LockMode = 'Exclusive', @LockOwner = 'Session', @LockTimeout = 0;
            SELECT @result;
            """;
        var name = command.CreateParameter();
        name.ParameterName = "@name";
        name.Value = LockName;
        command.Parameters.Add(name);
        var result = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return Convert.ToInt32(result, System.Globalization.CultureInfo.InvariantCulture) >= 0;
    }

    private async Task ReleaseLockAsync()
    {
        await using var command = db.Database.GetDbConnection().CreateCommand();
        command.CommandText = "EXEC sp_releaseapplock @Resource = @name, @LockOwner = 'Session'";
        var name = command.CreateParameter();
        name.ParameterName = "@name";
        name.Value = LockName;
        command.Parameters.Add(name);
        try
        {
            await command.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is DataException or InvalidOperationException or System.Data.Common.DbException)
        {
            // Closing the connection releases a session lock anyway.
            logger.LogWarning(ex, "Releasing the sweep lock failed; closing the connection will release it.");
        }
    }
}
