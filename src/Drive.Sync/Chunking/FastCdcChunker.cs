using System.Buffers;
using System.Security.Cryptography;
using Drive.Contracts;

namespace Drive.Sync.Chunking;

/// <summary>One chunk of a file: where it starts, how long it is, and its SHA-256.</summary>
public readonly record struct ChunkSpan(long Offset, int Length, ContentHash Hash);

/// <summary>The chunks of a file plus the SHA-256 and length of the whole file, computed in one pass.</summary>
public sealed record FileChunks(ContentHash Hash, long Size, IReadOnlyList<ChunkSpan> Chunks);

/// <summary>Raised when a file would need more chunks than a version may list.</summary>
public sealed class FileTooLargeException(string message) : Exception(message);

/// <summary>
/// Content-defined chunking with FastCDC (normalised chunking, level 2) over a stream. A boundary depends
/// only on the bytes since the previous boundary, so an insert near the start of a file moves one or two
/// boundaries and every later chunk keeps its hash. The parameters and the gear table are fixed in code, which
/// makes the result identical on every platform and across releases.
/// </summary>
public sealed class FastCdcChunker
{
    // The masks have more bits set before the average size and fewer after it, which pulls chunk sizes toward
    // the average (normalised chunking). Contiguous high bits are used because the gear hash mixes those best.
    private const int AverageBits = 20;
    private const int NormalisationLevel = 2;
    private static readonly ulong MaskSmall = HighBits(AverageBits + NormalisationLevel);
    private static readonly ulong MaskLarge = HighBits(AverageBits - NormalisationLevel);

    private readonly int _min;
    private readonly int _average;
    private readonly int _max;

    /// <summary>A chunker with the sizes from <see cref="DriveLimits"/>.</summary>
    public FastCdcChunker()
        : this(DriveLimits.ChunkMinBytes, DriveLimits.ChunkAverageBytes, DriveLimits.ChunkMaxBytes)
    {
    }

    internal FastCdcChunker(int min, int average, int max)
    {
        if (min <= 0 || average < min || max < average)
        {
            throw new ArgumentException("Chunk sizes must satisfy 0 < min <= average <= max.");
        }

        _min = min;
        _average = average;
        _max = max;
    }

    /// <summary>Chunks <paramref name="source"/> from its current position to the end.</summary>
    public async Task<FileChunks> ChunkAsync(Stream source, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);

        var buffer = ArrayPool<byte>.Shared.Rent(_max * 2);
        try
        {
            using var whole = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var chunks = new List<ChunkSpan>();
            var filled = 0;
            var offset = 0L;
            var endOfStream = false;

            while (true)
            {
                while (!endOfStream && filled < _max)
                {
                    var read = await source.ReadAsync(buffer.AsMemory(filled, buffer.Length - filled), cancellationToken)
                        .ConfigureAwait(false);
                    if (read == 0)
                    {
                        endOfStream = true;
                    }
                    else
                    {
                        filled += read;
                    }
                }

                if (filled == 0)
                {
                    break;
                }

                var length = FindBoundary(buffer.AsSpan(0, filled), endOfStream);
                if (length == 0)
                {
                    // Not enough buffered to decide and the stream has more: read again.
                    continue;
                }

                var span = buffer.AsSpan(0, length);
                whole.AppendData(span);
                chunks.Add(new ChunkSpan(offset, length, ContentHash.Compute(span)));
                if (chunks.Count > DriveLimits.ChunkListMax)
                {
                    throw new FileTooLargeException(
                        $"The file needs more than {DriveLimits.ChunkListMax} chunks, the most a version can list.");
                }

                offset += length;
                filled -= length;
                if (filled > 0)
                {
                    Buffer.BlockCopy(buffer, length, buffer, 0, filled);
                }
            }

            return new FileChunks(ContentHash.FromBytes(whole.GetHashAndReset()), offset, chunks);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>
    /// Returns the length of the first chunk of <paramref name="data"/>, or 0 when more input is needed to
    /// decide (the buffer holds less than a maximum chunk and the stream has not ended).
    /// </summary>
    private int FindBoundary(ReadOnlySpan<byte> data, bool endOfStream)
    {
        if (!endOfStream && data.Length < _max)
        {
            return 0;
        }

        var limit = Math.Min(data.Length, _max);
        if (limit <= _min)
        {
            return limit;
        }

        var normal = Math.Min(_average, limit);
        var gear = GearTable.Values;
        ulong fingerprint = 0;
        var i = _min;

        for (; i < normal; i++)
        {
            fingerprint = (fingerprint << 1) + gear[data[i]];
            if ((fingerprint & MaskSmall) == 0)
            {
                return i + 1;
            }
        }

        for (; i < limit; i++)
        {
            fingerprint = (fingerprint << 1) + gear[data[i]];
            if ((fingerprint & MaskLarge) == 0)
            {
                return i + 1;
            }
        }

        return limit;
    }

    private static ulong HighBits(int count) => ulong.MaxValue << (64 - count);
}
