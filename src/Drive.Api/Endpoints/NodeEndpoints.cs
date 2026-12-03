using System.Buffers.Text;
using System.Security.Claims;
using System.Text;
using Drive.Api.Data;
using Drive.Api.Infrastructure;
using Drive.Contracts;
using Drive.Contracts.Errors;
using Drive.Contracts.Mounts;
using Drive.Contracts.Nodes;
using Drive.Contracts.Sync;
using Microsoft.EntityFrameworkCore;

namespace Drive.Api.Endpoints;

public static class NodeEndpoints
{
    /// <summary>Ancestor walks stop here; no real tree is this deep, so reaching it means a corrupt parent chain.</summary>
    private const int MaxDepth = 4096;

    public static void MapNodes(this IEndpointRouteBuilder app)
    {
        app.MapPost(Routes.MountNodesTemplate, CreateAsync);
        app.MapGet(Routes.NodeTemplate, GetAsync);
        app.MapGet(Routes.NodeChildrenTemplate, ListChildrenAsync);
        app.MapPatch(Routes.NodeTemplate, UpdateAsync);
        app.MapDelete(Routes.NodeTemplate, DeleteAsync);
        app.MapPost(Routes.NodeDeleteTemplate, CheckedDeleteAsync);
    }

    private static async Task<IResult> CreateAsync(
        MountId mountId,
        CreateNodeRequest request,
        ClaimsPrincipal principal,
        MountAccess access,
        MountWork work,
        CancellationToken ct)
    {
        var caller = Caller.From(principal);
        await access.RequireMountAsync(caller, mountId.Value, MountRole.Writer, ct).ConfigureAwait(false);
        var name = NodeNames.Validate(request.Name);
        if (!Enum.IsDefined(request.Kind))
        {
            throw ApiException.Invalid("The kind is not valid.");
        }

        var (node, created) = await work.RunAsync(mountId.Value, caller, MountRole.Writer, async txn =>
        {
            var parent = await txn.Db.Nodes
                .SingleOrDefaultAsync(n => n.Id == request.ParentId.Value && n.MountId == txn.MountId && n.DeletedAt == null, ct)
                .ConfigureAwait(false)
                ?? throw ApiException.NotFound();
            if (parent.Kind != NodeKind.Folder)
            {
                throw ApiException.Invalid("The parent is not a folder.");
            }

            var existing = await txn.Db.Nodes.SingleOrDefaultAsync(n => n.Id == request.Id.Value, ct).ConfigureAwait(false);
            if (existing is not null)
            {
                var same = existing.MountId == txn.MountId
                    && existing.DeletedAt is null
                    && existing.ParentId == parent.Id
                    && existing.Name == name
                    && existing.Kind == request.Kind;
                return same
                    ? (existing, false)
                    : throw new ApiException(ErrorCodes.AlreadyExists, "A node with this id already exists.");
            }

            await EnsureNameFreeAsync(txn, parent.Id, NodeNames.Key(name), null, ct).ConfigureAwait(false);

            var node = new Node
            {
                Id = request.Id.Value,
                MountId = txn.MountId,
                ParentId = parent.Id,
                Name = name,
                NameKey = NodeNames.Key(name),
                Kind = request.Kind,
                CreatedAt = txn.Now,
                UpdatedAt = txn.Now,
            };
            txn.Db.Nodes.Add(node);
            txn.Append(new ChangeSpec(ChangeKind.NodeCreated, caller.Device, node.Id, parent.Id, name, request.Kind));
            return (node, true);
        }, ct).ConfigureAwait(false);

        var info = node.ToInfo(null);
        return created
            ? Results.Json(info, statusCode: StatusCodes.Status201Created)
            : TypedResults.Ok(await WithVersionAsync(access, node, ct).ConfigureAwait(false));
    }

    private static async Task<IResult> GetAsync(NodeId nodeId, ClaimsPrincipal principal, MountAccess access, DriveDbContext db, CancellationToken ct)
    {
        var caller = Caller.From(principal);
        var (node, _) = await access.RequireNodeAsync(caller, nodeId.Value, MountRole.Reader, ct).ConfigureAwait(false);
        return TypedResults.Ok(await WithVersionAsync(db, node, ct).ConfigureAwait(false));
    }

    private static async Task<IResult> ListChildrenAsync(
        NodeId nodeId,
        string? cursor,
        int? limit,
        ClaimsPrincipal principal,
        MountAccess access,
        DriveDbContext db,
        CancellationToken ct)
    {
        var caller = Caller.From(principal);
        var (node, _) = await access.RequireNodeAsync(caller, nodeId.Value, MountRole.Reader, ct).ConfigureAwait(false);
        if (node.Kind != NodeKind.Folder)
        {
            throw ApiException.Invalid("The node is not a folder.");
        }

        var take = limit ?? DriveLimits.PageSize;
        if (take > DriveLimits.PageSize)
        {
            throw ApiException.TooMany("The page size is too large.", DriveLimits.PageSize);
        }

        if (take < 1)
        {
            throw ApiException.Invalid("The page size must be at least 1.");
        }

        var after = DecodeCursor(cursor);
        var query = db.Nodes.Where(n => n.ParentId == node.Id && n.DeletedAt == null);
        if (after is not null)
        {
            query = query.Where(n => n.Name.CompareTo(after) > 0);
        }

        var rows = await query
            .OrderBy(n => n.Name)
            .Take(take + 1)
            .Select(n => new { Node = n, Version = n.CurrentVersion })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var hasMore = rows.Count > take;
        var page = rows.Take(take).ToList();
        return TypedResults.Ok(new NodePage(
            page.Select(r => r.Node.ToInfo(r.Version)).ToList(),
            hasMore ? EncodeCursor(page[^1].Node.Name) : null));
    }

    private static async Task<IResult> UpdateAsync(
        NodeId nodeId,
        UpdateNodeRequest request,
        ClaimsPrincipal principal,
        MountAccess access,
        MountWork work,
        DriveDbContext db,
        CancellationToken ct)
    {
        var caller = Caller.From(principal);
        var (visible, _) = await access.RequireNodeAsync(caller, nodeId.Value, MountRole.Writer, ct).ConfigureAwait(false);
        if (request.Name is null && request.ParentId is null)
        {
            throw ApiException.Invalid("Set a name, a parent, or both.");
        }

        var wantedName = request.Name is null ? null : NodeNames.Validate(request.Name);

        var node = await work.RunAsync(visible.MountId, caller, MountRole.Writer, async txn =>
        {
            var current = await txn.Db.Nodes.AsTracking()
                .SingleOrDefaultAsync(n => n.Id == nodeId.Value && n.MountId == txn.MountId && n.DeletedAt == null, ct)
                .ConfigureAwait(false)
                ?? throw ApiException.NotFound();
            if (current.ParentId is null)
            {
                throw ApiException.Invalid("The root folder cannot be renamed or moved.");
            }

            var newName = wantedName ?? current.Name;
            var newParentId = request.ParentId?.Value ?? current.ParentId.Value;
            if (newName == current.Name && newParentId == current.ParentId)
            {
                return current;
            }

            if (newParentId != current.ParentId)
            {
                var parent = await txn.Db.Nodes
                    .SingleOrDefaultAsync(n => n.Id == newParentId && n.MountId == txn.MountId && n.DeletedAt == null, ct)
                    .ConfigureAwait(false)
                    ?? throw ApiException.NotFound();
                if (parent.Kind != NodeKind.Folder)
                {
                    throw ApiException.Invalid("The parent is not a folder.");
                }

                if (await IsSelfOrDescendantAsync(txn.Db, current.Id, newParentId, ct).ConfigureAwait(false))
                {
                    throw ApiException.Invalid("A folder cannot be moved into itself.");
                }
            }

            await EnsureNameFreeAsync(txn, newParentId, NodeNames.Key(newName), current.Id, ct).ConfigureAwait(false);

            current.Name = newName;
            current.NameKey = NodeNames.Key(newName);
            current.ParentId = newParentId;
            current.UpdatedAt = txn.Now;
            txn.Append(new ChangeSpec(ChangeKind.NodeUpdated, caller.Device, current.Id, newParentId, newName, current.Kind));
            return current;
        }, ct).ConfigureAwait(false);

        return TypedResults.Ok(await WithVersionAsync(db, node, ct).ConfigureAwait(false));
    }

    private static async Task<IResult> DeleteAsync(
        NodeId nodeId,
        ClaimsPrincipal principal,
        MountAccess access,
        MountWork work,
        CancellationToken ct)
    {
        var caller = Caller.From(principal);
        var (visible, _) = await access.RequireNodeAsync(caller, nodeId.Value, MountRole.Writer, ct, allowDeleted: true)
            .ConfigureAwait(false);
        if (visible.ParentId is null)
        {
            throw ApiException.Invalid("The root folder cannot be deleted.");
        }

        if (visible.DeletedAt is not null)
        {
            return TypedResults.NoContent();
        }

        await work.RunAsync(visible.MountId, caller, MountRole.Writer, async txn =>
        {
            var live = await txn.Db.Nodes
                .AnyAsync(n => n.Id == nodeId.Value && n.MountId == txn.MountId && n.DeletedAt == null, ct)
                .ConfigureAwait(false);
            if (!live)
            {
                return false;
            }

            await DeleteSubtreeAsync(txn, nodeId.Value, ct).ConfigureAwait(false);
            txn.Append(new ChangeSpec(ChangeKind.NodeDeleted, caller.Device, nodeId.Value));
            return true;
        }, ct).ConfigureAwait(false);

        return TypedResults.NoContent();
    }

    private sealed class SubtreeRow
    {
        public Guid Id { get; set; }

        public int Kind { get; set; }

        public long Version { get; set; }
    }

    private static async Task<IResult> CheckedDeleteAsync(
        NodeId nodeId,
        DeleteNodeRequest request,
        ClaimsPrincipal principal,
        MountAccess access,
        MountWork work,
        CancellationToken ct)
    {
        var caller = Caller.From(principal);
        var (visible, _) = await access.RequireNodeAsync(caller, nodeId.Value, MountRole.Writer, ct, allowDeleted: true)
            .ConfigureAwait(false);
        if (visible.ParentId is null)
        {
            throw ApiException.Invalid("The root folder cannot be deleted.");
        }

        if (visible.DeletedAt is not null)
        {
            return TypedResults.NoContent();
        }

        await work.RunAsync(visible.MountId, caller, MountRole.Writer, async txn =>
        {
            var node = await txn.Db.Nodes
                .Where(n => n.Id == nodeId.Value && n.MountId == txn.MountId && n.DeletedAt == null)
                .Select(n => new { n.Kind, n.CurrentVersionNumber })
                .SingleOrDefaultAsync(ct)
                .ConfigureAwait(false);
            if (node is null)
            {
                return false;
            }

            if (node.Kind == NodeKind.File)
            {
                var expected = request.ExpectedVersion ?? throw ApiException.Invalid("ExpectedVersion is required to delete a file.");
                if (expected != node.CurrentVersionNumber)
                {
                    throw new ApiException(ErrorCodes.VersionConflict, "The file changed since its base version.");
                }
            }
            else
            {
                var below = await SubtreeBelowAsync(txn, nodeId.Value, ct).ConfigureAwait(false);
                if (below.Count > 0 && !request.Recursive)
                {
                    throw new ApiException(ErrorCodes.NotEmpty, "The folder is not empty.");
                }

                if (request.Recursive)
                {
                    if (request.ExpectedDescendantCount is not { } count || string.IsNullOrEmpty(request.ExpectedSubtreeDigest))
                    {
                        throw ApiException.Invalid("ExpectedDescendantCount and ExpectedSubtreeDigest are required for a recursive delete.");
                    }

                    var digest = SubtreeDigest.Compute(below.Select(r => (NodeId.From(r.Id), r.Kind == (int)NodeKind.File ? r.Version : 0L)));
                    if (count != below.Count || !string.Equals(digest, request.ExpectedSubtreeDigest, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new ApiException(ErrorCodes.SubtreeChanged, "The folder's contents changed since they were last seen.");
                    }
                }
            }

            await DeleteSubtreeAsync(txn, nodeId.Value, ct).ConfigureAwait(false);
            txn.Append(new ChangeSpec(ChangeKind.NodeDeleted, caller.Device, nodeId.Value));
            return true;
        }, ct).ConfigureAwait(false);

        return TypedResults.NoContent();
    }

    /// <summary>The live nodes under a folder (not the folder), with what the caller's digest is made of.</summary>
    private static async Task<List<SubtreeRow>> SubtreeBelowAsync(MountTxn txn, Guid folderId, CancellationToken ct) =>
        await txn.Db.Database.SqlQuery<SubtreeRow>($"""
            WITH t AS (
                SELECT Id, Kind, CurrentVersionNumber FROM Nodes WHERE ParentId = {folderId} AND DeletedAt IS NULL
                UNION ALL
                SELECT n.Id, n.Kind, n.CurrentVersionNumber FROM Nodes n JOIN t ON n.ParentId = t.Id WHERE n.DeletedAt IS NULL)
            SELECT Id, Kind, CurrentVersionNumber AS Version FROM t OPTION (MAXRECURSION 0)
            """).ToListAsync(ct).ConfigureAwait(false);

    /// <summary>
    /// Marks a node and everything under it deleted and drops the leases and open uploads on them, as
    /// one set-based pass. The subtree goes through a temp table so the same id list serves every statement.
    /// </summary>
    private static async Task DeleteSubtreeAsync(MountTxn txn, Guid rootId, CancellationToken ct)
    {
        var db = txn.Db.Database;
        await db.ExecuteSqlRawAsync("IF OBJECT_ID('tempdb..#subtree') IS NOT NULL DROP TABLE #subtree", ct).ConfigureAwait(false);
        // Created with an unparameterised statement: a temp table made inside sp_executesql dies with that call.
        await db.ExecuteSqlRawAsync("CREATE TABLE #subtree (Id uniqueidentifier NOT NULL PRIMARY KEY)", ct).ConfigureAwait(false);
        await db.ExecuteSqlAsync($"""
            WITH t AS (
                SELECT Id FROM Nodes WHERE Id = {rootId} AND DeletedAt IS NULL
                UNION ALL
                SELECT n.Id FROM Nodes n JOIN t ON n.ParentId = t.Id WHERE n.DeletedAt IS NULL)
            INSERT INTO #subtree (Id) SELECT Id FROM t OPTION (MAXRECURSION 0)
            """, ct).ConfigureAwait(false);
        await db.ExecuteSqlAsync(
            $"UPDATE Nodes SET DeletedAt = {txn.Now}, UpdatedAt = {txn.Now} WHERE Id IN (SELECT Id FROM #subtree)", ct).ConfigureAwait(false);
        await db.ExecuteSqlRawAsync("DELETE FROM Leases WHERE NodeId IN (SELECT Id FROM #subtree)", ct).ConfigureAwait(false);
        await db.ExecuteSqlAsync(
            $"UPDATE UploadSessions SET State = {(int)Drive.Contracts.Sync.UploadState.Aborted} WHERE State = {(int)Drive.Contracts.Sync.UploadState.Open} AND NodeId IN (SELECT Id FROM #subtree)", ct).ConfigureAwait(false);
        await db.ExecuteSqlRawAsync("DROP TABLE #subtree", ct).ConfigureAwait(false);
    }

    private static async Task<bool> IsSelfOrDescendantAsync(DriveDbContext db, Guid ancestorId, Guid nodeId, CancellationToken ct)
    {
        Guid? current = nodeId;
        for (var depth = 0; current is { } id && depth < MaxDepth; depth++)
        {
            if (id == ancestorId)
            {
                return true;
            }

            current = await db.Nodes.Where(n => n.Id == id).Select(n => n.ParentId).SingleOrDefaultAsync(ct).ConfigureAwait(false);
        }

        return current is not null;
    }

    private static async Task EnsureNameFreeAsync(MountTxn txn, Guid parentId, string nameKey, Guid? except, CancellationToken ct)
    {
        var taken = await txn.Db.Nodes
            .AnyAsync(n => n.MountId == txn.MountId && n.ParentId == parentId && n.NameKey == nameKey && n.DeletedAt == null && n.Id != except, ct)
            .ConfigureAwait(false);
        if (taken)
        {
            throw new ApiException(ErrorCodes.NameConflict, "A node with this name already exists in the folder.");
        }
    }

    private static Task<NodeInfo> WithVersionAsync(MountAccess access, Node node, CancellationToken ct) =>
        WithVersionAsync(access.Db, node, ct);

    private static async Task<NodeInfo> WithVersionAsync(DriveDbContext db, Node node, CancellationToken ct)
    {
        var version = node.CurrentVersionId is { } id
            ? await db.FileVersions.SingleOrDefaultAsync(v => v.Id == id, ct).ConfigureAwait(false)
            : null;
        return node.ToInfo(version);
    }

    private static string EncodeCursor(string lastName) => Base64Url.EncodeToString(Encoding.UTF8.GetBytes(lastName));

    private static string? DecodeCursor(string? cursor)
    {
        if (string.IsNullOrEmpty(cursor))
        {
            return null;
        }

        try
        {
            return Encoding.UTF8.GetString(Base64Url.DecodeFromChars(cursor));
        }
        catch (FormatException)
        {
            throw ApiException.Invalid("The cursor is not valid.");
        }
    }
}
