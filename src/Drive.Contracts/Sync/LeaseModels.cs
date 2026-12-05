using Drive.Contracts.Nodes;

namespace Drive.Contracts.Sync;

public enum LeaseState
{
    /// <summary>The device may materialise and write the file.</summary>
    Held = 0,

    /// <summary>The device has declared an upload intent; other devices are refused with <c>pending_upload</c>.</summary>
    Declared = 1,
}

/// <summary>
/// A lease: the right of one device to write a file. Requesting one a device already holds is
/// idempotent and extends it. Never infer a lease from local state; ask the server before writing.
/// </summary>
/// <param name="NodeId">The file.</param>
/// <param name="DeviceId">The holder.</param>
/// <param name="State">Held, or declared once an intent exists.</param>
/// <param name="ExpiresAt">When the lease lapses unless renewed, UTC.</param>
/// <param name="Version">The file's current version at grant time, or null for a file with none yet.</param>
/// <param name="PreviousHolder">The device that held it before and has been sent a <c>LeaseRevoked</c>, if any.
/// A declared upload reports it again if the declaration is repeated, so a device that lost the file between
/// its last sync and its declaration can always find out.</param>
/// <param name="Generation">Counts changes of holder of this file's lease, starting at 1. It never goes down, even
/// across a lease that was released or lapsed, so a hydration or a revocation can be tied to the grant it belongs to.
/// 0 means the server did not say.</param>
public sealed record LeaseInfo(
    NodeId NodeId,
    DeviceId DeviceId,
    LeaseState State,
    DateTimeOffset ExpiresAt,
    VersionInfo? Version,
    DeviceId? PreviousHolder,
    long Generation = 0);

/// <summary>Requests leases on up to <see cref="DriveLimits.LeaseBatchMax"/> nodes of one mount.</summary>
public sealed record BatchLeaseRequest(IReadOnlyList<NodeId> NodeIds);

/// <summary>The result for one node: a <see cref="Lease"/>, or an <see cref="ErrorCode"/> such as <c>pending_upload</c>.</summary>
public sealed record BatchLeaseItem(NodeId NodeId, LeaseInfo? Lease, string? ErrorCode);

/// <summary>One result per requested node, in request order. The batch itself succeeds even when items are refused.</summary>
public sealed record BatchLeaseResponse(IReadOnlyList<BatchLeaseItem> Items);

/// <summary>
/// Renews a lease this device already holds, and nothing else: unlike a lease request it can never take a lease from
/// another device or grant a new one.
/// </summary>
/// <param name="Generation">The generation of the lease the caller believes it holds (<see cref="LeaseInfo.Generation"/>).</param>
public sealed record RenewLeaseRequest(long Generation);

/// <summary>
/// The outcome of renewing one lease. On success <see cref="Lease"/> is the extended lease. On a refusal nothing was
/// changed, <see cref="ErrorCode"/> says why (<c>lease_taken</c>, <c>lease_lapsed</c>, <c>lease_not_held</c> for a file
/// this device never held, <c>lease_stale</c>, or <c>not_found</c>), and <see cref="CurrentHolder"/> and
/// <see cref="CurrentGeneration"/> describe the lease as it stands (the holder is null when nobody holds it).
/// </summary>
public sealed record RenewLeaseItem(
    NodeId NodeId,
    LeaseInfo? Lease,
    string? ErrorCode,
    DeviceId? CurrentHolder = null,
    long CurrentGeneration = 0);

/// <summary>One lease to renew and the generation the caller holds it at.</summary>
public sealed record RenewLeaseEntry(NodeId NodeId, long Generation);

/// <summary>Renews up to <see cref="DriveLimits.LeaseBatchMax"/> leases of one mount; see <see cref="RenewLeaseRequest"/>.</summary>
public sealed record BatchRenewRequest(IReadOnlyList<RenewLeaseEntry> Items);

/// <summary>One result per requested lease, in request order. The batch succeeds even when items are refused.</summary>
public sealed record BatchRenewResponse(IReadOnlyList<RenewLeaseItem> Items);
