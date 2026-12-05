using System.Diagnostics;
using Drive.Api.Infrastructure;
using Drive.Contracts.Errors;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;
using Drive.Contracts.Mounts;
using Drive.Contracts.Nodes;
using Drive.Contracts.Sync;
using Microsoft.EntityFrameworkCore;

namespace Drive.Api.Data;

/// <summary>A change to record, before it has a sequence number.</summary>
public sealed record ChangeSpec(
    ChangeKind Kind,
    Guid OriginDeviceId,
    Guid? NodeId = null,
    Guid? ParentId = null,
    string? Name = null,
    NodeKind? NodeKind = null,
    FileVersion? Version = null,
    Guid? TargetDeviceId = null,
    long? LeaseGeneration = null);

/// <summary>What a unit of work sees inside a mount transaction.</summary>
public sealed class MountTxn(DriveDbContext db, Guid mountId, DateTimeOffset now, long head)
{
    private readonly List<ChangeSpec> _pending = [];

    public DriveDbContext Db { get; } = db;

    public Guid MountId { get; } = mountId;

    public DateTimeOffset Now { get; } = now;

    /// <summary>The mount's head sequence number when the lock was taken.</summary>
    public long Head { get; } = head;

    /// <summary>Queues a change. It gets its sequence number when the transaction ends, in queue order.</summary>
    public void Append(ChangeSpec change) => _pending.Add(change);

    internal IReadOnlyList<ChangeSpec> Pending => _pending;
}

/// <summary>
/// Runs a write against one mount inside a transaction that also assigns change sequence numbers.
/// <para>
/// Why the sequence has no gaps and never goes backwards: the transaction first reads the mount row
/// with an update lock, which it keeps until commit. Every other writer to that mount waits at that
/// same line, so writers to a mount run one at a time, and each takes
/// <c>HeadSeq + 1 ... HeadSeq + n</c> inside its own transaction, writes the change rows and the new
/// <c>HeadSeq</c> together, and commits. A rollback undoes the increment as well, so a number is
/// never consumed without its row, and because the next writer only starts after this commit, a
/// reader can never see change N + 1 without change N. The price is that writes to one mount are
/// serialised; writes to different mounts do not wait on each other.
/// </para>
/// </summary>
public sealed class MountWork(
    DriveDbContext db,
    TimeProvider clock,
    ChangeSignal signal,
    ILogger<MountWork> logger,
    IOptions<DriveOptions> options)
{
    /// <summary>
    /// Runs <paramref name="work"/> under the mount's lock. The caller's membership and role are read again
    /// once the lock is held: the check made before queueing says nothing about a caller who was removed or
    /// demoted while this request waited, and the same check re-runs if the execution strategy retries.
    /// </summary>
    public async Task<T> RunAsync<T>(
        Guid mountId,
        Caller caller,
        MountRole minimum,
        Func<MountTxn, Task<T>> work,
        CancellationToken cancellationToken)
    {
        var strategy = db.Database.CreateExecutionStrategy();

        var result = await strategy.ExecuteAsync(async () =>
        {
            try
            {
                // A retry starts from nothing: whatever the failed attempt tracked is stale.
                db.ChangeTracker.Clear();
                var queued = Stopwatch.StartNew();
                var commandsBefore = db.CommandCount;
                await using var tx = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

                // Bounded: a write that cannot get the lock in time says so, and the caller retries, rather than waiting
                // out the SQL command timeout and looking like a server that does not answer.
                var waitMs = Math.Max(1, options.Value.MountLockWaitSeconds) * 1000;

                // SET takes no parameters; the value is an integer formatted here, never text from a caller.
#pragma warning disable EF1003
                await db.Database.ExecuteSqlRawAsync("SET LOCK_TIMEOUT " + waitMs.ToString(System.Globalization.CultureInfo.InvariantCulture), cancellationToken).ConfigureAwait(false);
#pragma warning restore EF1003

                var heads = await db.Database
                    .SqlQuery<long>($"SELECT HeadSeq AS Value FROM Mounts WITH (UPDLOCK, ROWLOCK) WHERE Id = {mountId}")
                    .ToListAsync(cancellationToken)
                    .ConfigureAwait(false);
                if (heads.Count == 0)
                {
                    throw ApiException.NotFound();
                }

                var lockWait = queued.Elapsed;
                var role = await db.MountMembers
                    .Where(m => m.MountId == mountId && m.UserId == caller.UserId)
                    .Select(m => (MountRole?)m.Role)
                    .SingleOrDefaultAsync(cancellationToken)
                    .ConfigureAwait(false);
                if (role is not { } granted)
                {
                    throw ApiException.NotFound();
                }

                if (granted < minimum)
                {
                    throw new ApiException(ErrorCodes.InsufficientRole, "Your role in this mount does not allow this.");
                }

                var txn = new MountTxn(db, mountId, clock.GetUtcNow(), heads[0]);
                var value = await work(txn).ConfigureAwait(false);

                var count = txn.Pending.Count;
                if (count > 0)
                {
                    await ChangeWriter.AppendAsync(db, mountId, txn.Head, txn.Now, txn.Pending, cancellationToken).ConfigureAwait(false);
                }

                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
                if (logger.IsEnabled(LogLevel.Debug))
                {
                    logger.LogDebug(
                        "Mount {MountId} write: waited {WaitMs:0} ms for the lock, held it {HeldMs:0} ms, {Commands} SQL command(s), {Changes} change(s)",
                        mountId,
                        lockWait.TotalMilliseconds,
                        (queued.Elapsed - lockWait).TotalMilliseconds,
                        db.CommandCount - commandsBefore,
                        count);
                }


                return (value, count);
            }
            catch (SqlException ex) when (ex.Number == 1222)
            {
                // Translated inside the strategy: the retrying strategy treats a lock timeout as transient and would
                // repeat the whole wait before giving up with an unrelated error.
                logger.LogWarning("Mount {MountId} stayed locked for {Seconds} s; the write was refused for a retry", mountId, options.Value.MountLockWaitSeconds);
                throw new ApiException(ErrorCodes.ConcurrentUpdate, "The mount is busy with another change. Retry shortly.") { RetryAfterSeconds = 2 };
            }
        }).ConfigureAwait(false);

        if (result.count > 0)
        {
            signal.Notify(mountId);
        }

        return result.value;
    }
}

/// <summary>
/// Turns queued changes into feed rows with the next sequence numbers. The caller must already hold the mount
/// row's update lock, which is what makes the numbers gapless; see <see cref="MountWork"/>.
/// </summary>
public static class ChangeWriter
{
    public static async Task AppendAsync(
        DriveDbContext db,
        Guid mountId,
        long head,
        DateTimeOffset at,
        IReadOnlyList<ChangeSpec> specs,
        CancellationToken ct)
    {
        var seq = head;
        foreach (var spec in specs)
        {
            seq++;
            db.Changes.Add(ToRow(mountId, seq, at, spec));
        }

        await db.Database
            .ExecuteSqlAsync($"UPDATE Mounts SET HeadSeq = {seq} WHERE Id = {mountId}", ct)
            .ConfigureAwait(false);
    }

    private static ChangeRow ToRow(Guid mountId, long seq, DateTimeOffset at, ChangeSpec spec) => new()
    {
        MountId = mountId,
        Seq = seq,
        Kind = spec.Kind,
        NodeId = spec.NodeId,
        ParentId = spec.ParentId,
        Name = spec.Name,
        NodeKind = spec.NodeKind,
        VersionId = spec.Version?.Id,
        VersionNumber = spec.Version?.Number,
        VersionSha256 = spec.Version?.Sha256,
        VersionSize = spec.Version?.Size,
        VersionDeviceId = spec.Version?.DeviceId,
        VersionCreatedAt = spec.Version?.CreatedAt,
        OriginDeviceId = spec.OriginDeviceId,
        TargetDeviceId = spec.TargetDeviceId,
        LeaseGeneration = spec.LeaseGeneration,
        At = at,
    };
}
