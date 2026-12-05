using Drive.Contracts.Nodes;

namespace Drive.Contracts.Sync;

// Batch routes: many small files without a request per file. Every batch is answered per item, in request
// order; an item that fails carries an error code and never fails the others. Each item is idempotent in the
// same way as its single-item route, so a repeated batch, or a batch that overlaps an earlier one, is safe.

/// <summary>
/// Creates up to <see cref="DriveLimits.BatchNodesMax"/> folders, or files with no content yet, in one call. An item's
/// parent may be a node created earlier in the same batch. Items are applied in order.
/// </summary>
public sealed record BatchCreateNodesRequest(IReadOnlyList<CreateNodeRequest> Items);

/// <summary>The result for one node: the node, or an error code such as <c>name_conflict</c>, <c>already_exists</c> or <c>not_found</c>.</summary>
public sealed record BatchCreateNodeItem(NodeId Id, NodeInfo? Node, string? ErrorCode);

public sealed record BatchCreateNodesResponse(IReadOnlyList<BatchCreateNodeItem> Items);

/// <summary>Where to create a file that does not exist yet, as part of declaring its upload.</summary>
public sealed record NewFile(NodeId ParentId, string Name);

/// <summary>
/// One upload to declare. It is a <see cref="DeclareIntentRequest"/> plus the node it is for. With
/// <paramref name="Create"/> set the file node is created first if there is none with this id (a new file needs
/// no separate create call; its <paramref name="BaseVersion"/> is then 0). The calling device takes the lease or
/// confirms it already holds it.
/// </summary>
public sealed record BatchIntentItem(
    UploadSessionId UploadSessionId,
    NodeId NodeId,
    NewFile? Create,
    long BaseVersion,
    ContentHash Hash,
    long Size,
    IReadOnlyList<ChunkRef> Chunks);

/// <summary>
/// Declares up to <see cref="DriveLimits.BatchIntentsMax"/> uploads in one transaction, with at most
/// <see cref="DriveLimits.BatchChunkRefsMax"/> chunk entries in all.
/// </summary>
public sealed record BatchDeclareIntentsRequest(IReadOnlyList<BatchIntentItem> Items);

/// <summary>
/// The result for one upload: the session and its lease, or an error code such as <c>pending_upload</c>,
/// <c>version_conflict</c>, <c>name_conflict</c>, <c>not_found</c>, <c>already_exists</c>, <c>limit_exceeded</c> or <c>invalid_request</c>.
/// </summary>
public sealed record BatchIntentResult(
    UploadSessionId UploadSessionId,
    NodeId NodeId,
    DateTimeOffset? ExpiresAt,
    LeaseInfo? Lease,
    string? ErrorCode);

/// <summary>
/// The per-item results and, once for the whole batch, the distinct chunks the mount lacks among all the
/// accepted items. A chunk shared by fifty files is listed once. Send exactly those through the mount's chunk route.
/// </summary>
public sealed record BatchDeclareIntentsResponse(
    IReadOnlyList<BatchIntentResult> Items,
    IReadOnlyList<ContentHash> MissingChunks);

/// <summary>The result of a mount-level chunk pack: what was stored and what the mount already had.</summary>
public sealed record MountChunkUploadResponse(
    IReadOnlyList<ContentHash> Stored,
    IReadOnlyList<ContentHash> AlreadyPresent);

/// <summary>
/// Commits up to <see cref="DriveLimits.BatchCommitMax"/> upload sessions in one transaction. With
/// <paramref name="ReleaseLeases"/> the calling device's lease on each committed file is released instead of kept.
/// </summary>
public sealed record BatchCommitRequest(IReadOnlyList<UploadSessionId> UploadSessionIds, bool ReleaseLeases = false);

/// <summary>
/// The result for one session: the commit, or an error code such as <c>chunks_missing</c> (with
/// <paramref name="MissingChunks"/>), <c>version_conflict</c>, <c>lease_not_held</c>, <c>upload_expired</c> or <c>not_found</c>.
/// </summary>
public sealed record BatchCommitItem(
    UploadSessionId UploadSessionId,
    CommitUploadResponse? Result,
    string? ErrorCode,
    IReadOnlyList<ContentHash>? MissingChunks);

public sealed record BatchCommitResponse(IReadOnlyList<BatchCommitItem> Items);
