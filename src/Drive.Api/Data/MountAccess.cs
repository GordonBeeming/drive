using Drive.Api.Infrastructure;
using Drive.Contracts.Errors;
using Drive.Contracts.Mounts;
using Microsoft.EntityFrameworkCore;

namespace Drive.Api.Data;

/// <summary>
/// The one place an id from a caller becomes a record: it resolves node, version or upload to its
/// mount and the caller's membership of it in a single query. Anything the caller is not a member of
/// is <c>not_found</c>, the same answer as for an id that does not exist. Only after visibility is
/// established does a too-low role become <c>insufficient_role</c>.
/// </summary>
public sealed class MountAccess(DriveDbContext db)
{
    public DriveDbContext Db => db;

    public async Task<MountRole> RequireMountAsync(Caller caller, Guid mountId, MountRole minimum, CancellationToken ct)
    {
        var role = await db.MountMembers
            .Where(m => m.MountId == mountId && m.UserId == caller.UserId)
            .Select(m => (MountRole?)m.Role)
            .SingleOrDefaultAsync(ct)
            .ConfigureAwait(false);

        return Check(role, minimum);
    }

    /// <summary>Resolves a live node. <paramref name="track"/> returns it ready to modify.</summary>
    public async Task<(Node Node, MountRole Role)> RequireNodeAsync(
        Caller caller,
        Guid nodeId,
        MountRole minimum,
        CancellationToken ct,
        bool allowDeleted = false,
        bool track = false)
    {
        var nodes = track ? db.Nodes.AsTracking() : db.Nodes.AsNoTracking();
        var found = await nodes
            .Where(n => n.Id == nodeId)
            .Join(
                db.MountMembers.Where(m => m.UserId == caller.UserId),
                n => n.MountId,
                m => m.MountId,
                (n, m) => new { Node = n, m.Role })
            .SingleOrDefaultAsync(ct)
            .ConfigureAwait(false);

        if (found is null || (found.Node.DeletedAt is not null && !allowDeleted))
        {
            throw ApiException.NotFound();
        }

        return (found.Node, Check(found.Role, minimum));
    }

    public async Task<(FileVersion Version, MountRole Role)> RequireVersionAsync(
        Caller caller,
        Guid versionId,
        MountRole minimum,
        CancellationToken ct)
    {
        var found = await db.FileVersions
            .Where(v => v.Id == versionId)
            .Join(db.Nodes.Where(n => n.DeletedAt == null), v => v.NodeId, n => n.Id, (v, _) => v)
            .Join(
                db.MountMembers.Where(m => m.UserId == caller.UserId),
                v => v.MountId,
                m => m.MountId,
                (v, m) => new { Version = v, m.Role })
            .SingleOrDefaultAsync(ct)
            .ConfigureAwait(false);

        return found is null ? throw ApiException.NotFound() : (found.Version, Check(found.Role, minimum));
    }

    /// <summary>
    /// An upload session is visible only to the device that opened it, as well as to a member of its
    /// mount: another device of the same user has no business in it.
    /// </summary>
    public async Task<(UploadSession Session, MountRole Role)> RequireUploadAsync(
        Caller caller,
        Guid sessionId,
        MountRole minimum,
        CancellationToken ct,
        bool track = false)
    {
        var sessions = track ? db.UploadSessions.AsTracking() : db.UploadSessions.AsNoTracking();
        var found = await sessions
            .Where(s => s.Id == sessionId)
            .Join(
                db.MountMembers.Where(m => m.UserId == caller.UserId),
                s => s.MountId,
                m => m.MountId,
                (s, m) => new { Session = s, m.Role })
            .SingleOrDefaultAsync(ct)
            .ConfigureAwait(false);

        if (found is null || found.Session.DeviceId != caller.Device)
        {
            throw ApiException.NotFound();
        }

        return (found.Session, Check(found.Role, minimum));
    }

    private static MountRole Check(MountRole? role, MountRole minimum)
    {
        if (role is not { } granted)
        {
            throw ApiException.NotFound();
        }

        return granted >= minimum
            ? granted
            : throw new ApiException(ErrorCodes.InsufficientRole, "Your role in this mount does not allow this.");
    }
}
