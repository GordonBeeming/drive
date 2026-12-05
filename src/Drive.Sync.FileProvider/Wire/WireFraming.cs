using System.Buffers.Binary;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Drive.Sync.FileProvider.Wire;

/// <summary>
/// Header framing shared by the extension socket and the host helper socket: a 4-byte big-endian length, that
/// many bytes of JSON, then the raw payload the header announces.
/// </summary>
internal static class WireFraming
{
    /// <summary>Writes a header frame. The caller writes the payload bytes that follow, if any.</summary>
    public static async Task WriteHeaderAsync<T>(Stream stream, T header, JsonTypeInfo<T> typeInfo, CancellationToken ct)
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(header, typeInfo);
        if (json.Length > WireProtocol.MaxHeaderBytes)
        {
            throw new InvalidOperationException("The header is too large.");
        }

        var frame = new byte[4 + json.Length];
        BinaryPrimitives.WriteUInt32BigEndian(frame, (uint)json.Length);
        json.CopyTo(frame, 4);
        await stream.WriteAsync(frame, ct).ConfigureAwait(false);
    }

    /// <summary>Reads a header frame. Returns null on a clean end of stream between frames.</summary>
    public static async Task<T?> ReadHeaderAsync<T>(Stream stream, JsonTypeInfo<T> typeInfo, CancellationToken ct)
        where T : class
    {
        var prefix = new byte[4];
        var first = await stream.ReadAsync(prefix.AsMemory(0, 1), ct).ConfigureAwait(false);
        if (first == 0)
        {
            return null;
        }

        await stream.ReadExactlyAsync(prefix.AsMemory(1), ct).ConfigureAwait(false);
        var length = BinaryPrimitives.ReadUInt32BigEndian(prefix);
        if (length is 0 or > WireProtocol.MaxHeaderBytes)
        {
            throw new InvalidDataException($"A header cannot be {length} bytes long.");
        }

        var body = new byte[length];
        await stream.ReadExactlyAsync(body, ct).ConfigureAwait(false);
        try
        {
            return JsonSerializer.Deserialize(body, typeInfo);
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("The header is not valid JSON.", ex);
        }
    }

    /// <summary>Copies exactly <paramref name="count"/> payload bytes from <paramref name="source"/> to <paramref name="sink"/>.</summary>
    public static async Task CopyPayloadAsync(Stream source, Stream sink, ulong count, CancellationToken ct)
    {
        var buffer = new byte[WireProtocol.ChunkBytes];
        var remaining = count;
        while (remaining > 0)
        {
            var want = (int)Math.Min((ulong)buffer.Length, remaining);
            await source.ReadExactlyAsync(buffer.AsMemory(0, want), ct).ConfigureAwait(false);
            await sink.WriteAsync(buffer.AsMemory(0, want), ct).ConfigureAwait(false);
            remaining -= (ulong)want;
        }
    }
}
