using Drive.Contracts.Nodes;

namespace Drive.Contracts.Sync;

/// <summary>
/// Declares an upload. The caller must hold the lease on the node. From a successful intent until the
/// commit or <see cref="DriveLimits.IntentExpiryHours"/> without progress, other devices asking for
/// the lease get <c>409 pending_upload</c>.
/// </summary>
/// <param name="UploadSessionId">Minted by the client; repeating the intent with the same id returns the same session.</param>
/// <param name="BaseVersion">The <c>Number</c> of the version the new content is based on, 0 for a file with none.
/// If the node's current version number differs the intent is refused with <c>409 version_conflict</c>.</param>
/// <param name="Hash">SHA-256 of the whole new file.</param>
/// <param name="Size">Size of the new file in bytes.</param>
/// <param name="Chunks">The file's chunks in order; at most <see cref="DriveLimits.ChunkListMax"/>, none larger than
/// <see cref="DriveLimits.ChunkMaxBytes"/>, sizes summing to <paramref name="Size"/>. Empty for an empty file.</param>
public sealed record DeclareIntentRequest(
    UploadSessionId UploadSessionId,
    long BaseVersion,
    ContentHash Hash,
    long Size,
    IReadOnlyList<ChunkRef> Chunks);

/// <summary>The session and the distinct chunks the server does not have for this mount. Upload exactly those.</summary>
public sealed record DeclareIntentResponse(
    UploadSessionId UploadSessionId,
    DateTimeOffset ExpiresAt,
    IReadOnlyList<ContentHash> MissingChunks);

public enum UploadState
{
    Open = 0,
    Committed = 1,
    Expired = 2,
    Aborted = 3,
}

/// <summary>Where an upload stands, so an interrupted client can resume with only the chunks still missing.</summary>
public sealed record UploadStatus(
    UploadSessionId UploadSessionId,
    NodeId NodeId,
    UploadState State,
    DateTimeOffset ExpiresAt,
    IReadOnlyList<ContentHash> MissingChunks,
    VersionInfo? CommittedVersion);

/// <summary>
/// The result of one chunk pack. Stored and already-present chunks both count as done; sending a chunk
/// the server has is a no-op. <see cref="MissingChunks"/> is what the session still lacks.
/// </summary>
public sealed record ChunkUploadResponse(
    IReadOnlyList<ContentHash> Stored,
    IReadOnlyList<ContentHash> AlreadyPresent,
    IReadOnlyList<ContentHash> MissingChunks);

/// <summary>
/// The outcome of a commit. Committing checks that every listed chunk exists, then writes the version, its
/// chunk list and its change in one transaction. It does not read chunk content back: each chunk was
/// hashed when it arrived, and re-reading a large file on every small edit would undo what delta sync
/// saves. Repeating the commit returns the same result. Fails with <c>409 chunks_missing</c> or
/// <c>409 version_conflict</c>.
/// </summary>
public sealed record CommitUploadResponse(NodeInfo Node, VersionInfo Version);
