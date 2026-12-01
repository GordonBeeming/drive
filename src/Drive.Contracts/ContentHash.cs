using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Drive.Contracts;

/// <summary>
/// A SHA-256 digest. On the wire in JSON and in URLs it is 64 lowercase hex characters; in a
/// chunk pack it is the 32 raw bytes. A file's content hash and a chunk's hash use the same type.
/// </summary>
[JsonConverter(typeof(ContentHashJsonConverter))]
public readonly record struct ContentHash : IParsable<ContentHash>
{
    /// <summary>Length of the digest in bytes.</summary>
    public const int ByteLength = 32;

    /// <summary>Length of the hex form in characters.</summary>
    public const int HexLength = ByteLength * 2;

    private readonly string? _hex;

    private ContentHash(string hex) => _hex = hex;

    /// <summary>The 64-character lowercase hex form. A default instance has no value and returns an empty string.</summary>
    public string Hex => _hex ?? string.Empty;

    /// <summary>True when this instance holds a digest.</summary>
    public bool HasValue => _hex is not null;

    /// <summary>Computes the digest of <paramref name="data"/>.</summary>
    public static ContentHash Compute(ReadOnlySpan<byte> data)
    {
        Span<byte> digest = stackalloc byte[ByteLength];
        SHA256.HashData(data, digest);
        return FromBytes(digest);
    }

    /// <summary>Wraps a raw 32-byte digest.</summary>
    public static ContentHash FromBytes(ReadOnlySpan<byte> digest)
    {
        if (digest.Length != ByteLength)
        {
            throw new ArgumentException($"A SHA-256 digest is {ByteLength} bytes.", nameof(digest));
        }

        return new ContentHash(Convert.ToHexStringLower(digest));
    }

    /// <summary>Wraps a hex string, accepting only 64 lowercase hex characters.</summary>
    public static ContentHash FromHex(string hex)
    {
        ArgumentNullException.ThrowIfNull(hex);
        return TryFromHex(hex, out var value)
            ? value
            : throw new FormatException("A content hash is 64 lowercase hex characters.");
    }

    /// <summary>Parses a hex string, accepting only 64 lowercase hex characters.</summary>
    public static bool TryFromHex([NotNullWhen(true)] string? hex, out ContentHash value)
    {
        if (hex is { Length: HexLength } && IsLowerHex(hex))
        {
            value = new ContentHash(hex);
            return true;
        }

        value = default;
        return false;
    }

    /// <summary>Writes the raw 32 bytes into <paramref name="destination"/>.</summary>
    public void CopyTo(Span<byte> destination)
    {
        if (!HasValue)
        {
            throw new InvalidOperationException("The content hash has no value.");
        }

        if (destination.Length < ByteLength)
        {
            throw new ArgumentException($"Destination must hold {ByteLength} bytes.", nameof(destination));
        }

        Convert.FromHexString(Hex, destination, out _, out _);
    }

    public override string ToString() => Hex;

    public static ContentHash Parse(string s, IFormatProvider? provider) => FromHex(s);

    public static bool TryParse([NotNullWhen(true)] string? s, IFormatProvider? provider, out ContentHash result) =>
        TryFromHex(s, out result);

    private static bool IsLowerHex(string text)
    {
        foreach (var c in text)
        {
            if (c is not ((>= '0' and <= '9') or (>= 'a' and <= 'f')))
            {
                return false;
            }
        }

        return true;
    }
}

/// <summary>JSON converter for <see cref="ContentHash"/>.</summary>
public sealed class ContentHashJsonConverter : JsonConverter<ContentHash>
{
    public override ContentHash Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.String || !ContentHash.TryFromHex(reader.GetString(), out var hash))
        {
            throw new JsonException("Expected a SHA-256 hash as 64 lowercase hex characters.");
        }

        return hash;
    }

    public override void Write(Utf8JsonWriter writer, ContentHash value, JsonSerializerOptions options)
    {
        if (!value.HasValue)
        {
            throw new JsonException("Cannot write a content hash that has no value.");
        }

        writer.WriteStringValue(value.Hex);
    }

    public override ContentHash ReadAsPropertyName(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        ContentHash.TryFromHex(reader.GetString(), out var hash)
            ? hash
            : throw new JsonException("Expected a SHA-256 hash as 64 lowercase hex characters.");

    public override void WriteAsPropertyName(Utf8JsonWriter writer, ContentHash value, JsonSerializerOptions options) =>
        writer.WritePropertyName(value.Hex);
}
