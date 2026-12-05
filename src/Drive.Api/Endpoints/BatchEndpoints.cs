using System.Security.Claims;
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

/// <summary>
/// The batch routes: many nodes, uploads and commits per request, one mount-lock acquisition each. They apply the
/// rules of the single-item routes item by item, from data loaded once, and report a refused item in its own
/// result instead of failing the call.
/// </summary>
public static class BatchEndpoints
{
    public static void MapBatches(this IEndpointRouteBuilder app)
    {
        app.MapPost(Routes.MountNodesBatchTemplate, CreateNodesAsync);
        app.MapPost(Routes.MountIntentsBatchTemplate, DeclareIntentsAsync);
        app.MapPut(Routes.MountChunksTemplate, UploadChunksAsync);
        app.MapPost(Routes.MountCommitBatchTemplate, CommitAsync);
    }

    private sealed class NameRow
    {
        public Guid ParentId { get; set; }

        public string Name { get; set; } = string.Empty;
    }

    private static string ErrorOf(ApiException ex) => ex.Code;

    /// <summary>Names that already exist among the live children of the given parents, from one query.</summary>
    private static async Task<HashSet<(Guid Parent, string Name)>> TakenNamesAsync(
        DriveDbContext db, Guid mountId, IEnumerable<(Guid Parent, string Name)> pairs, CancellationToken ct)
    {
        var distinct = pairs.Distinct().ToList();
        if (distinct.Count == 0)
        {
            return [];
        }

        var json = JsonSerializer.Serialize(distinct.Select(p => new { p = p.Parent, n = p.Name }));
        var rows = await db.Database.SqlQuery<NameRow>($"""
            SELECT n.ParentId AS ParentId, n.NameKey AS Name
            FROM Nodes n
            JOIN OPENJSON({json}) WITH (p uniqueidentifier '$.p', n nvarchar(510) '$.n') j
              ON n.ParentId = j.p AND n.NameKey = j.n COLLATE Latin1_General_100_BIN2
            WHERE n.MountId = {mountId} AND n.DeletedAt IS NULL
            """).ToListAsync(ct).ConfigureAwait(false);
        return rows.Select(r => (r.ParentId, r.Name)).ToHashSet();
    }

    private sealed record KnownNode(Guid Id, Guid MountId, bool Deleted, NodeKind Kind, Guid? ParentId, string Name, Guid? CurrentVersionId);

    private static async Task<Dictionary<Guid, KnownNode>> KnownNodesAsync(DriveDbContext db, IReadOnlyCollection<Guid> ids, CancellationToken ct)
    {
        var list = ids.Distinct().ToList();
        return (await db.Nodes
            .Where(n => list.Contains(n.Id))
            .Select(n => new KnownNode(n.Id, n.MountId, n.DeletedAt != null, n.Kind, n.ParentId, n.Name, n.CurrentVersionId))
            .ToListAsync(ct)
            .ConfigureAwait(false)).ToDictionary(n => n.Id);
    }

    // ---- nodes ----

    private sealed record PreparedNode(CreateNodeRequest Item, string? Name, string? Key, string? Error);

    private static PreparedNode PrepareNode(CreateNodeRequest item)
    {
        try
        {
            var name = NodeNames.Validate(item.Name);
            if (!Enum.IsDefined(item.Kind))
            {
                throw ApiException.Invalid("The kind is not valid.");
            }

            return new PreparedNode(item, name, NodeNames.Key(name), null);
        }
        catch (ApiException ex)
        {
            return new PreparedNode(item, null, null, ErrorOf(ex));
        }
    }

    private static async Task<IResult> CreateNodesAsync(
        MountId mountId,
        BatchCreateNodesRequest request,
        ClaimsPrincipal principal,
        MountAccess access,
        MountWork work,
        CancellationToken ct)
    {
        var caller = Caller.From(principal);
        await access.RequireMountAsync(caller, mountId.Value, MountRole.Writer, ct).ConfigureAwait(false);
        var items = RequireItems(request.Items);
        if (items.Count > DriveLimits.BatchNodesMax)
        {
            throw ApiException.TooMany("Too many nodes in one batch.", DriveLimits.BatchNodesMax);
        }

        // Name checks and folding need no database, so they run before the mount lock is taken.
        var prepared = items.Select(i => PrepareNode(i)).ToList();

        var device = caller.Device;
        var results = await work.RunAsync(mountId.Value, caller, MountRole.Writer, async txn =>
        {
            var db = txn.Db;
            var known = await KnownNodesAsync(db, items.Select(i => i.Id.Value).ToList(), ct).ConfigureAwait(false);
            var parentIds = items.Select(i => i.ParentId.Value).Distinct().ToList();
            var parents = await db.Nodes
                .Where(n => parentIds.Contains(n.Id) && n.MountId == txn.MountId && n.DeletedAt == null)
                .Select(n => new { n.Id, n.Kind })
                .ToDictionaryAsync(n => n.Id, n => n.Kind, ct)
                .ConfigureAwait(false);
            var taken = await TakenNamesAsync(
                db, txn.MountId, prepared.Where(p => p.Key is not null).Select(p => (p.Item.ParentId.Value, p.Key!)), ct).ConfigureAwait(false);
            var versionIds = known.Values.Where(k => k.CurrentVersionId != null).Select(k => k.CurrentVersionId!.Value).ToList();
            var versions = await db.FileVersions
                .Where(v => versionIds.Contains(v.Id))
                .ToDictionaryAsync(v => v.Id, ct)
                .ConfigureAwait(false);

            var created = new Dictionary<Guid, Node>();
            var output = new List<BatchCreateNodeItem>(items.Count);
            foreach (var plan in prepared)
            {
                output.Add(Apply(plan));
            }

            return output;

            BatchCreateNodeItem Apply(PreparedNode plan)
            {
                var item = plan.Item;
                var id = item.Id.Value;
                if (plan.Error is { } refused)
                {
                    return new BatchCreateNodeItem(item.Id, null, refused);
                }

                var name = plan.Name!;

                NodeKind? parentKind = created.TryGetValue(item.ParentId.Value, out var inBatch)
                    ? inBatch.Kind
                    : parents.TryGetValue(item.ParentId.Value, out var loaded) ? loaded : null;
                if (parentKind is null)
                {
                    return new BatchCreateNodeItem(item.Id, null, ErrorCodes.NotFound);
                }

                if (parentKind != NodeKind.Folder)
                {
                    return new BatchCreateNodeItem(item.Id, null, ErrorCodes.InvalidRequest);
                }

                if (created.TryGetValue(id, out var again))
                {
                    return again.ParentId == item.ParentId.Value && again.Name == name && again.Kind == item.Kind
                        ? new BatchCreateNodeItem(item.Id, again.ToInfo(null), null)
                        : new BatchCreateNodeItem(item.Id, null, ErrorCodes.AlreadyExists);
                }

                if (known.TryGetValue(id, out var existing))
                {
                    var same = existing.MountId == txn.MountId && !existing.Deleted && existing.ParentId == item.ParentId.Value
                        && existing.Name == name && existing.Kind == item.Kind;
                    if (!same)
                    {
                        return new BatchCreateNodeItem(item.Id, null, ErrorCodes.AlreadyExists);
                    }

                    var version = existing.CurrentVersionId is { } vid && versions.TryGetValue(vid, out var v) ? v : null;
                    return new BatchCreateNodeItem(
                        item.Id,
                        new NodeInfo(item.Id, MountId.From(txn.MountId), item.ParentId, name, item.Kind, version?.ToInfo(), txn.Now),
                        null);
                }

                if (!taken.Add((item.ParentId.Value, plan.Key!)))
                {
                    return new BatchCreateNodeItem(item.Id, null, ErrorCodes.NameConflict);
                }

                var node = new Node
                {
                    Id = id,
                    MountId = txn.MountId,
                    ParentId = item.ParentId.Value,
                    Name = name,
                    NameKey = plan.Key!,
                    Kind = item.Kind,
                    CreatedAt = txn.Now,
                    CreatedByDeviceId = device,
                    UpdatedAt = txn.Now,
                };
                db.Nodes.Add(node);
                created[id] = node;
                txn.Append(new ChangeSpec(ChangeKind.NodeCreated, device, id, item.ParentId.Value, name, item.Kind));
                return new BatchCreateNodeItem(item.Id, node.ToInfo(null), null);
            }
        }, ct).ConfigureAwait(false);

        return TypedResults.Ok(new BatchCreateNodesResponse(results));
    }

    /// <summary>
    /// A null entry has no id to hang a per-item error on, so it is refused for the whole request, before any item is looked at.
    /// Everything with an id is isolated item by item from there on.
    /// </summary>
    private static IReadOnlyList<T> RequireItems<T>(IReadOnlyList<T>? items)
        where T : class
    {
        var list = items ?? throw ApiException.Invalid("Items is required.");
        return list.Any(i => i is null) ? throw ApiException.Invalid("Items must not contain null entries.") : list;
    }

    // ---- uploads ----

    private sealed record Accepted(BatchIntentItem Item, UploadSession Session, IReadOnlyList<ChunkRef> Chunks);

    /// <summary>What can be decided about an item without touching the database, worked out before the mount lock is taken.</summary>
    internal sealed record PreparedIntent(
        BatchIntentItem Item,
        IReadOnlyList<ChunkRef>? Chunks,
        string? Error,
        string? CreateName,
        string? CreateKey,
        string? CreateError);

    private static PreparedIntent Prepare(BatchIntentItem item)
    {
        IReadOnlyList<ChunkRef>? chunks = null;
        string? error = null;
        try
        {
            chunks = UploadEndpoints.ValidateIntent(
                new DeclareIntentRequest(item.UploadSessionId, item.BaseVersion, item.Hash, item.Size, item.Chunks));
        }
        catch (ApiException ex)
        {
            error = ErrorOf(ex);
        }

        if (item.Create is not { } create)
        {
            return new PreparedIntent(item, chunks, error, null, null, null);
        }

        try
        {
            var name = NodeNames.Validate(create.Name);
            return new PreparedIntent(item, chunks, error, name, NodeNames.Key(name), null);
        }
        catch (ApiException ex)
        {
            return new PreparedIntent(item, chunks, error, null, null, ErrorOf(ex));
        }
    }

    /// <summary>
    /// The stored sessions whose manifest rows are worth reading: those that could be a replay of an item in this batch.
    /// A session qualifies only if it is this device's, in this mount, for the item's file, with the item's own id and as
    /// many chunks as the item lists. Anything else cannot match item by item, so its manifest is never loaded; and because
    /// each candidate's stored count equals an incoming item's count, the references read are bounded by the references in
    /// the request, which are capped by <see cref="DriveLimits.BatchChunkRefsMax"/>.
    /// </summary>
    internal static List<Guid> ReplayCandidates(IEnumerable<UploadSession> stored, IReadOnlyList<PreparedIntent> prepared, Guid mountId, Guid device)
    {
        var wanted = prepared
            .Where(p => p.Error is null && p.Chunks is not null)
            .ToLookup(p => p.Item.UploadSessionId.Value);
        return stored
            .Where(s => s.MountId == mountId && s.DeviceId == device
                && wanted[s.Id].Any(p => p.Item.NodeId.Value == s.NodeId && p.Chunks!.Count == s.ChunkCount))
            .Select(s => s.Id)
            .ToList();
    }

    private sealed class ChunkProblemRow
    {
        public Guid SessionId { get; set; }

        public string Sha256 { get; set; } = string.Empty;

        public int First { get; set; }

        public bool Missing { get; set; }

        public bool Mismatch { get; set; }
    }

    private static async Task<IResult> DeclareIntentsAsync(
        MountId mountId,
        BatchDeclareIntentsRequest request,
        ClaimsPrincipal principal,
        MountAccess access,
        MountWork work,
        LeaseService leases,
        CancellationToken ct)
    {
        var caller = Caller.From(principal);
        await access.RequireMountAsync(caller, mountId.Value, MountRole.Writer, ct).ConfigureAwait(false);
        var items = RequireItems(request.Items);
        if (items.Count > DriveLimits.BatchIntentsMax)
        {
            throw ApiException.TooMany("Too many uploads in one batch.", DriveLimits.BatchIntentsMax);
        }

        long refs = 0;
        foreach (var item in items)
        {
            refs += item?.Chunks?.Count ?? 0;
            if (refs > DriveLimits.BatchChunkRefsMax)
            {
                throw ApiException.TooMany("Too many chunks in one batch.", DriveLimits.BatchChunkRefsMax);
            }
        }

        // Validation and name folding are pure work; they are done before the mount lock is taken, not under it.
        var prepared = items.Select(i => Prepare(i)).ToList();

        var device = caller.Device;
        var response = await work.RunAsync(mountId.Value, caller, MountRole.Writer, async txn =>
        {
            var db = txn.Db;
            var nodeIds = items.Select(i => i.NodeId.Value).Distinct().ToList();
            var sessionIds = items.Select(i => i.UploadSessionId.Value).Distinct().ToList();

            var known = await KnownNodesAsync(db, nodeIds, ct).ConfigureAwait(false);
            var set = await leases.LoadAsync(txn, nodeIds, ct).ConfigureAwait(false);
            var existing = (await db.UploadSessions.Where(s => sessionIds.Contains(s.Id)).ToListAsync(ct).ConfigureAwait(false))
                .ToDictionary(s => s.Id);

            var candidates = ReplayCandidates(existing.Values, prepared, txn.MountId, device);
            var manifests = candidates.Count == 0
                ? new Dictionary<Guid, List<(string Hash, int Size)>>()
                : (await db.UploadSessionChunks
                    .Where(c => candidates.Contains(c.SessionId))
                    .OrderBy(c => c.SessionId).ThenBy(c => c.Ordinal)
                    .Select(c => new { c.SessionId, c.Sha256, c.Size })
                    .ToListAsync(ct)
                    .ConfigureAwait(false))
                    .GroupBy(c => c.SessionId)
                    .ToDictionary(g => g.Key, g => g.Select(c => (c.Sha256, c.Size)).ToList());
            var misSized = await UploadEndpoints.MisSizedChunksAsync(
                db, txn.MountId, prepared.Where(p => p.Error is null).SelectMany(p => p.Chunks!), ct).ConfigureAwait(false);
            var newSessionIds = new HashSet<Guid>();

            var creates = prepared.Where(p => p.Item.Create is not null && p.CreateKey is not null && !set.Nodes.ContainsKey(p.Item.NodeId.Value)).ToList();
            var parentIds = creates.Select(p => p.Item.Create!.ParentId.Value).Distinct().ToList();
            Dictionary<Guid, NodeKind> parents = parentIds.Count == 0
                ? []
                : await db.Nodes
                    .Where(n => parentIds.Contains(n.Id) && n.MountId == txn.MountId && n.DeletedAt == null)
                    .Select(n => new { n.Id, n.Kind })
                    .ToDictionaryAsync(n => n.Id, n => n.Kind, ct)
                    .ConfigureAwait(false);
            var taken = await TakenNamesAsync(
                db, txn.MountId, creates.Select(p => (p.Item.Create!.ParentId.Value, p.CreateKey!)), ct).ConfigureAwait(false);

            var created = new Dictionary<Guid, Node>();
            var usedNodes = new HashSet<Guid>();
            var accepted = new List<Accepted>();
            var replayedOpen = new List<Guid>();
            var results = new List<BatchIntentResult>(items.Count);

            foreach (var plan in prepared)
            {
                results.Add(await ApplyAsync(plan).ConfigureAwait(false));
            }

            async Task<BatchIntentResult> ApplyAsync(PreparedIntent plan)
            {
                var item = plan.Item;
                BatchIntentResult Fail(string code) => new(item.UploadSessionId, item.NodeId, null, null, code);

                if (plan.Error is { } invalid)
                {
                    return Fail(invalid);
                }

                var chunks = plan.Chunks!;
                if (chunks.Any(c => misSized.Contains((c.Hash.Hex, c.Size))))
                {
                    return Fail(ErrorCodes.InvalidRequest);
                }

                var nodeId = item.NodeId.Value;

                if (existing.TryGetValue(item.UploadSessionId.Value, out var session))
                {
                    // An upload with no chunks has no manifest rows; a missing manifest is an empty one.
                    var stored = manifests.TryGetValue(session.Id, out var rows) ? rows : [];
                    var same = session.NodeId == nodeId && session.MountId == txn.MountId && session.DeviceId == device
                        && session.Sha256 == item.Hash.Hex && session.Size == item.Size && session.BaseVersion == item.BaseVersion
                        && UploadEndpoints.ManifestEquals(stored, chunks);
                    if (!same)
                    {
                        return Fail(ErrorCodes.AlreadyExists);
                    }

                    if (session.State == UploadState.Open && session.ExpiresAt > txn.Now)
                    {
                        replayedOpen.Add(session.Id);

                        // The answer is the one the declaration first gave: who held the lease, and which generation of it this is.
                        var version = set.Nodes.TryGetValue(nodeId, out var n) && n.CurrentVersionId is { } vid && set.Versions.TryGetValue(vid, out var v)
                            ? v.ToInfo()
                            : null;
                        var held = new LeaseInfo(
                            NodeId.From(nodeId),
                            DeviceId.From(session.DeviceId),
                            LeaseState.Declared,
                            session.ExpiresAt,
                            version,
                            session.PreviousHolderId is { } previous ? DeviceId.From(previous) : null,
                            session.LeaseGeneration);
                        return new BatchIntentResult(item.UploadSessionId, item.NodeId, session.ExpiresAt, held, null);
                    }

                    return session.State == UploadState.Committed
                        ? new BatchIntentResult(item.UploadSessionId, item.NodeId, session.ExpiresAt, null, null)
                        : Fail(ErrorCodes.UploadExpired);
                }

                // The same file, or the same new session id, twice in one batch: the second item is refused.
                if (usedNodes.Contains(nodeId) || newSessionIds.Contains(item.UploadSessionId.Value))
                {
                    return Fail(ErrorCodes.InvalidRequest);
                }

                if (!set.Nodes.ContainsKey(nodeId))
                {
                    if (item.Create is not { } create)
                    {
                        return Fail(ErrorCodes.NotFound);
                    }

                    if (known.ContainsKey(nodeId) || created.ContainsKey(nodeId))
                    {
                        return Fail(ErrorCodes.AlreadyExists);
                    }

                    if (item.BaseVersion != 0)
                    {
                        return Fail(ErrorCodes.VersionConflict);
                    }

                    if (plan.CreateError is { } nameError)
                    {
                        return Fail(nameError);
                    }

                    NodeKind? parentKind = created.TryGetValue(create.ParentId.Value, out var inBatch)
                        ? inBatch.Kind
                        : parents.TryGetValue(create.ParentId.Value, out var loaded) ? loaded : null;
                    if (parentKind is null)
                    {
                        return Fail(ErrorCodes.NotFound);
                    }

                    if (parentKind != NodeKind.Folder)
                    {
                        return Fail(ErrorCodes.InvalidRequest);
                    }

                    if (!taken.Add((create.ParentId.Value, plan.CreateKey!)))
                    {
                        return Fail(ErrorCodes.NameConflict);
                    }

                    var node = new Node
                    {
                        Id = nodeId,
                        MountId = txn.MountId,
                        ParentId = create.ParentId.Value,
                        Name = plan.CreateName!,
                        NameKey = plan.CreateKey!,
                        Kind = NodeKind.File,
                        CreatedAt = txn.Now,
                        CreatedByDeviceId = device,
                        UpdatedAt = txn.Now,
                    };
                    db.Nodes.Add(node);
                    created[nodeId] = node;
                    set.Nodes[nodeId] = new NodeLite(nodeId, NodeKind.File, null, 0, 0, device);
                    txn.Append(new ChangeSpec(ChangeKind.NodeCreated, device, nodeId, create.ParentId.Value, plan.CreateName!, NodeKind.File));
                }

                // Nothing may change before an item is known to be acceptable: a refused item must not move the
                // lease, tell its holder it lost it, or touch the feed.
                if (set.Nodes[nodeId].CurrentVersionNumber != item.BaseVersion)
                {
                    return Fail(ErrorCodes.VersionConflict);
                }

                var outcome = leases.GrantOne(txn, set, nodeId, device, declaring: true);
                if (outcome.ErrorCode is { } leaseError)
                {
                    return Fail(leaseError);
                }

                var granted = outcome.Lease!;
                var expires = txn.Now.AddHours(DriveLimits.IntentExpiryHours);
                var fresh = new UploadSession
                {
                    Id = item.UploadSessionId.Value,
                    NodeId = nodeId,
                    MountId = txn.MountId,
                    DeviceId = device,
                    BaseVersion = item.BaseVersion,
                    Sha256 = item.Hash.Hex,
                    Size = item.Size,
                    State = UploadState.Open,
                    CreatedAt = txn.Now,
                    ExpiresAt = expires,
                    ChunkCount = chunks.Count,
                    PreviousHolderId = granted.PreviousHolder?.Value,
                    LeaseGeneration = granted.Generation,
                };
                db.UploadSessions.Add(fresh);
                var lease = set.Leases[nodeId];
                lease.State = LeaseState.Declared;
                lease.UploadSessionId = fresh.Id;
                lease.ExpiresAt = expires;
                usedNodes.Add(nodeId);
                newSessionIds.Add(item.UploadSessionId.Value);
                accepted.Add(new Accepted(item, fresh, chunks));
                return new BatchIntentResult(
                    item.UploadSessionId, item.NodeId, expires, granted with { State = LeaseState.Declared, ExpiresAt = expires }, null);
            }

            if (accepted.Count > 0)
            {
                // A new intent from the holder replaces any earlier one it never finished, for every file at once.
                var nodesJson = JsonSerializer.Serialize(accepted.Select(a => a.Session.NodeId));
                await db.Database.ExecuteSqlAsync($"""
                    UPDATE UploadSessions SET State = {(int)UploadState.Aborted}
                    WHERE State = {(int)UploadState.Open}
                      AND NodeId IN (SELECT CONVERT(uniqueidentifier, [value]) FROM OPENJSON({nodesJson}))
                    """, ct).ConfigureAwait(false);
            }

            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            await leases.FlushAsync(txn, set, ct).ConfigureAwait(false);

            var rows = accepted.SelectMany(a => a.Chunks.Select((c, i) => new { s = a.Session.Id, o = i, h = c.Hash.Hex, z = c.Size })).ToList();
            if (rows.Count > 0)
            {
                var chunksJson = JsonSerializer.Serialize(rows);
                await db.Database.ExecuteSqlAsync($"""
                    INSERT INTO UploadSessionChunks (SessionId, Ordinal, Sha256, Size)
                    SELECT j.s, j.o, j.h, j.z
                    FROM OPENJSON({chunksJson}) WITH (s uniqueidentifier '$.s', o int '$.o', h char(64) '$.h', z int '$.z') AS j
                    """, ct).ConfigureAwait(false);
            }

            var open = accepted.Select(a => a.Session.Id).Concat(replayedOpen).ToList();
            var missing = new List<ContentHash>();
            if (open.Count > 0)
            {
                var idsJson = JsonSerializer.Serialize(open);
                var hashes = await db.Database.SqlQuery<string>($"""
                    SELECT usc.Sha256 AS Value
                    FROM UploadSessionChunks usc
                    WHERE usc.SessionId IN (SELECT CONVERT(uniqueidentifier, [value]) FROM OPENJSON({idsJson}))
                      AND NOT EXISTS (SELECT 1 FROM Chunks c WHERE c.MountId = {txn.MountId} AND c.Sha256 = usc.Sha256)
                    GROUP BY usc.Sha256
                    """).ToListAsync(ct).ConfigureAwait(false);
                missing = hashes.Select(ContentHash.FromHex).ToList();
            }

            return new BatchDeclareIntentsResponse(results, missing);
        }, ct).ConfigureAwait(false);

        return TypedResults.Ok(response);
    }

    private static async Task<IResult> UploadChunksAsync(
        MountId mountId,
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
        await access.RequireMountAsync(caller, mountId.Value, MountRole.Writer, ct).ConfigureAwait(false);
        var device = caller.Device;

        // Read and verified in full before anything is stored, so a bad pack leaves no trace.
        var entries = await UploadEndpoints.ReadPackAsync(http, ct).ConfigureAwait(false);
        var now = clock.GetUtcNow();
        var hashes = entries.Select(e => e.Hash.Hex).ToList();

        // Only chunks an open upload of this device, in this mount, still expects: the route cannot be used to
        // put unreferenced data into storage.
        var listed = await db.UploadSessionChunks
            .Where(c => hashes.Contains(c.Sha256))
            .Join(
                db.UploadSessions.Where(s => s.MountId == mountId.Value && s.DeviceId == device && s.State == UploadState.Open && s.ExpiresAt > now),
                c => c.SessionId,
                s => s.Id,
                (c, s) => new { c.Sha256, c.Size, SessionId = s.Id })
            .ToListAsync(ct)
            .ConfigureAwait(false);
        var sizes = listed.GroupBy(c => c.Sha256).ToDictionary(g => g.Key, g => g.Select(c => c.Size).ToHashSet());
        var named = System.Text.Json.JsonSerializer.Serialize(listed.Select(c => c.SessionId).Distinct());
        foreach (var entry in entries)
        {
            if (!sizes.TryGetValue(entry.Hash.Hex, out var allowed) || !allowed.Contains(entry.Payload.Length))
            {
                throw ApiException.Invalid("The pack carries a chunk no open upload of this device lists.");
            }
        }

        var (stored, already) = await UploadEndpoints.StoreEntriesAsync(db, store, mountId.Value, entries, now, ct, loggers.CreateLogger("Drive.Api.Chunks")).ConfigureAwait(false);

        // A pack is progress for the uploads it carries chunks of, and for no others: an intent the daemon abandoned must
        // still lapse while it keeps syncing other files. Only a session whose own lease still points at it is extended
        // (a lease another device took, or that was released, is not), the session and its lease move in one
        // transaction, only while the session is open and live, and never backwards, so two packs finishing out of order
        // cannot shorten what the later one set.
        var expires = now.AddHours(DriveLimits.IntentExpiryHours);
        await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
            await db.Database.ExecuteSqlAsync($"""
                UPDATE s SET ExpiresAt = {expires}
                FROM UploadSessions s
                WHERE s.MountId = {mountId.Value} AND s.DeviceId = {device} AND s.State = {(int)UploadState.Open}
                  AND s.ExpiresAt > {now} AND s.ExpiresAt < {expires}
                  AND s.Id IN (SELECT CONVERT(uniqueidentifier, [value]) FROM OPENJSON({named}))
                  AND EXISTS (SELECT 1 FROM Leases l WHERE l.NodeId = s.NodeId AND l.UploadSessionId = s.Id AND l.DeviceId = {device})
                """, ct).ConfigureAwait(false);
            await db.Database.ExecuteSqlAsync($"""
                UPDATE l SET ExpiresAt = s.ExpiresAt
                FROM UploadSessions s
                JOIN Leases l ON l.NodeId = s.NodeId AND l.UploadSessionId = s.Id AND l.DeviceId = {device}
                WHERE s.MountId = {mountId.Value} AND s.DeviceId = {device} AND s.State = {(int)UploadState.Open}
                  AND s.ExpiresAt > {now} AND l.ExpiresAt < s.ExpiresAt
                  AND s.Id IN (SELECT CONVERT(uniqueidentifier, [value]) FROM OPENJSON({named}))
                """, ct).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
        }).ConfigureAwait(false);

        return TypedResults.Ok(new MountChunkUploadResponse(stored, already));
    }

    // ---- commits ----

    private static async Task<IResult> CommitAsync(
        MountId mountId,
        BatchCommitRequest request,
        ClaimsPrincipal principal,
        MountAccess access,
        MountWork work,
        IOptions<DriveOptions> options,
        CancellationToken ct)
    {
        var caller = Caller.From(principal);
        await access.RequireMountAsync(caller, mountId.Value, MountRole.Writer, ct).ConfigureAwait(false);
        var ids = request.UploadSessionIds ?? throw ApiException.Invalid("UploadSessionIds is required.");
        if (ids.Count > DriveLimits.BatchCommitMax)
        {
            throw ApiException.TooMany("Too many sessions in one batch.", DriveLimits.BatchCommitMax);
        }

        var device = caller.Device;
        var items = await work.RunAsync(mountId.Value, caller, MountRole.Writer, async txn =>
        {
            var db = txn.Db;
            var sessionIds = ids.Select(i => i.Value).Distinct().ToList();
            var sessions = (await db.UploadSessions.AsTracking()
                .Where(s => sessionIds.Contains(s.Id) && s.MountId == txn.MountId && s.DeviceId == device)
                .ToListAsync(ct).ConfigureAwait(false)).ToDictionary(s => s.Id);

            var nodeIds = sessions.Values.Select(s => s.NodeId).Distinct().ToList();
            var nodes = (await db.Nodes.AsTracking()
                .Where(n => nodeIds.Contains(n.Id) && n.MountId == txn.MountId && n.DeletedAt == null)
                .ToListAsync(ct).ConfigureAwait(false)).ToDictionary(n => n.Id);
            var leases = (await db.Leases.AsTracking().Where(l => nodeIds.Contains(l.NodeId)).ToListAsync(ct).ConfigureAwait(false))
                .ToDictionary(l => l.NodeId);

            var committedIds = sessions.Values.Where(s => s.State == UploadState.Committed && s.CommittedVersionId != null)
                .Select(s => s.CommittedVersionId!.Value).ToList();
            var committedVersions = (await db.FileVersions.Where(v => committedIds.Contains(v.Id)).ToListAsync(ct).ConfigureAwait(false))
                .ToDictionary(v => v.Id);

            // A commit reads each stored manifest once. The stored reference count bounds how much one call may touch,
            // in request order; what does not fit is told to come again in a later batch.
            long budget = DriveLimits.BatchChunkRefsMax;
            var deferred = new HashSet<Guid>();
            var openIds = new List<Guid>();
            foreach (var id in sessionIds)
            {
                if (sessions.TryGetValue(id, out var open) && open.State == UploadState.Open)
                {
                    if (open.ChunkCount > budget)
                    {
                        deferred.Add(id);
                        continue;
                    }

                    budget -= open.ChunkCount;
                    openIds.Add(id);
                }
            }

            // Presence and size are decided by one pass over the staged manifest rows joined to the mount's chunks.
            var problems = new Dictionary<Guid, (List<ContentHash> Missing, bool Mismatch)>();
            if (openIds.Count > 0)
            {
                var openJson = JsonSerializer.Serialize(openIds);
                var rows = await db.Database.SqlQuery<ChunkProblemRow>($"""
                    SELECT usc.SessionId AS SessionId, usc.Sha256 AS Sha256, MIN(usc.Ordinal) AS First,
                           CAST(MAX(CASE WHEN c.Id IS NULL THEN 1 ELSE 0 END) AS bit) AS Missing,
                           CAST(MAX(CASE WHEN c.Id IS NOT NULL AND c.Size <> usc.Size THEN 1 ELSE 0 END) AS bit) AS Mismatch
                    FROM UploadSessionChunks usc
                    LEFT JOIN Chunks c ON c.MountId = {txn.MountId} AND c.Sha256 = usc.Sha256
                    WHERE usc.SessionId IN (SELECT CONVERT(uniqueidentifier, [value]) FROM OPENJSON({openJson}))
                    GROUP BY usc.SessionId, usc.Sha256
                    HAVING MAX(CASE WHEN c.Id IS NULL THEN 1 ELSE 0 END) = 1
                        OR MAX(CASE WHEN c.Id IS NOT NULL AND c.Size <> usc.Size THEN 1 ELSE 0 END) = 1
                    """).ToListAsync(ct).ConfigureAwait(false);
                foreach (var g in rows.GroupBy(r => r.SessionId))
                {
                    problems[g.Key] = (
                        g.Where(r => r.Missing).OrderBy(r => r.First).Select(r => ContentHash.FromHex(r.Sha256)).ToList(),
                        g.Any(r => r.Mismatch));
                }
            }

            var committed = new List<(UploadSession Session, Node Node, FileVersion Version, Lease Lease)>();
            var outcome = new Dictionary<Guid, BatchCommitItem>();
            foreach (var id in sessionIds)
            {
                var uploadId = UploadSessionId.From(id);
                BatchCommitItem Fail(string code, IReadOnlyList<ContentHash>? missing = null) => new(uploadId, null, code, missing);

                if (!sessions.TryGetValue(id, out var session))
                {
                    outcome[id] = Fail(ErrorCodes.NotFound);
                    continue;
                }

                if (session.State == UploadState.Committed)
                {
                    outcome[id] = session.CommittedVersionId is { } vid && committedVersions.TryGetValue(vid, out var done)
                        && nodes.TryGetValue(session.NodeId, out var doneNode)
                            ? new BatchCommitItem(uploadId, new CommitUploadResponse(doneNode.ToInfo(done), done.ToInfo()), null, null)
                            : Fail(ErrorCodes.UploadExpired);
                    continue;
                }

                if (session.State != UploadState.Open || session.ExpiresAt <= txn.Now)
                {
                    outcome[id] = Fail(ErrorCodes.UploadExpired);
                    continue;
                }

                if (deferred.Contains(id))
                {
                    outcome[id] = Fail(ErrorCodes.LimitExceeded);
                    continue;
                }

                if (!nodes.TryGetValue(session.NodeId, out var node))
                {
                    outcome[id] = Fail(ErrorCodes.NotFound);
                    continue;
                }

                if (!leases.TryGetValue(node.Id, out var lease) || lease.DeviceId != session.DeviceId || lease.UploadSessionId != session.Id)
                {
                    outcome[id] = Fail(ErrorCodes.LeaseNotHeld);
                    continue;
                }

                if (node.CurrentVersionNumber != session.BaseVersion)
                {
                    outcome[id] = Fail(ErrorCodes.VersionConflict);
                    continue;
                }

                if (problems.TryGetValue(id, out var found))
                {
                    outcome[id] = found.Missing.Count > 0 ? Fail(ErrorCodes.ChunksMissing, found.Missing) : Fail(ErrorCodes.InvalidRequest);
                    continue;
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
                db.FileVersions.Add(version);

                // In memory now, so a second session for the same file in this batch sees the first one's result.
                node.CurrentVersionNumber = version.Number;
                node.CurrentVersionId = version.Id;
                committed.Add((session, node, version, lease));
                outcome[id] = new BatchCommitItem(uploadId, new CommitUploadResponse(node.ToInfo(version), version.ToInfo()), null, null);
            }

            if (committed.Count > 0)
            {
                // Versions first: the chunk links and the nodes' current-version keys point at them.
                await db.SaveChangesAsync(ct).ConfigureAwait(false);

                var pairs = JsonSerializer.Serialize(committed.Select(c => new { s = c.Session.Id, v = c.Version.Id }));
                await db.Database.ExecuteSqlAsync($"""
                    INSERT INTO VersionChunks (VersionId, Ordinal, ChunkId)
                    SELECT j.v, usc.Ordinal, c.Id
                    FROM OPENJSON({pairs}) WITH (s uniqueidentifier '$.s', v uniqueidentifier '$.v') AS j
                    JOIN UploadSessionChunks usc ON usc.SessionId = j.s
                    JOIN Chunks c ON c.MountId = {txn.MountId} AND c.Sha256 = usc.Sha256
                    """, ct).ConfigureAwait(false);

                foreach (var (session, node, version, lease) in committed)
                {
                    node.UpdatedAt = txn.Now;
                    session.State = UploadState.Committed;
                    session.CommittedVersionId = version.Id;
                    if (request.ReleaseLeases)
                    {
                        db.Leases.Remove(lease);
                    }
                    else
                    {
                        lease.State = LeaseState.Held;
                        lease.UploadSessionId = null;
                        lease.ExpiresAt = txn.Now.AddHours(options.Value.LeaseHours);
                    }

                    txn.Append(new ChangeSpec(ChangeKind.VersionCommitted, session.DeviceId, node.Id, Version: version));
                }
            }

            return ids.Select(i => outcome[i.Value]).ToList();
        }, ct).ConfigureAwait(false);

        return TypedResults.Ok(new BatchCommitResponse(items));
    }
}
