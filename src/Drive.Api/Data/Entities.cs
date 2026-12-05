using Drive.Contracts.Mounts;
using Drive.Contracts.Nodes;
using Drive.Contracts.Sync;
using Microsoft.AspNetCore.Identity;

namespace Drive.Api.Data;

public sealed class AppUser : IdentityUser<Guid>
{
    public bool IsAdmin { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class Device
{
    public Guid Id { get; set; }

    public Guid UserId { get; set; }

    public string Name { get; set; } = string.Empty;

    public string Platform { get; set; } = string.Empty;

    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>Set when tokens are issued or refreshed, not per request, so a busy device does not rewrite its row.</summary>
    public DateTimeOffset? LastSeenAt { get; set; }
}

/// <summary>
/// The last <c>since</c> each device sent for a mount. Kept apart from <see cref="Device"/> because it
/// is written far more often; the sweep reads it to decide how much of the change feed is still needed.
/// </summary>
public sealed class DeviceCursor
{
    public Guid DeviceId { get; set; }

    public Guid MountId { get; set; }

    public long Since { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }
}

public sealed class Mount
{
    public Guid Id { get; set; }

    public string Name { get; set; } = string.Empty;

    /// <summary>The root folder. No foreign key: the root node references its mount, so the two are created together.</summary>
    public Guid RootNodeId { get; set; }

    public Guid CreatedByUserId { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>
    /// Highest change sequence number handed out. Incrementing it under the row's update lock is what
    /// makes <see cref="Change.Seq"/> gapless; see <c>ChangeLog</c>.
    /// </summary>
    public long HeadSeq { get; set; }

    /// <summary>Highest sequence number the sweep has removed. A feed cursor below it gets <c>cursor_too_old</c>.</summary>
    public long PrunedThroughSeq { get; set; }
}

public sealed class MountMember
{
    public Guid MountId { get; set; }

    public Guid UserId { get; set; }

    public MountRole Role { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class MembershipAudit
{
    public long Id { get; set; }

    public Guid MountId { get; set; }

    public Guid ActorUserId { get; set; }

    public Guid TargetUserId { get; set; }

    /// <summary>"added", "role_changed" or "removed".</summary>
    public string Action { get; set; } = string.Empty;

    public MountRole? OldRole { get; set; }

    public MountRole? NewRole { get; set; }

    public DateTimeOffset At { get; set; }
}

public sealed class Node
{
    public Guid Id { get; set; }

    public Guid MountId { get; set; }

    public Guid? ParentId { get; set; }

    public string Name { get; set; } = string.Empty;

    /// <summary>The folded form of <see cref="Name"/> that sibling uniqueness is enforced on; see <c>NodeNames.Key</c>.</summary>
    public string NameKey { get; set; } = string.Empty;

    public NodeKind Kind { get; set; }

    public Guid? CurrentVersionId { get; set; }

    public FileVersion? CurrentVersion { get; set; }

    /// <summary>The <see cref="FileVersion.Number"/> of the current version; 0 while the file has none.</summary>
    public long CurrentVersionNumber { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>
    /// The device that made the node. Until a file has a version, only this device can hold its lease: nobody else
    /// has any content to be given. Null for nodes made before it was recorded whose maker could not be found.
    /// </summary>
    public Guid? CreatedByDeviceId { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }

    /// <summary>Deleted nodes stay until the sweep purges them, so a repeated delete is a no-op rather than a 404.</summary>
    public DateTimeOffset? DeletedAt { get; set; }

    /// <summary>
    /// Counts changes of the file's lease holder, starting at 1 for the first lease. It never goes down, even when
    /// the lease row is deleted and made again, so a device can tell which grant a revocation or a download belongs to.
    /// </summary>
    public long LeaseGeneration { get; set; }

    public byte[] RowVersion { get; set; } = [];
}

public sealed class FileVersion
{
    public Guid Id { get; set; }

    public Guid NodeId { get; set; }

    /// <summary>Denormalised so a version resolves to its mount without a join.</summary>
    public Guid MountId { get; set; }

    public long Number { get; set; }

    public string Sha256 { get; set; } = string.Empty;

    public long Size { get; set; }

    public Guid DeviceId { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class Chunk
{
    public long Id { get; set; }

    public Guid MountId { get; set; }

    /// <summary>64 lowercase hex characters.</summary>
    public string Sha256 { get; set; } = string.Empty;

    public int Size { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class VersionChunk
{
    public Guid VersionId { get; set; }

    public int Ordinal { get; set; }

    public long ChunkId { get; set; }
}

public sealed class Lease
{
    /// <summary>Also the key: a node has at most one lease.</summary>
    public Guid NodeId { get; set; }

    public Guid MountId { get; set; }

    public Guid DeviceId { get; set; }

    public LeaseState State { get; set; }

    /// <summary>
    /// For a declared lease this equals the open upload session's expiry, so "live" is always
    /// <c>ExpiresAt &gt; now</c> whichever state the lease is in.
    /// </summary>
    public DateTimeOffset ExpiresAt { get; set; }

    public Guid? UploadSessionId { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class UploadSession
{
    public Guid Id { get; set; }

    public Guid NodeId { get; set; }

    public Guid MountId { get; set; }

    public Guid DeviceId { get; set; }

    public long BaseVersion { get; set; }

    public string Sha256 { get; set; } = string.Empty;

    public long Size { get; set; }

    public UploadState State { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset ExpiresAt { get; set; }

    /// <summary>Not a foreign key: the version may be pruned while the session row is still kept.</summary>
    public Guid? CommittedVersionId { get; set; }

    /// <summary>Entries in the stored manifest, kept here so a commit can be budgeted without reading it.</summary>
    public int ChunkCount { get; set; }

    /// <summary>The device that held the lease when the declaration took it over, if another did. A repeated declaration answers the same.</summary>
    public Guid? PreviousHolderId { get; set; }

    /// <summary>The file's lease generation as the declaration saw it.</summary>
    public long LeaseGeneration { get; set; }
}

public sealed class UploadSessionChunk
{
    public Guid SessionId { get; set; }

    public int Ordinal { get; set; }

    public string Sha256 { get; set; } = string.Empty;

    public int Size { get; set; }
}

public sealed class ChangeRow
{
    public Guid MountId { get; set; }

    public long Seq { get; set; }

    public ChangeKind Kind { get; set; }

    public Guid? NodeId { get; set; }

    public Guid? ParentId { get; set; }

    public string? Name { get; set; }

    public NodeKind? NodeKind { get; set; }

    // The version is copied in rather than joined: versions are pruned sooner than changes are.
    public Guid? VersionId { get; set; }

    public long? VersionNumber { get; set; }

    public string? VersionSha256 { get; set; }

    public long? VersionSize { get; set; }

    public Guid? VersionDeviceId { get; set; }

    public DateTimeOffset? VersionCreatedAt { get; set; }

    public Guid OriginDeviceId { get; set; }

    public Guid? TargetDeviceId { get; set; }

    /// <summary>For a lease revocation, the generation of the lease that was revoked.</summary>
    public long? LeaseGeneration { get; set; }

    public DateTimeOffset At { get; set; }
}

public sealed class RefreshToken
{
    public Guid Id { get; set; }

    public Guid UserId { get; set; }

    public Guid? DeviceId { get; set; }

    /// <summary>All tokens descended from one login share a family, so reuse of a rotated token revokes them together.</summary>
    public Guid FamilyId { get; set; }

    /// <summary>SHA-256 of the token as 64 lowercase hex characters; the token itself is never stored.</summary>
    public string TokenHash { get; set; } = string.Empty;

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset ExpiresAt { get; set; }

    public DateTimeOffset? UsedAt { get; set; }

    public DateTimeOffset? RevokedAt { get; set; }

    /// <summary>The token issued when this one was rotated, so a replay inside the grace can be given the same one.</summary>
    public Guid? SuccessorId { get; set; }

    /// <summary>The address (as the rate limiter buckets it) the rotation came from, so a replay from elsewhere can be told from a retry.</summary>
    public string? RotatedFromAddress { get; set; }

    /// <summary>How many times this rotated token has been shown again inside the grace.</summary>
    public int ReplayCount { get; set; }

    public DateTimeOffset? LastReplayAt { get; set; }
}

/// <summary>
/// A blob whose chunk row has been deleted and which still has to go. It is written in the transaction that
/// deletes the row, so a failure between the two steps cannot lose track of the blob; the sweep drains the table
/// and a drained row is deleted only after its blob is.
/// </summary>
public sealed class PendingBlobDelete
{
    public long Id { get; set; }

    public Guid MountId { get; set; }

    public string Sha256 { get; set; } = string.Empty;

    public DateTimeOffset QueuedAt { get; set; }
}
