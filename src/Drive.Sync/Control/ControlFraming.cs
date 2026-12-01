using System.Buffers.Binary;
using System.Text.Json;

namespace Drive.Sync.Control;

/// <summary>
/// The control protocol's framing: a 4-byte big-endian length, then that many bytes of UTF-8 JSON. A connection
/// carries any number of request and response frames in turn.
/// </summary>
internal static class ControlFraming
{
    /// <summary>Largest frame either side accepts.</summary>
    public const int MaxFrameBytes = 16 * 1024 * 1024;

    public static async Task WriteAsync<T>(
        Stream stream, T value, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> typeInfo, CancellationToken ct)
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(value, typeInfo);
        if (json.Length > MaxFrameBytes)
        {
            throw new InvalidOperationException("The control message is too large.");
        }

        var frame = new byte[4 + json.Length];
        BinaryPrimitives.WriteInt32BigEndian(frame, json.Length);
        json.CopyTo(frame, 4);
        await stream.WriteAsync(frame, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Reads one frame. Returns null on a clean end of stream between frames.</summary>
    public static async Task<T?> ReadAsync<T>(
        Stream stream, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> typeInfo, CancellationToken ct)
        where T : class
    {
        var header = new byte[4];
        var first = await stream.ReadAsync(header.AsMemory(0, 1), ct).ConfigureAwait(false);
        if (first == 0)
        {
            return null;
        }

        await stream.ReadExactlyAsync(header.AsMemory(1), ct).ConfigureAwait(false);
        var length = BinaryPrimitives.ReadInt32BigEndian(header);
        if (length is <= 0 or > MaxFrameBytes)
        {
            throw new InvalidDataException($"A control frame cannot be {length} bytes long.");
        }

        var body = new byte[length];
        await stream.ReadExactlyAsync(body, ct).ConfigureAwait(false);
        return JsonSerializer.Deserialize(body, typeInfo);
    }
}
