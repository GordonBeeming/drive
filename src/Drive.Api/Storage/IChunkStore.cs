using Drive.Contracts;

namespace Drive.Api.Storage;

/// <summary>Chunk bytes, held outside the database as blob <c>chunks/{mountId}/{sha256}</c>.</summary>
public interface IChunkStore
{
    /// <summary>Writes the chunk, replacing any blob with the same name. The caller has already verified the hash.</summary>
    Task PutAsync(Guid mountId, ContentHash hash, ReadOnlyMemory<byte> content, CancellationToken cancellationToken);

    /// <summary>Opens the chunk for streaming. Throws <see cref="ChunkBlobMissingException"/> when the blob is gone.</summary>
    Task<ChunkDownload> OpenAsync(Guid mountId, ContentHash hash, CancellationToken cancellationToken);

    /// <summary>
    /// Deletes the blob unless it was written after <paramref name="unmodifiedSince"/>. A chunk uploaded
    /// again while the sweep was deciding to remove it is kept. Returns whether a blob was deleted.
    /// </summary>
    Task<bool> DeleteIfOlderThanAsync(Guid mountId, ContentHash hash, DateTimeOffset unmodifiedSince, CancellationToken cancellationToken);

    /// <summary>
    /// Lists chunk blobs last written before <paramref name="cutoff"/>, whatever the database says about them. A pack
    /// that failed after its blobs were stored leaves blobs with no row, which only a listing can find.
    /// </summary>
    IAsyncEnumerable<StoredChunkBlob> ListOlderThanAsync(DateTimeOffset cutoff, CancellationToken cancellationToken);
}

/// <summary>A chunk blob found by listing the store.</summary>
public sealed record StoredChunkBlob(Guid MountId, ContentHash Hash);

public sealed record ChunkDownload(Stream Content, long Length);

public sealed class ChunkBlobMissingException(Guid mountId, ContentHash hash)
    : Exception("A chunk the database lists has no blob.")
{
    public Guid MountId { get; } = mountId;

    public ContentHash Hash { get; } = hash;
}

/// <summary>Blob storage did not answer in time or answered with a failure that is not about the blob itself.</summary>
public sealed class ChunkStoreUnavailableException(Exception inner)
    : Exception("The chunk store is unavailable.", inner);
