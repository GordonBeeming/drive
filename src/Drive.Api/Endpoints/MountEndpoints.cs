using System.Security.Claims;
using Drive.Api.Data;
using Drive.Api.Infrastructure;
using Drive.Contracts;
using Drive.Contracts.Errors;
using Drive.Contracts.Mounts;
using Drive.Contracts.Nodes;
using Drive.Contracts.Sync;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace Drive.Api.Endpoints;

public static class MountEndpoints
{
    public static void MapMounts(this IEndpointRouteBuilder app)
    {
        app.MapPost(Routes.Mounts, CreateAsync);
        app.MapGet(Routes.Mounts, ListAsync);
        app.MapGet(Routes.MountTemplate, GetAsync);
        app.MapGet(Routes.MountMembersTemplate, ListMembersAsync);
        app.MapPost(Routes.MountMembersTemplate, ShareAsync);
        app.MapDelete(Routes.MountMemberTemplate, RemoveMemberAsync);
    }

    private static async Task<IResult> CreateAsync(
        CreateMountRequest request,
        ClaimsPrincipal principal,
        DriveDbContext db,
        TimeProvider clock,
        CancellationToken ct)
    {
        var caller = Caller.From(principal);
        var name = NodeNames.ValidateMountName(request.Name);
        var id = request.Id.Value;

        var existing = await db.Mounts.SingleOrDefaultAsync(m => m.Id == id, ct).ConfigureAwait(false);
        if (existing is not null)
        {
            // Repeating the create returns the mount; an id that is someone else's looks like a conflict, nothing more.
            var role = await db.MountMembers
                .Where(m => m.MountId == id && m.UserId == caller.UserId && m.Role == MountRole.Owner)
                .AnyAsync(ct)
                .ConfigureAwait(false);
            return role && existing.Name == name
                ? TypedResults.Ok(existing.ToInfo(MountRole.Owner))
                : throw new ApiException(ErrorCodes.AlreadyExists, "A mount with this id already exists.");
        }

        var now = clock.GetUtcNow();
        var rootId = Guid.CreateVersion7();
        var mount = new Mount
        {
            Id = id,
            Name = name,
            RootNodeId = rootId,
            CreatedByUserId = caller.UserId,
            CreatedAt = now,
        };

        // The mount, its root folder and its first member are one unit; none is visible without the others.
        var strategy = db.Database.CreateExecutionStrategy();
        try
        {
            await strategy.ExecuteAsync(async () =>
            {
                db.ChangeTracker.Clear();
                await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
                db.Mounts.Add(mount);
                await db.SaveChangesAsync(ct).ConfigureAwait(false);
                db.Nodes.Add(new Node
                {
                    Id = rootId,
                    MountId = id,
                    ParentId = null,
                    Name = "/",
                    Kind = NodeKind.Folder,
                    CreatedAt = now,
                    UpdatedAt = now,
                });
                db.MountMembers.Add(new MountMember { MountId = id, UserId = caller.UserId, Role = MountRole.Owner, CreatedAt = now });
                db.MembershipAudits.Add(new MembershipAudit
                {
                    MountId = id,
                    ActorUserId = caller.UserId,
                    TargetUserId = caller.UserId,
                    Action = "added",
                    NewRole = MountRole.Owner,
                    At = now,
                });
                await db.SaveChangesAsync(ct).ConfigureAwait(false);
                await tx.CommitAsync(ct).ConfigureAwait(false);
            }).ConfigureAwait(false);
        }
        catch (DbUpdateException)
        {
            // Two creates with one id raced; the loser is told what a late repeat would be told.
            throw new ApiException(ErrorCodes.AlreadyExists, "A mount with this id already exists.");
        }

        return Results.Json(mount.ToInfo(MountRole.Owner), statusCode: StatusCodes.Status201Created);
    }

    private static async Task<IResult> ListAsync(ClaimsPrincipal principal, DriveDbContext db, CancellationToken ct)
    {
        var caller = Caller.From(principal);
        var rows = await db.MountMembers
            .Where(m => m.UserId == caller.UserId)
            .Join(db.Mounts, m => m.MountId, mount => mount.Id, (m, mount) => new { Mount = mount, m.Role })
            .OrderBy(x => x.Mount.CreatedAt)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        return TypedResults.Ok(new MountList(rows.Select(r => r.Mount.ToInfo(r.Role)).ToList()));
    }

    private static async Task<IResult> GetAsync(MountId mountId, ClaimsPrincipal principal, MountAccess access, DriveDbContext db, CancellationToken ct)
    {
        var caller = Caller.From(principal);
        var role = await access.RequireMountAsync(caller, mountId.Value, MountRole.Reader, ct).ConfigureAwait(false);
        var mount = await db.Mounts.SingleAsync(m => m.Id == mountId.Value, ct).ConfigureAwait(false);
        return TypedResults.Ok(mount.ToInfo(role));
    }

    private static async Task<IResult> ListMembersAsync(MountId mountId, ClaimsPrincipal principal, MountAccess access, DriveDbContext db, CancellationToken ct)
    {
        var caller = Caller.From(principal);
        await access.RequireMountAsync(caller, mountId.Value, MountRole.Reader, ct).ConfigureAwait(false);
        var rows = await db.MountMembers
            .Where(m => m.MountId == mountId.Value)
            .Join(db.Users, m => m.UserId, u => u.Id, (m, u) => new { m.UserId, u.Email, m.Role })
            .OrderBy(x => x.Email)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        return TypedResults.Ok(new MemberList(rows.Select(r => new MemberInfo(UserId.From(r.UserId), r.Email ?? string.Empty, r.Role)).ToList()));
    }

    private static async Task<IResult> ShareAsync(
        MountId mountId,
        ShareMountRequest request,
        ClaimsPrincipal principal,
        MountAccess access,
        MountWork work,
        UserManager<AppUser> users,
        CancellationToken ct)
    {
        var caller = Caller.From(principal);
        await access.RequireMountAsync(caller, mountId.Value, MountRole.Owner, ct).ConfigureAwait(false);

        if (!Enum.IsDefined(request.Role))
        {
            throw ApiException.Invalid("The role is not valid.");
        }

        var target = await users.FindByEmailAsync(request.Email ?? string.Empty).ConfigureAwait(false)
            ?? throw ApiException.NotFound();

        var member = await work.RunAsync(mountId.Value, async txn =>
        {
            var row = await txn.Db.MountMembers.AsTracking()
                .SingleOrDefaultAsync(m => m.MountId == txn.MountId && m.UserId == target.Id, ct)
                .ConfigureAwait(false);

            if (row is not null && row.Role == request.Role)
            {
                return new MemberInfo(UserId.From(target.Id), target.Email ?? string.Empty, row.Role);
            }

            if (row is { Role: MountRole.Owner } && row.UserId == caller.UserId)
            {
                await EnsureAnotherOwnerAsync(txn, row.UserId, ct).ConfigureAwait(false);
            }

            var old = row?.Role;
            if (row is null)
            {
                txn.Db.MountMembers.Add(new MountMember
                {
                    MountId = txn.MountId,
                    UserId = target.Id,
                    Role = request.Role,
                    CreatedAt = txn.Now,
                });
            }
            else
            {
                row.Role = request.Role;
            }

            txn.Db.MembershipAudits.Add(new MembershipAudit
            {
                MountId = txn.MountId,
                ActorUserId = caller.UserId,
                TargetUserId = target.Id,
                Action = old is null ? "added" : "role_changed",
                OldRole = old,
                NewRole = request.Role,
                At = txn.Now,
            });
            txn.Append(new ChangeSpec(ChangeKind.MembershipChanged, caller.Device));
            return new MemberInfo(UserId.From(target.Id), target.Email ?? string.Empty, request.Role);
        }, ct).ConfigureAwait(false);

        return TypedResults.Ok(member);
    }

    private static async Task<IResult> RemoveMemberAsync(
        MountId mountId,
        UserId userId,
        ClaimsPrincipal principal,
        MountAccess access,
        MountWork work,
        CancellationToken ct)
    {
        var caller = Caller.From(principal);
        await access.RequireMountAsync(caller, mountId.Value, MountRole.Owner, ct).ConfigureAwait(false);

        await work.RunAsync(mountId.Value, async txn =>
        {
            var row = await txn.Db.MountMembers.AsTracking()
                .SingleOrDefaultAsync(m => m.MountId == txn.MountId && m.UserId == userId.Value, ct)
                .ConfigureAwait(false);
            if (row is null)
            {
                return false;
            }

            if (row.Role == MountRole.Owner)
            {
                await EnsureAnotherOwnerAsync(txn, row.UserId, ct).ConfigureAwait(false);
            }

            txn.Db.MountMembers.Remove(row);
            txn.Db.MembershipAudits.Add(new MembershipAudit
            {
                MountId = txn.MountId,
                ActorUserId = caller.UserId,
                TargetUserId = row.UserId,
                Action = "removed",
                OldRole = row.Role,
                At = txn.Now,
            });
            txn.Append(new ChangeSpec(ChangeKind.MembershipChanged, caller.Device));

            // A removed member's devices must not keep leases that block everyone else.
            var deviceIds = txn.Db.Devices.Where(d => d.UserId == row.UserId).Select(d => d.Id);
            await txn.Db.Leases
                .Where(l => l.MountId == txn.MountId && deviceIds.Contains(l.DeviceId))
                .ExecuteDeleteAsync(ct)
                .ConfigureAwait(false);
            return true;
        }, ct).ConfigureAwait(false);

        return TypedResults.NoContent();
    }

    private static async Task EnsureAnotherOwnerAsync(MountTxn txn, Guid leaving, CancellationToken ct)
    {
        var others = await txn.Db.MountMembers
            .Where(m => m.MountId == txn.MountId && m.Role == MountRole.Owner && m.UserId != leaving)
            .AnyAsync(ct)
            .ConfigureAwait(false);
        if (!others)
        {
            throw ApiException.Invalid("A mount keeps at least one owner.");
        }
    }
}
