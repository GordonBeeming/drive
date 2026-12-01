namespace Drive.Contracts.Nodes;

public enum NodeKind
{
    File = 0,
    Folder = 1,
}

/// <summary>
/// Creates a node. <see cref="Id"/> is minted by the client. Repeating the request with the same id,
/// parent, name and kind returns the existing node; the same id with different values is
/// <c>409 already_exists</c>, and a sibling with the same name is <c>409 name_conflict</c>.
/// A new file has no version until an upload commits.
/// </summary>
public sealed record CreateNodeRequest(NodeId Id, NodeId ParentId, string Name, NodeKind Kind);

/// <summary>Renames, moves, or both. A null field is left unchanged; at least one must be set.</summary>
public sealed record UpdateNodeRequest(string? Name, NodeId? ParentId);

/// <summary>One committed content state of a file.</summary>
/// <param name="Id">The version.</param>
/// <param name="NodeId">The file it belongs to.</param>
/// <param name="Number">1 for the first version, then +1 each commit. This is the number intents are based on.</param>
/// <param name="Hash">SHA-256 of the whole file.</param>
/// <param name="Size">File size in bytes.</param>
/// <param name="DeviceId">The device that committed it.</param>
/// <param name="CreatedAt">Commit time, UTC.</param>
public sealed record VersionInfo(
    VersionId Id,
    NodeId NodeId,
    long Number,
    ContentHash Hash,
    long Size,
    DeviceId DeviceId,
    DateTimeOffset CreatedAt);

/// <summary>A node. <see cref="Version"/> is the current version of a file and null for a folder or an empty new file.</summary>
public sealed record NodeInfo(
    NodeId Id,
    MountId MountId,
    NodeId? ParentId,
    string Name,
    NodeKind Kind,
    VersionInfo? Version,
    DateTimeOffset UpdatedAt);

/// <summary>
/// One page of a folder's children, ordered by name. Pass <see cref="NextCursor"/> back as the
/// cursor to continue; null means the end. The cursor is opaque.
/// </summary>
public sealed record NodePage(IReadOnlyList<NodeInfo> Items, string? NextCursor);

/// <summary>A chunk of a file: its SHA-256 and size in bytes (1 to <see cref="DriveLimits.ChunkMaxBytes"/>).</summary>
public sealed record ChunkRef(ContentHash Hash, int Size);

/// <summary>The ordered chunks that make up a version. Concatenating them gives a file whose SHA-256 is <see cref="Hash"/>.</summary>
public sealed record VersionChunkList(
    VersionId VersionId,
    NodeId NodeId,
    MountId MountId,
    ContentHash Hash,
    long Size,
    IReadOnlyList<ChunkRef> Chunks);
