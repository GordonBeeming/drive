using System.Security.Claims;
using Drive.Api.Data;
using Drive.Api.Infrastructure;
using Drive.Contracts;
using Drive.Contracts.Errors;
using Drive.Contracts.Mounts;
using Drive.Contracts.Sync;
using Microsoft.EntityFrameworkCore;

namespace Drive.Api.Endpoints;

public static class LeaseEndpoints
{
    public static void MapLeases(this IEndpointRouteBuilder app)
    {
        app.MapPut(Routes.NodeLeaseTemplate, RequestAsync);
        app.MapDelete(Routes.NodeLeaseTemplate, ReleaseAsync);
        app.MapPost(Routes.NodeUnlockTemplate, UnlockAsync);
        app.MapPost(Routes.MountLeasesBatchTemplate, BatchAsync);
        app.MapPost(Routes.NodeLeaseRenewTemplate, RenewOneAsync);
        app.MapPost(Routes.MountLeasesRenewTemplate, RenewBatchAsync);
    }

    private static async Task<IResult> RequestAsync(
        NodeId nodeId,
        ClaimsPrincipal principal,
        MountAccess access,
        MountWork work,
        LeaseService leases,
        CancellationToken ct)
    {
        var caller = Caller.From(principal);
        var (node, _) = await access.RequireNodeAsync(caller, nodeId.Value, MountRole.Writer, ct).ConfigureAwait(false);

        var outcomes = await work.RunAsync(
            node.MountId,
            caller,
            MountRole.Writer,
            txn => leases.GrantAsync(txn, [nodeId.Value], caller.Device, ct),
            ct).ConfigureAwait(false);

        var outcome = outcomes[0];
        return outcome.Lease is { } lease
            ? TypedResults.Ok(lease)
            : throw Refusal(outcome.ErrorCode);
    }

    private static async Task<IResult> BatchAsync(
        MountId mountId,
        BatchLeaseRequest request,
        ClaimsPrincipal principal,
        MountAccess access,
        MountWork work,
        LeaseService leases,
        CancellationToken ct)
    {
        var caller = Caller.From(principal);
        await access.RequireMountAsync(caller, mountId.Value, MountRole.Writer, ct).ConfigureAwait(false);

        var ids = request.NodeIds ?? throw ApiException.Invalid("NodeIds is required.");
        if (ids.Count > DriveLimits.LeaseBatchMax)
        {
            throw ApiException.TooMany("Too many nodes in one batch.", DriveLimits.LeaseBatchMax);
        }

        if (ids.Count == 0)
        {
            return TypedResults.Ok(new BatchLeaseResponse([]));
        }

        var guids = ids.Select(i => i.Value).ToList();
        var outcomes = await work.RunAsync(
            mountId.Value,
            caller,
            MountRole.Writer,
            txn => leases.GrantAsync(txn, guids, caller.Device, ct),
            ct).ConfigureAwait(false);

        return TypedResults.Ok(new BatchLeaseResponse(
            outcomes.Select(o => new BatchLeaseItem(NodeId.From(o.NodeId), o.Lease, o.ErrorCode)).ToList()));
    }

    private static async Task<IResult> RenewOneAsync(
        NodeId nodeId,
        RenewLeaseRequest request,
        ClaimsPrincipal principal,
        MountAccess access,
        MountWork work,
        LeaseService leases,
        CancellationToken ct)
    {
        var caller = Caller.From(principal);
        var (node, _) = await access.RequireNodeAsync(caller, nodeId.Value, MountRole.Writer, ct).ConfigureAwait(false);

        var items = await work.RunAsync(
            node.MountId,
            caller,
            MountRole.Writer,
            txn => leases.RenewAsync(txn, [(nodeId.Value, request.Generation)], caller.Device, ct),
            ct).ConfigureAwait(false);
        return TypedResults.Ok(items[0]);
    }

    private static async Task<IResult> RenewBatchAsync(
        MountId mountId,
        BatchRenewRequest request,
        ClaimsPrincipal principal,
        MountAccess access,
        MountWork work,
        LeaseService leases,
        CancellationToken ct)
    {
        var caller = Caller.From(principal);
        await access.RequireMountAsync(caller, mountId.Value, MountRole.Writer, ct).ConfigureAwait(false);

        var entries = request.Items ?? throw ApiException.Invalid("Items is required.");
        if (entries.Count > DriveLimits.LeaseBatchMax)
        {
            throw ApiException.TooMany("Too many leases in one batch.", DriveLimits.LeaseBatchMax);
        }

        if (entries.Any(e => e is null))
        {
            throw ApiException.Invalid("Items must not contain null entries.");
        }

        if (entries.Count == 0)
        {
            return TypedResults.Ok(new BatchRenewResponse([]));
        }

        var asked = entries.Select(e => (e.NodeId.Value, e.Generation)).ToList();
        var items = await work.RunAsync(
            mountId.Value,
            caller,
            MountRole.Writer,
            txn => leases.RenewAsync(txn, asked, caller.Device, ct),
            ct).ConfigureAwait(false);
        return TypedResults.Ok(new BatchRenewResponse(items));
    }

    private static async Task<IResult> ReleaseAsync(
        NodeId nodeId,
        ClaimsPrincipal principal,
        MountAccess access,
        MountWork work,
        CancellationToken ct)
    {
        var caller = Caller.From(principal);
        var (node, _) = await access.RequireNodeAsync(caller, nodeId.Value, MountRole.Reader, ct, allowDeleted: true)
            .ConfigureAwait(false);

        await work.RunAsync(node.MountId, caller, MountRole.Reader, async txn =>
        {
            var lease = await txn.Db.Leases.AsTracking()
                .SingleOrDefaultAsync(l => l.NodeId == nodeId.Value && l.DeviceId == caller.Device, ct)
                .ConfigureAwait(false);
            if (lease is null)
            {
                return false;
            }

            // Letting go of the file also lets go of an upload that was never going to commit.
            await txn.Db.UploadSessions
                .Where(s => s.NodeId == nodeId.Value && s.State == UploadState.Open)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.State, UploadState.Aborted), ct)
                .ConfigureAwait(false);
            txn.Db.Leases.Remove(lease);
            return true;
        }, ct).ConfigureAwait(false);

        return TypedResults.NoContent();
    }

    private static async Task<IResult> UnlockAsync(
        NodeId nodeId,
        ClaimsPrincipal principal,
        MountAccess access,
        MountWork work,
        CancellationToken ct)
    {
        var caller = Caller.From(principal);
        var (node, _) = await access.RequireNodeAsync(caller, nodeId.Value, MountRole.Owner, ct).ConfigureAwait(false);

        await work.RunAsync(node.MountId, caller, MountRole.Owner, async txn =>
        {
            var lease = await txn.Db.Leases.AsTracking()
                .SingleOrDefaultAsync(l => l.NodeId == nodeId.Value, ct)
                .ConfigureAwait(false);
            await txn.Db.UploadSessions
                .Where(s => s.NodeId == nodeId.Value && s.State == UploadState.Open)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.State, UploadState.Aborted), ct)
                .ConfigureAwait(false);

            if (lease is null)
            {
                return false;
            }

            txn.Db.Leases.Remove(lease);
            var generation = await txn.Db.Nodes.Where(n => n.Id == nodeId.Value).Select(n => n.LeaseGeneration).SingleAsync(ct).ConfigureAwait(false);
            txn.Append(new ChangeSpec(ChangeKind.LeaseRevoked, caller.Device, nodeId.Value, TargetDeviceId: lease.DeviceId, LeaseGeneration: generation));
            return true;
        }, ct).ConfigureAwait(false);

        return TypedResults.NoContent();
    }

    private static ApiException Refusal(string? code) => code switch
    {
        ErrorCodes.PendingUpload => new ApiException(ErrorCodes.PendingUpload, "Another device has an upload pending for this file."),
        ErrorCodes.InvalidRequest => ApiException.Invalid("Only files can be leased."),
        _ => ApiException.NotFound(),
    };
}
