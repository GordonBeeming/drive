using Drive.Contracts.Nodes;

namespace Drive.Contracts.Sync;

public enum ChangeKind
{
    /// <summary>A node appeared. Carries parent, name and node kind.</summary>
    NodeCreated = 0,

    /// <summary>A node was renamed or moved. Carries its new parent and name.</summary>
    NodeUpdated = 1,

    /// <summary>A file got a new current version. Carries the version.</summary>
    VersionCommitted = 2,

    /// <summary>A node and everything under it was deleted.</summary>
    NodeDeleted = 3,

    /// <summary>
    /// The lease on a node was taken from <see cref="Change.TargetDeviceId"/> (another device asked for it,
    /// or an owner unlocked it). The target device evicts or conflict-copies its local file.
    /// Every other device ignores it.
    /// </summary>
    LeaseRevoked = 4,

    /// <summary>The caller's role in the mount changed or was removed; re-read the mount.</summary>
    MembershipChanged = 5,
}

/// <summary>
/// One entry of the change feed. Applying changes in sequence order to a copy of the tree yields the
/// server's tree. Every change is safe to apply twice.
/// </summary>
/// <param name="Seq">Per-mount sequence number, increasing by one per change with no gaps.</param>
/// <param name="Kind">What happened.</param>
/// <param name="NodeId">The node concerned; null for <see cref="ChangeKind.MembershipChanged"/>.</param>
/// <param name="ParentId">New parent, for created and updated nodes.</param>
/// <param name="Name">New name, for created and updated nodes.</param>
/// <param name="NodeKind">File or folder, for created nodes.</param>
/// <param name="Version">The new current version, for <see cref="ChangeKind.VersionCommitted"/>.</param>
/// <param name="OriginDeviceId">The device whose action caused the change, so it can recognise its own.</param>
/// <param name="TargetDeviceId">The device a <see cref="ChangeKind.LeaseRevoked"/> is for.</param>
/// <param name="At">When the change was recorded, UTC.</param>
/// <param name="LeaseGeneration">For <see cref="ChangeKind.LeaseRevoked"/>: the generation (<see cref="LeaseInfo.Generation"/>)
/// of the lease that was revoked; null for every other kind. A device that holds a lease of a newer generation than
/// this one ignores the revocation: it belongs to a grant the device no longer holds.</param>
public sealed record Change(
    long Seq,
    ChangeKind Kind,
    NodeId? NodeId,
    NodeId? ParentId,
    string? Name,
    NodeKind? NodeKind,
    VersionInfo? Version,
    DeviceId OriginDeviceId,
    DeviceId? TargetDeviceId,
    DateTimeOffset At,
    long? LeaseGeneration = null);

/// <summary>
/// A page of the change feed. The API holds the request for up to <see cref="DriveLimits.LongPollSeconds"/>
/// when there is nothing after the cursor, then answers with an empty page and the same
/// <see cref="NextSeq"/>. Use <see cref="NextSeq"/> as <c>since</c> on the next call. When
/// <see cref="HasMore"/> is true, call again at once.
/// A cursor older than the pruned range gets <c>410 cursor_too_old</c>: re-list the tree and restart
/// from the mount's <c>HeadSeq</c>.
/// </summary>
public sealed record ChangePage(IReadOnlyList<Change> Changes, long NextSeq, long HeadSeq, bool HasMore);
