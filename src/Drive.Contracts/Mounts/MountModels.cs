namespace Drive.Contracts.Mounts;

/// <summary>What a user may do in a mount. Roles are ordered: each includes the ones before it.</summary>
public enum MountRole
{
    /// <summary>List, read and download.</summary>
    Reader = 0,

    /// <summary>Everything a reader can do, plus create, change, move and delete nodes and take leases.</summary>
    Writer = 1,

    /// <summary>Everything a writer can do, plus share the mount, unlock a file and delete the mount.</summary>
    Owner = 2,
}

/// <summary>
/// Creates a mount. <see cref="Id"/> is minted by the client so a retry cannot create two. A new
/// mount is visible to its creator only.
/// </summary>
public sealed record CreateMountRequest(MountId Id, string Name);

/// <summary>
/// A mount as seen by the caller. <see cref="HeadSeq"/> is the newest change sequence number at the
/// time of the read; read it before listing the tree and start the change feed from it.
/// </summary>
public sealed record MountInfo(
    MountId Id,
    string Name,
    NodeId RootNodeId,
    MountRole Role,
    long HeadSeq,
    DateTimeOffset CreatedAt);

public sealed record MountList(IReadOnlyList<MountInfo> Items);

/// <summary>Owner only. Adds the user or changes their role. Repeating it is a no-op.</summary>
public sealed record ShareMountRequest(string Email, MountRole Role);

public sealed record MemberInfo(UserId UserId, string Email, MountRole Role);

public sealed record MemberList(IReadOnlyList<MemberInfo> Items);
