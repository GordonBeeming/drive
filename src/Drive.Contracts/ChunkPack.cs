using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using Drive.Contracts.Errors;

namespace Drive.Contracts;

/// <summary>
/// The body of <c>PUT /v1/uploads/{uploadSessionId}/chunks</c> (media type
/// <see cref="DriveMediaTypes.ChunkPack"/>): several chunks packed into one request so a folder of
/// small files costs a few requests, not thousands.
/// <para>
/// All integers are unsigned and big-endian. There is no padding and no compression.
/// </para>
/// <code>
/// pack   = header entry{entryCount}
/// header = magic[4] version[1] entryCount[4]          ; 9 bytes
/// magic  = 0x44 0x52 0x56 0x50                        ; "DRVP"
/// version= 0x01
/// entry  = sha256[32] length[4] payload[length]       ; 36 bytes of framing plus the payload
/// </code>
/// <para>
/// Rules, each enforced by <see cref="ChunkPackReader"/> and so by the API:
/// <list type="bullet">
/// <item><description><c>entryCount</c> is at least 1.</description></item>
/// <item><description><c>length</c> is 1 to <see cref="DriveLimits.ChunkMaxBytes"/>; an empty chunk is never sent.</description></item>
/// <item><description><c>sha256</c> is the raw digest of exactly that payload; a mismatch rejects the whole pack with <c>chunk_hash_mismatch</c>.</description></item>
/// <item><description>No two entries carry the same hash.</description></item>
/// <item><description>The whole body, header included, is at most <see cref="DriveLimits.RequestMaxBytes"/>, and nothing follows the last entry.</description></item>
/// </list>
/// A pack that breaks a rule is rejected whole with <c>invalid_request</c>, <c>limit_exceeded</c> or
/// <c>chunk_hash_mismatch</c>; no chunk of it is stored, so the client resends after fixing it.
/// Chunks the session did not list in its intent are rejected with <c>invalid_request</c>.
/// </para>
/// </summary>
public static class ChunkPack
{
    /// <summary>The four magic bytes, ASCII "DRVP".</summary>
    public static ReadOnlySpan<byte> Magic => "DRVP"u8;

    /// <summary>The only format version.</summary>
    public const byte FormatVersion = 1;

    /// <summary>Bytes in the header.</summary>
    public const int HeaderSize = 9;

    /// <summary>Framing bytes before each payload: the 32-byte hash and the 4-byte length.</summary>
    public const int EntryOverhead = ContentHash.ByteLength + sizeof(uint);

    /// <summary>The bytes one payload of <paramref name="payloadLength"/> adds to a pack.</summary>
    public static long EncodedSize(int payloadLength) => EntryOverhead + (long)payloadLength;
}

/// <summary>One chunk read from a pack. <see cref="Payload"/> has already been checked against <see cref="Hash"/>.</summary>
public readonly record struct ChunkPackEntry(ContentHash Hash, ReadOnlyMemory<byte> Payload);

/// <summary>A pack that breaks the format. <see cref="ErrorCode"/> is the code the API answers with.</summary>
public sealed class ChunkPackException : Exception
{
    public ChunkPackException(string errorCode, string message)
        : base(message) => ErrorCode = errorCode;

    public string ErrorCode { get; }
}

/// <summary>Builds a chunk pack in memory, never exceeding <see cref="DriveLimits.RequestMaxBytes"/>.</summary>
public sealed class ChunkPackWriter
{
    private readonly List<(ContentHash Hash, ReadOnlyMemory<byte> Payload)> _entries = [];
    private readonly HashSet<ContentHash> _seen = [];
    private long _length = ChunkPack.HeaderSize;

    /// <summary>The number of chunks added.</summary>
    public int Count => _entries.Count;

    /// <summary>The size of the pack as it would be written now.</summary>
    public long EncodedLength => _length;

    /// <summary>
    /// Adds a chunk if it fits and its hash is not already in the pack. Returns false, leaving the pack
    /// unchanged, when it does not fit; start a new pack for it.
    /// </summary>
    /// <exception cref="ArgumentException">The payload is empty or larger than <see cref="DriveLimits.ChunkMaxBytes"/>, or the hash has no value.</exception>
    public bool TryAdd(ContentHash hash, ReadOnlyMemory<byte> payload)
    {
        if (!hash.HasValue)
        {
            throw new ArgumentException("The hash has no value.", nameof(hash));
        }

        if (payload.Length is < 1 or > DriveLimits.ChunkMaxBytes)
        {
            throw new ArgumentException(
                $"A chunk is 1 to {DriveLimits.ChunkMaxBytes} bytes.", nameof(payload));
        }

        if (_length + ChunkPack.EncodedSize(payload.Length) > DriveLimits.RequestMaxBytes || _seen.Contains(hash))
        {
            return false;
        }

        _entries.Add((hash, payload));
        _seen.Add(hash);
        _length += ChunkPack.EncodedSize(payload.Length);
        return true;
    }

    /// <summary>Writes the pack. Fails if no chunk was added, since a pack carries at least one.</summary>
    public async Task WriteToAsync(Stream destination, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(destination);
        if (_entries.Count == 0)
        {
            throw new InvalidOperationException("A chunk pack needs at least one chunk.");
        }

        var header = new byte[ChunkPack.HeaderSize];
        ChunkPack.Magic.CopyTo(header);
        header[4] = ChunkPack.FormatVersion;
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(5), (uint)_entries.Count);
        await destination.WriteAsync(header, cancellationToken).ConfigureAwait(false);

        var framing = new byte[ChunkPack.EntryOverhead];
        foreach (var (hash, payload) in _entries)
        {
            hash.CopyTo(framing);
            BinaryPrimitives.WriteUInt32BigEndian(framing.AsSpan(ContentHash.ByteLength), (uint)payload.Length);
            await destination.WriteAsync(framing, cancellationToken).ConfigureAwait(false);
            await destination.WriteAsync(payload, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Returns the pack as a byte array.</summary>
    public async Task<byte[]> ToArrayAsync(CancellationToken cancellationToken = default)
    {
        using var buffer = new MemoryStream(checked((int)_length));
        await WriteToAsync(buffer, cancellationToken).ConfigureAwait(false);
        return buffer.ToArray();
    }
}

/// <summary>Reads and fully validates a chunk pack from a stream, one entry at a time.</summary>
public static class ChunkPackReader
{
    /// <summary>
    /// Yields each entry after checking its payload against its hash. Throws <see cref="ChunkPackException"/>
    /// at the first rule the pack breaks; entries already yielded must then be discarded, because the
    /// pack is rejected whole.
    /// </summary>
    public static async IAsyncEnumerable<ChunkPackEntry> ReadAsync(
        Stream source,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);

        var header = new byte[ChunkPack.HeaderSize];
        await ReadExactAsync(source, header, cancellationToken).ConfigureAwait(false);

        if (!header.AsSpan(0, 4).SequenceEqual(ChunkPack.Magic) || header[4] != ChunkPack.FormatVersion)
        {
            throw Invalid("The body is not a version 1 chunk pack.");
        }

        var count = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(5));
        if (count == 0)
        {
            throw Invalid("A chunk pack carries at least one chunk.");
        }

        var consumed = (long)ChunkPack.HeaderSize;
        var seen = new HashSet<ContentHash>();
        var framing = new byte[ChunkPack.EntryOverhead];

        for (uint i = 0; i < count; i++)
        {
            await ReadExactAsync(source, framing, cancellationToken).ConfigureAwait(false);

            var length = BinaryPrimitives.ReadUInt32BigEndian(framing.AsSpan(ContentHash.ByteLength));
            if (length == 0)
            {
                throw Invalid("A chunk is never empty.");
            }

            if (length > DriveLimits.ChunkMaxBytes)
            {
                throw new ChunkPackException(ErrorCodes.LimitExceeded, "A chunk is larger than the chunk limit.");
            }

            consumed += ChunkPack.EntryOverhead + (long)length;
            if (consumed > DriveLimits.RequestMaxBytes)
            {
                throw new ChunkPackException(ErrorCodes.LimitExceeded, "The pack is larger than the request limit.");
            }

            var declared = ContentHash.FromBytes(framing.AsSpan(0, ContentHash.ByteLength));
            var payload = new byte[length];
            await ReadExactAsync(source, payload, cancellationToken).ConfigureAwait(false);

            if (ContentHash.Compute(payload) != declared)
            {
                throw new ChunkPackException(ErrorCodes.ChunkHashMismatch, "A chunk does not match its hash.");
            }

            if (!seen.Add(declared))
            {
                throw Invalid("A chunk appears twice in the pack.");
            }

            yield return new ChunkPackEntry(declared, payload);
        }

        var probe = new byte[1];
        if (await source.ReadAsync(probe, cancellationToken).ConfigureAwait(false) != 0)
        {
            throw Invalid("Unexpected bytes follow the last chunk.");
        }
    }

    private static async ValueTask ReadExactAsync(Stream source, byte[] buffer, CancellationToken cancellationToken)
    {
        try
        {
            await source.ReadExactlyAsync(buffer, cancellationToken).ConfigureAwait(false);
        }
        catch (EndOfStreamException)
        {
            throw Invalid("The pack ends before its declared contents.");
        }
    }

    private static ChunkPackException Invalid(string message) => new(ErrorCodes.InvalidRequest, message);
}
