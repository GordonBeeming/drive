using System.Security.Claims;
using Drive.Api.Data;
using Drive.Api.Infrastructure;
using Drive.Api.Storage;
using Drive.Contracts;
using Drive.Contracts.Errors;
using Drive.Contracts.Mounts;
using Drive.Contracts.Nodes;
using Drive.Contracts.Sync;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Drive.Api.Endpoints;

/// <summary>The change feed and the two download routes.</summary>
public static class SyncEndpoints
{
    public static void MapSync(this IEndpointRouteBuilder app)
    {
        app.MapGet(Routes.MountChangesTemplate, GetChangesAsync);
        app.MapGet(Routes.VersionChunksTemplate, GetVersionChunksAsync);
        app.MapGet(Routes.MountChunkTemplate, GetChunkAsync);
    }

    private static async Task<IResult> GetChangesAsync(
        MountId mountId,
        long since,
        int? limit,
        ClaimsPrincipal principal,
        MountAccess access,
        DriveDbContext db,
        ChangeSignal signal,
        LongPollGate gate,
        TimeProvider clock,
        IOptions<DriveOptions> options,
        CancellationToken ct)
    {
        var caller = Caller.From(principal);
        await access.RequireMountAsync(caller, mountId.Value, MountRole.Reader, ct).ConfigureAwait(false);

        var take = limit ?? DriveLimits.PageSize;
        if (take > DriveLimits.PageSize)
        {
            throw ApiException.TooMany("The page size is too large.", DriveLimits.PageSize);
        }

        if (take < 1 || since < 0)
        {
            throw ApiException.Invalid("The cursor and page size must be positive.");
        }

        await RecordCursorAsync(db, caller.Device, mountId.Value, since, clock.GetUtcNow(), ct).ConfigureAwait(false);

        var settings = options.Value;
        var hold = TimeSpan.FromSeconds(Math.Clamp(settings.LongPollSeconds, 0, DriveLimits.LongPollSeconds));
        var recheck = TimeSpan.FromMilliseconds(Math.Max(50, settings.LongPollRecheckMilliseconds));
        var deadline = Environment.TickCount64 + (long)hold.TotalMilliseconds;

        // A place is taken only when this request is about to wait, so a request that is answered at once never counts.
        IDisposable? place = null;
        try
        {
            while (true)
            {
                // Subscribed before the query, so a change that commits in between still wakes the wait.
                var woken = signal.Subscribe(mountId.Value);

                var mount = await db.Mounts
                    .Where(m => m.Id == mountId.Value)
                    .Select(m => new { m.HeadSeq, m.PrunedThroughSeq })
                    .SingleOrDefaultAsync(ct)
                    .ConfigureAwait(false)
                    ?? throw ApiException.NotFound();

                if (since < mount.PrunedThroughSeq || since > mount.HeadSeq)
                {
                    throw new ApiException(ErrorCodes.CursorTooOld, "The cursor is outside the range the server still holds. List the tree again.");
                }

                if (mount.HeadSeq > since)
                {
                    var rows = await db.Changes
                        .Where(c => c.MountId == mountId.Value && c.Seq > since)
                        .OrderBy(c => c.Seq)
                        .Take(take)
                        .ToListAsync(ct)
                        .ConfigureAwait(false);

                    // The rows were read after the watermark, so a prune that committed in between is not yet in what
                    // was checked above. Asking again now, after the rows, closes that window: a prune that removed
                    // part of this page has by then moved the watermark past the cursor. The page must also begin at the
                    // next number, which is the same check made on the data itself.
                    var prunedNow = await db.Mounts.Where(m => m.Id == mountId.Value).Select(m => m.PrunedThroughSeq).SingleAsync(ct).ConfigureAwait(false);
                    if (since < prunedNow || (rows.Count > 0 && rows[0].Seq != since + 1))
                    {
                        throw new ApiException(ErrorCodes.CursorTooOld, "The cursor is outside the range the server still holds. List the tree again.");
                    }

                    var next = rows.Count > 0 ? rows[^1].Seq : since;
                    return TypedResults.Ok(new ChangePage(rows.Select(r => r.ToChange()).ToList(), next, mount.HeadSeq, next < mount.HeadSeq));
                }

                var remaining = deadline - Environment.TickCount64;
                if (remaining <= 0)
                {
                    return TypedResults.Ok(new ChangePage([], since, mount.HeadSeq, false));
                }

                place ??= gate.TryEnter(caller.Device, mountId.Value)
                    ?? throw new ApiException(ErrorCodes.RateLimited, "Too many change feed requests are already waiting. Keep one per mount.") { RetryAfterSeconds = 5 };

                // No connection is held while waiting: each pass above is a short query on its own.
                using var delay = CancellationTokenSource.CreateLinkedTokenSource(ct);
                await Task.WhenAny(woken, Task.Delay(TimeSpan.FromMilliseconds(Math.Min(remaining, recheck.TotalMilliseconds)), delay.Token))
                    .ConfigureAwait(false);
                await delay.CancelAsync().ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
            }
        }
        finally
        {
            place?.Dispose();
        }
    }

    /// <summary>
    /// Remembers how far each device has read, so the sweep never prunes changes a device still needs.
    /// A device idling at the same cursor rewrites its row at most once an hour.
    /// </summary>
    private static async Task RecordCursorAsync(
        DriveDbContext db,
        Guid deviceId,
        Guid mountId,
        long since,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var stale = now.AddHours(-1);
        var updated = await db.DeviceCursors
            .Where(c => c.DeviceId == deviceId && c.MountId == mountId && (c.Since != since || c.UpdatedAt < stale))
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.Since, since).SetProperty(c => c.UpdatedAt, now), ct)
            .ConfigureAwait(false);
        if (updated > 0)
        {
            return;
        }

        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO DeviceCursors (DeviceId, MountId, Since, UpdatedAt)
            SELECT {deviceId}, {mountId}, {since}, {now}
            WHERE NOT EXISTS (SELECT 1 FROM DeviceCursors WITH (UPDLOCK, HOLDLOCK) WHERE DeviceId = {deviceId} AND MountId = {mountId})
            """, ct).ConfigureAwait(false);
    }

    private static async Task<IResult> GetVersionChunksAsync(
        VersionId versionId,
        ClaimsPrincipal principal,
        MountAccess access,
        DriveDbContext db,
        CancellationToken ct)
    {
        var caller = Caller.From(principal);
        var (version, _) = await access.RequireVersionAsync(caller, versionId.Value, MountRole.Reader, ct).ConfigureAwait(false);

        var chunks = await db.VersionChunks
            .Where(vc => vc.VersionId == version.Id)
            .OrderBy(vc => vc.Ordinal)
            .Join(db.Chunks, vc => vc.ChunkId, c => c.Id, (vc, c) => new { c.Sha256, c.Size })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return TypedResults.Ok(new VersionChunkList(
            versionId,
            NodeId.From(version.NodeId),
            MountId.From(version.MountId),
            ContentHash.FromHex(version.Sha256),
            version.Size,
            chunks.Select(c => new ChunkRef(ContentHash.FromHex(c.Sha256), c.Size)).ToList()));
    }

    private static async Task<IResult> GetChunkAsync(
        MountId mountId,
        ContentHash hash,
        HttpContext http,
        ClaimsPrincipal principal,
        MountAccess access,
        DriveDbContext db,
        IChunkStore store,
        CancellationToken ct)
    {
        var caller = Caller.From(principal);
        await access.RequireMountAsync(caller, mountId.Value, MountRole.Reader, ct).ConfigureAwait(false);

        var known = await db.Chunks.AnyAsync(c => c.MountId == mountId.Value && c.Sha256 == hash.Hex, ct).ConfigureAwait(false);
        if (!known)
        {
            throw ApiException.NotFound();
        }

        var download = await store.OpenAsync(mountId.Value, hash, ct).ConfigureAwait(false);
        http.Response.ContentLength = download.Length;
        return TypedResults.Stream(download.Content, DriveMediaTypes.OctetStream);
    }
}
