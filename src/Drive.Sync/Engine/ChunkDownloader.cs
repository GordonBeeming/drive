using System.Security.Cryptography;
using Drive.Contracts;
using Drive.Contracts.Client;
using Drive.Contracts.Nodes;
using Microsoft.Win32.SafeHandles;

namespace Drive.Sync.Engine;

/// <summary>Supplies chunk bytes the download can take from content already on disk instead of the network.</summary>
public interface ILocalChunkSource
{
    /// <summary>The bytes of the chunk, or null when this source does not have it.</summary>
    ValueTask<byte[]?> TryGetAsync(ContentHash hash, int size, CancellationToken cancellationToken);
}

/// <summary>
/// Serves chunks out of the previous local copy of a file. The copy is trusted for nothing: the downloader
/// verifies every byte it returns, so a stale or edited copy only costs a refetch.
/// </summary>
internal sealed class PreviousContentChunkSource : ILocalChunkSource, IDisposable
{
    private readonly Stream _content;
    private readonly Dictionary<ContentHash, (long Offset, int Size)> _index = [];
    private readonly SemaphoreSlim _gate = new(1, 1);

    public PreviousContentChunkSource(Stream content, IReadOnlyList<ChunkRef> chunksInOrder)
    {
        _content = content;
        var offset = 0L;
        foreach (var chunk in chunksInOrder)
        {
            _index.TryAdd(chunk.Hash, (offset, chunk.Size));
            offset += chunk.Size;
        }
    }

    public async ValueTask<byte[]?> TryGetAsync(ContentHash hash, int size, CancellationToken cancellationToken)
    {
        if (!_index.TryGetValue(hash, out var location) || location.Size != size)
        {
            return null;
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var buffer = new byte[size];
            _content.Seek(location.Offset, SeekOrigin.Begin);
            try
            {
                await _content.ReadExactlyAsync(buffer, cancellationToken).ConfigureAwait(false);
            }
            catch (EndOfStreamException)
            {
                return null;
            }

            return buffer;
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose()
    {
        _content.Dispose();
        _gate.Dispose();
    }
}

/// <summary>
/// Downloads a version's chunks in parallel into a temp file, verifying every chunk against its hash and the
/// whole file against the version's hash before anything is handed to an adapter.
/// </summary>
/// <param name="api">The API client chunks are fetched with.</param>
/// <param name="parallelism">Chunks fetched at once.</param>
public sealed class ChunkDownloader(IDriveApi api, int parallelism)
{
    /// <summary>
    /// Writes the version's content to <paramref name="tempPath"/>, replacing any file there. Chunks come from
    /// <paramref name="local"/> when it has them and from the API otherwise; each is checked against its hash, and
    /// the finished file against the version's hash.
    /// </summary>
    /// <param name="mountId">The mount the chunks belong to.</param>
    /// <param name="list">The version's chunk list.</param>
    /// <param name="tempPath">Where to assemble the file.</param>
    /// <param name="local">An optional source of chunks already on disk, or null.</param>
    /// <param name="cancellationToken">Cancels the download.</param>
    /// <exception cref="ContentVerificationException">A chunk or the whole file does not match its hash or declared size.</exception>
    public async Task DownloadAsync(
        MountId mountId,
        VersionChunkList list,
        string tempPath,
        ILocalChunkSource? local,
        CancellationToken cancellationToken)
    {
        using var handle = File.OpenHandle(
            tempPath, FileMode.Create, FileAccess.ReadWrite, FileShare.None, FileOptions.Asynchronous);
        RandomAccess.SetLength(handle, list.Size);

        var offsets = new long[list.Chunks.Count];
        var running = 0L;
        for (var i = 0; i < offsets.Length; i++)
        {
            offsets[i] = running;
            running += list.Chunks[i].Size;
        }

        if (running != list.Size)
        {
            throw new ContentVerificationException("The chunk sizes do not add up to the file size.");
        }

        await Parallel.ForEachAsync(
            Enumerable.Range(0, list.Chunks.Count),
            new ParallelOptions { MaxDegreeOfParallelism = parallelism, CancellationToken = cancellationToken },
            async (index, token) =>
            {
                var chunk = list.Chunks[index];
                var bytes = local is null ? null : await local.TryGetAsync(chunk.Hash, chunk.Size, token).ConfigureAwait(false);
                if (bytes is null || ContentHash.Compute(bytes) != chunk.Hash)
                {
                    bytes = await FetchAsync(mountId, chunk, token).ConfigureAwait(false);
                }

                await RandomAccess.WriteAsync(handle, bytes, offsets[index], token).ConfigureAwait(false);
            }).ConfigureAwait(false);

        await VerifyWholeFileAsync(handle, list, cancellationToken).ConfigureAwait(false);
    }

    private async Task<byte[]> FetchAsync(MountId mountId, ChunkRef chunk, CancellationToken cancellationToken)
    {
        await using var stream = await api.OpenChunkAsync(mountId, chunk.Hash, cancellationToken).ConfigureAwait(false);
        var buffer = new byte[chunk.Size];
        try
        {
            await stream.ReadExactlyAsync(buffer, cancellationToken).ConfigureAwait(false);
        }
        catch (EndOfStreamException)
        {
            throw new ContentVerificationException($"Chunk {chunk.Hash} is shorter than its declared size.");
        }

        var probe = new byte[1];
        if (await stream.ReadAsync(probe, cancellationToken).ConfigureAwait(false) != 0)
        {
            throw new ContentVerificationException($"Chunk {chunk.Hash} is longer than its declared size.");
        }

        if (ContentHash.Compute(buffer) != chunk.Hash)
        {
            throw new ContentVerificationException($"Chunk {chunk.Hash} does not match its hash.");
        }

        return buffer;
    }

    private static async Task VerifyWholeFileAsync(SafeFileHandle handle, VersionChunkList list, CancellationToken cancellationToken)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[1024 * 1024];
        var offset = 0L;
        while (offset < list.Size)
        {
            var read = await RandomAccess.ReadAsync(handle, buffer, offset, cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            hash.AppendData(buffer, 0, read);
            offset += read;
        }

        if (offset != list.Size || ContentHash.FromBytes(hash.GetHashAndReset()) != list.Hash)
        {
            throw new ContentVerificationException("The assembled file does not match the version's hash.");
        }
    }
}
