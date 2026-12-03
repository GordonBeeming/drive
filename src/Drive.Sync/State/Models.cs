using Drive.Contracts;
using Drive.Contracts.Nodes;
using Drive.Sync.Rules;

namespace Drive.Sync.State;

/// <summary>Where a node's local content stands. The numeric values are stored; never reorder them.</summary>
public enum NodeState
{
    /// <summary>No content on disk; the adapter shows a placeholder.</summary>
    Placeholder = 0,

    /// <summary>A download for the file is in progress.</summary>
    Hydrating = 1,

    /// <summary>Content is on disk and matches the server's version.</summary>
    Hot = 2,

    /// <summary>The local content has edits not yet uploaded.</summary>
    Dirty = 3,

    /// <summary>An upload for the file is in progress.</summary>
    Uploading = 4,

    /// <summary>The local bytes are being moved aside as a conflict copy.</summary>
    Conflict = 5,

    /// <summary>
    /// The server has the node, but its name is the same file on this file system as a sibling's (a difference of case
    /// or Unicode normalisation only), so it is not shown here. Nothing local belongs to it until the clash goes away.
    /// </summary>
    Collided = 6,
}

internal sealed record NodeRow(
    MountId MountId,
    NodeId NodeId,
    NodeId? ParentId,
    string Name,
    NodeKind Kind,
    VersionId? VersionId,
    long VersionNumber,
    ContentHash Hash,
    long Size,
    NodeState State,
    bool RemoteCreated,
    long LastAccessMs,
    long Epoch,
    string? Aux);

internal enum TransferKind
{
    Upload = 0,
    Download = 1,
    CreateFolder = 2,
    Delete = 3,
    Rename = 4,
}

internal enum TransferState
{
    Queued = 0,
    Running = 1,
    Failed = 2,
}

internal sealed record TransferRow(
    long Id,
    MountId MountId,
    TransferKind Kind,
    NodeId NodeId,
    TransferState State,
    int Priority,
    int Attempts,
    long NotBeforeMs,
    string? Payload,
    string? Error,
    long Generation,
    string? FailedGeneration = null,
    string? Evidence = null);

internal sealed record AttachmentRow(
    MountId MountId,
    string MountName,
    string LocalPath,
    NodeId RootNodeId,
    long Cursor,
    bool Bootstrapped,
    RuleSet Rules,
    long Epoch);
