using System.Diagnostics;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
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

public static class UploadEndpoints
{
    private static readonly string EmptyFileHash = Convert.ToHexStringLower(SHA256.HashData([]));

    public static void MapUploads(this IEndpointRouteBuilder app)
    {
        app.MapPost(Routes.NodeIntentTemplate, DeclareIntentAsync);
        app.MapGet(Routes.UploadTemplate, GetAsync);
        app.MapPut(Routes.UploadChunksTemplate, UploadChunksAsync);
        app.MapPost(Routes.UploadCommitTemplate, CommitAsync);
        app.MapDelete(Routes.UploadTemplate, AbortAsync);
    }

    private static async Task<IResult> DeclareIntentAsync(
        NodeId nodeId,
        DeclareIntentRequest request,
        ClaimsPrincipal principal,
        MountAccess access,
        MountWork work,
        CancellationToken ct)
    {
        var caller = Caller.From(principal);
        var (visible, _) = await access.RequireNodeAsync(caller, nodeId.Value, MountRole.Writer, ct).ConfigureAwait(false);
        var device = caller.Device;
        var chunks = ValidateIntent(request);

        var response = await work.RunAsync(visible.MountId, caller, MountRole.Writer, async txn =>
        {
            var node = await txn.Db.Nodes
                .SingleOrDefaultAsync(n => n.Id == nodeId.Value && n.MountId == txn.MountId && n.DeletedAt == null, ct)
                .ConfigureAwait(false)
                ?? throw ApiException.NotFound();
            if (node.Kind != NodeKind.File)
            {
                throw ApiException.Invalid("Only files can be uploaded to.");
            }

            var existing = await txn.Db.UploadSessions.SingleOrDefaultAsync(s => s.Id == request.UploadSessionId.Value, ct).ConfigureAwait(false);
            if (existing is not null)
            {
                return await ReplayAsync(txn, existing, nodeId.Value, request, device, chunks, ct).ConfigureAwait(false);
            }

            var lease = await txn.Db.Leases.AsTracking().SingleOrDefaultAsync(l => l.NodeId == node.Id, ct).ConfigureAwait(false);
            if (lease is null || lease.DeviceId != device || lease.ExpiresAt <= txn.Now)
            {
                throw new ApiException(ErrorCodes.LeaseNotHeld, "This device does not hold the lease.");
            }

            if (node.CurrentVersionId is null && node.CreatedByDeviceId is { } maker && maker != device)
            {
                // As the batch declare: a file with no version is the maker's to upload, even to a device that was given
                // its lease before makers were recorded.
                throw new ApiException(ErrorCodes.PendingUpload, "Another device has an upload pending for this file.");
            }

            if (node.CurrentVersionNumber != request.BaseVersion)
            {
                throw new ApiException(ErrorCodes.VersionConflict, "The file changed since its base version.");
            }

            if ((await MisSizedChunksAsync(txn.Db, txn.MountId, chunks, ct).ConfigureAwait(false)).Count > 0)
            {
                throw ApiException.Invalid("A chunk is listed at a size that differs from the one the mount stores.");
            }

            // A new intent from the holder replaces any earlier one it never finished.
            await txn.Db.UploadSessions
                .Where(s => s.NodeId == node.Id && s.State == UploadState.Open)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.State, UploadState.Aborted), ct)
                .ConfigureAwait(false);

            var expires = txn.Now.AddHours(DriveLimits.IntentExpiryHours);
            var session = new UploadSession
            {
                Id = request.UploadSessionId.Value,
                NodeId = node.Id,
                MountId = txn.MountId,
                DeviceId = device,
                BaseVersion = request.BaseVersion,
                Sha256 = request.Hash.Hex,
                Size = request.Size,
                State = UploadState.Open,
                CreatedAt = txn.Now,
                ExpiresAt = expires,
                ChunkCount = chunks.Count,
                LeaseGeneration = node.LeaseGeneration,
            };
            txn.Db.UploadSessions.Add(session);
            await txn.Db.SaveChangesAsync(ct).ConfigureAwait(false);

            if (chunks.Count > 0)
            {
                var json = JsonSerializer.Serialize(chunks.Select((c, i) => new { o = i, h = c.Hash.Hex, s = c.Size }));
                await txn.Db.Database.ExecuteSqlAsync($"""
                    INSERT INTO UploadSessionChunks (SessionId, Ordinal, Sha256, Size)
                    SELECT {session.Id}, j.Ordinal, j.Sha256, j.Size
                    FROM OPENJSON({json}) WITH (Ordinal int '$.o', Sha256 char(64) '$.h', Size int '$.s') AS j
                    """, ct).ConfigureAwait(false);
            }

            lease.State = LeaseState.Declared;
            lease.UploadSessionId = session.Id;
            lease.ExpiresAt = expires;

            var missing = await MissingAsync(txn.Db, session.Id, txn.MountId, ct).ConfigureAwait(false);
            return new DeclareIntentResponse(UploadSessionId.From(session.Id), expires, missing);
        }, ct).ConfigureAwait(false);

        return TypedResults.Ok(response);
    }

    /// <summary>
    /// Repeating an intent returns the session it created. The repeat must be the same request: same file, base
    /// version, hash, size and the same ordered chunk manifest. Anything else with this id is a conflict, worded the
    /// same whether the id is in use here or in a mount the caller cannot see.
    /// </summary>
    private static async Task<DeclareIntentResponse> ReplayAsync(
        MountTxn txn,
        UploadSession existing,
        Guid nodeId,
        DeclareIntentRequest request,
        Guid device,
        IReadOnlyList<ChunkRef> chunks,
        CancellationToken ct)
    {
        var stored = await txn.Db.UploadSessionChunks
            .Where(c => c.SessionId == existing.Id)
            .OrderBy(c => c.Ordinal)
            .Select(c => new { c.Sha256, c.Size })
            .ToListAsync(ct)
            .ConfigureAwait(false);
        var same = existing.NodeId == nodeId
            && existing.MountId == txn.MountId
            && existing.DeviceId == device
            && existing.Sha256 == request.Hash.Hex
            && existing.Size == request.Size
            && existing.BaseVersion == request.BaseVersion
            && ManifestEquals(stored.Select(c => (c.Sha256, c.Size)).ToList(), chunks);
        if (!same)
        {
            throw new ApiException(ErrorCodes.AlreadyExists, IdInUse);
        }

        var id = UploadSessionId.From(existing.Id);
        switch (existing.State)
        {
            case UploadState.Open when existing.ExpiresAt > txn.Now:
                return new DeclareIntentResponse(
                    id,
                    existing.ExpiresAt,
                    await MissingAsync(txn.Db, existing.Id, txn.MountId, ct).ConfigureAwait(false));
            case UploadState.Committed:
                return new DeclareIntentResponse(id, existing.ExpiresAt, []);
            default:
                throw new ApiException(ErrorCodes.UploadExpired, "The upload session is no longer open.");
        }
    }

    /// <summary>The answer for a client-minted id that is already taken by something else.</summary>
    internal const string IdInUse = "An upload with this id already exists.";

    internal static bool ManifestEquals(IReadOnlyList<(string Hash, int Size)> stored, IReadOnlyList<ChunkRef> requested)
    {
        if (stored.Count != requested.Count)
        {
            return false;
        }

        for (var i = 0; i < stored.Count; i++)
        {
            if (stored[i].Size != requested[i].Size || !string.Equals(stored[i].Hash, requested[i].Hash.Hex, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    private sealed class MisSizedRow
    {
        public string Hash { get; set; } = string.Empty;

        public int Size { get; set; }
    }

    /// <summary>
    /// The (hash, size) pairs of a manifest that the mount already stores at a different size. The pair is kept
    /// whole, so one file's wrong length for a shared chunk cannot reject another file that declares the right one.
    /// </summary>
    internal static async Task<HashSet<(string Hash, int Size)>> MisSizedChunksAsync(
        DriveDbContext db, Guid mountId, IEnumerable<ChunkRef> chunks, CancellationToken ct)
    {
        var distinct = chunks.Where(c => c is not null).DistinctBy(c => (c.Hash, c.Size)).ToList();
        if (distinct.Count == 0)
        {
            return [];
        }

        var json = JsonSerializer.Serialize(distinct.Select(c => new { h = c.Hash.Hex, z = c.Size }));
        var rows = await db.Database.SqlQuery<MisSizedRow>($"""
            SELECT DISTINCT j.h AS Hash, j.z AS Size
            FROM Chunks c
            JOIN OPENJSON({json}) WITH (h char(64) '$.h', z int '$.z') j ON c.Sha256 = j.h
            WHERE c.MountId = {mountId} AND c.Size <> j.z
            """).ToListAsync(ct).ConfigureAwait(false);
        return rows.Select(r => (r.Hash, r.Size)).ToHashSet();
    }

    internal static IReadOnlyList<ChunkRef> ValidateIntent(DeclareIntentRequest request)
    {
        var chunks = request.Chunks ?? throw ApiException.Invalid("Chunks is required.");
        if (chunks.Count > DriveLimits.ChunkListMax)
        {
            throw ApiException.TooMany("The chunk list is too long.", DriveLimits.ChunkListMax);
        }

        if (request.Size < 0 || !request.Hash.HasValue)
        {
            throw ApiException.Invalid("The size and hash are required.");
        }

        long total = 0;
        var sizes = new Dictionary<ContentHash, int>();
        foreach (var chunk in chunks)
        {
            if (chunk is null || !chunk.Hash.HasValue || chunk.Size < 1)
            {
                throw ApiException.Invalid("Every chunk needs a hash and a positive size.");
            }

            if (chunk.Size > DriveLimits.ChunkMaxBytes)
            {
                throw ApiException.TooMany("A chunk is larger than the chunk limit.", DriveLimits.ChunkMaxBytes);
            }

            if (!sizes.TryAdd(chunk.Hash, chunk.Size) && sizes[chunk.Hash] != chunk.Size)
            {
                throw ApiException.Invalid("A chunk appears with two different sizes.");
            }

            total += chunk.Size;
        }

        if (total != request.Size)
        {
            throw ApiException.Invalid("The chunk sizes do not add up to the file size.");
        }

        // The one case the server can check without reading content: a file of one chunk is that chunk.
        if (chunks.Count == 1 && chunks[0].Hash != request.Hash)
        {
            throw ApiException.Invalid("The hash of a single-chunk file is its chunk's hash.");
        }

        if (request.Size == 0 && request.Hash.Hex != EmptyFileHash)
        {
            throw ApiException.Invalid("The hash is not the hash of an empty file.");
        }

        return chunks;
    }

    private static async Task<IResult> GetAsync(
        UploadSessionId uploadSessionId,
        ClaimsPrincipal principal,
        MountAccess access,
        DriveDbContext db,
        TimeProvider clock,
        CancellationToken ct)
    {
        var caller = Caller.From(principal);
        var (session, _) = await access.RequireUploadAsync(caller, uploadSessionId.Value, MountRole.Writer, ct).ConfigureAwait(false);

        var state = EffectiveState(session, clock.GetUtcNow());
        var missing = state == UploadState.Open
            ? await MissingAsync(db, session.Id, session.MountId, ct).ConfigureAwait(false)
            : [];
        var committed = session.CommittedVersionId is { } vid
            ? await db.FileVersions.SingleOrDefaultAsync(v => v.Id == vid, ct).ConfigureAwait(false)
            : null;

        return TypedResults.Ok(new UploadStatus(
            uploadSessionId,
            NodeId.From(session.NodeId),
            state,
            session.ExpiresAt,
            missing,
            committed?.ToInfo()));
    }

    private static async Task<IResult> UploadChunksAsync(
        UploadSessionId uploadSessionId,
        HttpRequest http,
        ClaimsPrincipal principal,
        MountAccess access,
        DriveDbContext db,
        IChunkStore store,
        TimeProvider clock,
        ILoggerFactory loggers,
        CancellationToken ct)
    {
        var caller = Caller.From(principal);
        var (session, _) = await access.RequireUploadAsync(caller, uploadSessionId.Value, MountRole.Writer, ct).ConfigureAwait(false);

        var now = clock.GetUtcNow();
        if (EffectiveState(session, now) != UploadState.Open)
        {
            throw new ApiException(ErrorCodes.UploadExpired, "The upload session is no longer open.");
        }

        // The whole pack is read and checked before anything is stored, so a bad pack leaves no trace.
        var entries = await ReadPackAsync(http, ct).ConfigureAwait(false);

        var hashes = entries.Select(e => e.Hash.Hex).ToList();
        var listed = await db.UploadSessionChunks
            .Where(c => c.SessionId == session.Id && hashes.Contains(c.Sha256))
            .Select(c => new { c.Sha256, c.Size })
            .Distinct()
            .ToDictionaryAsync(c => c.Sha256, c => c.Size, ct)
            .ConfigureAwait(false);

        foreach (var entry in entries)
        {
            if (!listed.TryGetValue(entry.Hash.Hex, out var size) || size != entry.Payload.Length)
            {
                throw ApiException.Invalid("The pack carries a chunk this upload did not list.");
            }
        }

        var (stored, already) = await StoreEntriesAsync(db, store, session.MountId, entries, now, ct, loggers.CreateLogger("Drive.Api.Chunks")).ConfigureAwait(false);

        // Progress keeps the intent, and the lease it holds, alive. The session and the lease it is bound to move in one
        // transaction, only while the session is still open and live and never backwards, so a pack that straddles
        // expiry cannot extend a lease whose session the sweep has already expired.
        var expires = now.AddHours(DriveLimits.IntentExpiryHours);
        await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
            await db.Database.ExecuteSqlAsync($"""
                UPDATE UploadSessions SET ExpiresAt = {expires}
                WHERE Id = {session.Id} AND State = {(int)UploadState.Open} AND ExpiresAt > {now} AND ExpiresAt < {expires}
                """, ct).ConfigureAwait(false);
            await db.Database.ExecuteSqlAsync($"""
                UPDATE l SET ExpiresAt = s.ExpiresAt
                FROM Leases l JOIN UploadSessions s ON s.Id = l.UploadSessionId
                WHERE s.Id = {session.Id} AND s.State = {(int)UploadState.Open} AND s.ExpiresAt > {now} AND l.ExpiresAt < s.ExpiresAt
                """, ct).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
        }).ConfigureAwait(false);

        var missing = await MissingAsync(db, session.Id, session.MountId, ct).ConfigureAwait(false);
        return TypedResults.Ok(new ChunkUploadResponse(stored, already, missing));
    }

    /// <summary>
    /// Writes each chunk the mount does not have yet and reports what was stored and what was already there. All the
    /// blobs go first, a few at a time; only when every put has succeeded are the rows inserted, in one statement.
    /// A failed pack therefore leaves blobs without rows, which a retry overwrites and the sweep tolerates, and never
    /// a row without its blob. Two uploads racing for one chunk both end with it present; only one counts it stored.
    /// </summary>
    internal static async Task<(List<ContentHash> Stored, List<ContentHash> Already)> StoreEntriesAsync(
        DriveDbContext db,
        IChunkStore store,
        Guid mountId,
        IReadOnlyList<ChunkPackEntry> entries,
        DateTimeOffset now,
        CancellationToken ct,
        ILogger? log = null)
    {
        var hashes = entries.Select(e => e.Hash.Hex).ToList();
        var present = (await db.Chunks
            .Where(c => c.MountId == mountId && hashes.Contains(c.Sha256))
            .Select(c => c.Sha256)
            .ToListAsync(ct)
            .ConfigureAwait(false)).ToHashSet(StringComparer.Ordinal);

        var already = entries.Where(e => present.Contains(e.Hash.Hex)).Select(e => e.Hash).ToList();
        var missing = entries.Where(e => !present.Contains(e.Hash.Hex)).ToList();
        if (missing.Count == 0)
        {
            return ([], already);
        }

        var blobTime = Stopwatch.StartNew();
        await Parallel.ForEachAsync(
            missing,
            new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = ct },
            async (entry, token) => await store.PutAsync(mountId, entry.Hash, entry.Payload, token).ConfigureAwait(false)).ConfigureAwait(false);
        var blobMs = blobTime.ElapsedMilliseconds;

        var rowTime = Stopwatch.StartNew();
        var inserted = await InsertChunkRowsAsync(db, mountId, missing, now, ct).ConfigureAwait(false);
        log?.LogDebug(
            "Stored {Count} chunk(s) for mount {MountId}: blobs {BlobMs} ms, rows {RowMs} ms",
            missing.Count,
            mountId,
            blobMs,
            rowTime.ElapsedMilliseconds);

        var stored = new List<ContentHash>();
        foreach (var entry in missing)
        {
            (inserted.Contains(entry.Hash.Hex) ? stored : already).Add(entry.Hash);
        }

        return (stored, already);
    }

    /// <summary>Inserts the rows that are not there yet and returns the hashes this call inserted, in key order so racing packs lock in one order.</summary>
    private static async Task<HashSet<string>> InsertChunkRowsAsync(
        DriveDbContext db, Guid mountId, IReadOnlyList<ChunkPackEntry> entries, DateTimeOffset now, CancellationToken ct)
    {
        var json = JsonSerializer.Serialize(entries.Select(e => new { h = e.Hash.Hex, z = e.Payload.Length }));
        await db.Database.OpenConnectionAsync(ct).ConfigureAwait(false);
        try
        {
            await using var command = db.Database.GetDbConnection().CreateCommand();
            command.CommandText = """
                INSERT INTO Chunks (MountId, Sha256, Size, CreatedAt)
                OUTPUT inserted.Sha256
                SELECT @mount, j.h, j.z, @now
                FROM OPENJSON(@json) WITH (h char(64) '$.h', z int '$.z') AS j
                WHERE NOT EXISTS (
                    SELECT 1 FROM Chunks WITH (UPDLOCK, HOLDLOCK) WHERE MountId = @mount AND Sha256 = j.h)
                ORDER BY j.h
                """;
            AddParameter(command, "@mount", mountId, System.Data.DbType.Guid);
            AddParameter(command, "@now", now, System.Data.DbType.DateTimeOffset);
            AddParameter(command, "@json", json, System.Data.DbType.String);
            var inserted = new HashSet<string>(StringComparer.Ordinal);
            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                inserted.Add(reader.GetString(0));
            }

            return inserted;
        }
        finally
        {
            await db.Database.CloseConnectionAsync().ConfigureAwait(false);
        }
    }

    private static void AddParameter(System.Data.Common.DbCommand command, string name, object value, System.Data.DbType type)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.DbType = type;
        parameter.Value = value;
        command.Parameters.Add(parameter);
    }

    /// <summary>Reads a whole chunk pack from the request, enforcing the type and the 8 MiB cap, before anything is stored.</summary>
    internal static async Task<List<ChunkPackEntry>> ReadPackAsync(HttpRequest http, CancellationToken ct)
    {
        if (http.ContentLength > DriveLimits.RequestMaxBytes)
        {
            throw ApiException.TooMany("The request body is larger than the request limit.", DriveLimits.RequestMaxBytes);
        }

        if (http.ContentType is null || !http.ContentType.StartsWith(DriveMediaTypes.ChunkPack, StringComparison.OrdinalIgnoreCase))
        {
            throw ApiException.Invalid("The body must be a chunk pack.");
        }

        var entries = new List<ChunkPackEntry>();
        await foreach (var entry in ChunkPackReader.ReadAsync(new LimitedStream(http.Body, DriveLimits.RequestMaxBytes), ct).ConfigureAwait(false))
        {
            entries.Add(entry);
        }

        return entries;
    }

    private static async Task<IResult> CommitAsync(
        UploadSessionId uploadSessionId,
        ClaimsPrincipal principal,
        MountAccess access,
        MountWork work,
        IOptions<DriveOptions> options,
        CancellationToken ct)
    {
        var caller = Caller.From(principal);
        var (visible, _) = await access.RequireUploadAsync(caller, uploadSessionId.Value, MountRole.Writer, ct).ConfigureAwait(false);

        // Chunk hashes were verified when each chunk arrived, so the commit does not read content back:
        // doing that for a multi-GB file on every small edit would undo what delta sync saves.
        var result = await work.RunAsync(visible.MountId, caller, MountRole.Writer, async txn =>
        {
            var session = await txn.Db.UploadSessions.AsTracking()
                .SingleOrDefaultAsync(s => s.Id == uploadSessionId.Value, ct)
                .ConfigureAwait(false)
                ?? throw ApiException.NotFound();

            if (session.State == UploadState.Committed)
            {
                var done = await txn.Db.FileVersions.SingleOrDefaultAsync(v => v.Id == session.CommittedVersionId, ct).ConfigureAwait(false);
                var doneNode = await txn.Db.Nodes.SingleOrDefaultAsync(n => n.Id == session.NodeId, ct).ConfigureAwait(false);
                return done is null || doneNode is null
                    ? throw new ApiException(ErrorCodes.UploadExpired, "The upload session is no longer open.")
                    : new CommitUploadResponse(doneNode.ToInfo(done), done.ToInfo());
            }

            if (session.State != UploadState.Open || session.ExpiresAt <= txn.Now)
            {
                throw new ApiException(ErrorCodes.UploadExpired, "The upload session is no longer open.");
            }

            var node = await txn.Db.Nodes.AsTracking()
                .SingleOrDefaultAsync(n => n.Id == session.NodeId && n.DeletedAt == null, ct)
                .ConfigureAwait(false)
                ?? throw ApiException.NotFound();
            var lease = await txn.Db.Leases.AsTracking().SingleOrDefaultAsync(l => l.NodeId == node.Id, ct).ConfigureAwait(false);
            if (lease is null || lease.DeviceId != session.DeviceId || lease.UploadSessionId != session.Id)
            {
                throw new ApiException(ErrorCodes.LeaseNotHeld, "This device does not hold the lease.");
            }

            if (node.CurrentVersionNumber != session.BaseVersion)
            {
                throw new ApiException(ErrorCodes.VersionConflict, "The file changed since its base version.");
            }

            var missing = await MissingAsync(txn.Db, session.Id, txn.MountId, ct).ConfigureAwait(false);
            if (missing.Count > 0)
            {
                throw new ApiException(ErrorCodes.ChunksMissing, "Some chunks have not been uploaded.") { MissingChunks = missing };
            }

            // A chunk stored earlier may have been listed here at a size it does not have; such a version could
            // never be assembled, so it is refused before it can become current.
            if (await txn.Db.UploadSessionChunks
                .AnyAsync(u => u.SessionId == session.Id
                    && txn.Db.Chunks.Any(c => c.MountId == txn.MountId && c.Sha256 == u.Sha256 && c.Size != u.Size), ct)
                .ConfigureAwait(false))
            {
                throw ApiException.Invalid("A chunk is listed at a size that differs from the one the mount stores.");
            }

            var version = new FileVersion
            {
                Id = Guid.CreateVersion7(),
                NodeId = node.Id,
                MountId = txn.MountId,
                Number = session.BaseVersion + 1,
                Sha256 = session.Sha256,
                Size = session.Size,
                DeviceId = session.DeviceId,
                CreatedAt = txn.Now,
            };
            txn.Db.FileVersions.Add(version);
            await txn.Db.SaveChangesAsync(ct).ConfigureAwait(false);

            await txn.Db.Database.ExecuteSqlAsync($"""
                INSERT INTO VersionChunks (VersionId, Ordinal, ChunkId)
                SELECT {version.Id}, usc.Ordinal, c.Id
                FROM UploadSessionChunks usc
                JOIN Chunks c ON c.MountId = {txn.MountId} AND c.Sha256 = usc.Sha256
                WHERE usc.SessionId = {session.Id}
                """, ct).ConfigureAwait(false);

            node.CurrentVersionId = version.Id;
            node.CurrentVersionNumber = version.Number;
            node.UpdatedAt = txn.Now;
            session.State = UploadState.Committed;
            session.CommittedVersionId = version.Id;
            lease.State = LeaseState.Held;
            lease.UploadSessionId = null;
            lease.ExpiresAt = txn.Now.AddHours(options.Value.LeaseHours);
            txn.Append(new ChangeSpec(ChangeKind.VersionCommitted, session.DeviceId, node.Id, Version: version));

            return new CommitUploadResponse(node.ToInfo(version), version.ToInfo());
        }, ct).ConfigureAwait(false);

        return TypedResults.Ok(result);
    }

    private static async Task<IResult> AbortAsync(
        UploadSessionId uploadSessionId,
        ClaimsPrincipal principal,
        MountAccess access,
        MountWork work,
        IOptions<DriveOptions> options,
        CancellationToken ct)
    {
        var caller = Caller.From(principal);
        var (visible, _) = await access.RequireUploadAsync(caller, uploadSessionId.Value, MountRole.Writer, ct).ConfigureAwait(false);

        await work.RunAsync(visible.MountId, caller, MountRole.Writer, async txn =>
        {
            var session = await txn.Db.UploadSessions.AsTracking()
                .SingleOrDefaultAsync(s => s.Id == uploadSessionId.Value, ct)
                .ConfigureAwait(false);
            if (session is not { State: UploadState.Open })
            {
                return false;
            }

            session.State = UploadState.Aborted;
            var lease = await txn.Db.Leases.AsTracking()
                .SingleOrDefaultAsync(l => l.UploadSessionId == session.Id, ct)
                .ConfigureAwait(false);
            if (lease is not null)
            {
                lease.State = LeaseState.Held;
                lease.UploadSessionId = null;
                lease.ExpiresAt = txn.Now.AddHours(options.Value.LeaseHours);
            }

            return true;
        }, ct).ConfigureAwait(false);

        return TypedResults.NoContent();
    }

    /// <summary>The distinct chunks of a session that the mount has no row for, in file order.</summary>
    public static async Task<IReadOnlyList<ContentHash>> MissingAsync(
        DriveDbContext db,
        Guid sessionId,
        Guid mountId,
        CancellationToken ct)
    {
        var rows = await db.UploadSessionChunks
            .Where(c => c.SessionId == sessionId && !db.Chunks.Any(k => k.MountId == mountId && k.Sha256 == c.Sha256))
            .GroupBy(c => c.Sha256)
            .Select(g => new { Hash = g.Key, First = g.Min(x => x.Ordinal) })
            .OrderBy(x => x.First)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        return rows.Select(r => ContentHash.FromHex(r.Hash)).ToList();
    }

    private static UploadState EffectiveState(UploadSession session, DateTimeOffset now) =>
        session.State == UploadState.Open && session.ExpiresAt <= now ? UploadState.Expired : session.State;
}
