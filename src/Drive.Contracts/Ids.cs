using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Drive.Contracts;

/// <summary>
/// A strongly typed identifier backed by a <see cref="Guid"/>. Ids that clients mint themselves
/// (nodes, devices, upload sessions) are random v4 or v7 GUIDs; the server never assigns them.
/// </summary>
public interface IGuidId<TSelf> where TSelf : struct, IGuidId<TSelf>
{
    Guid Value { get; }

    static abstract TSelf From(Guid value);
}

/// <summary>Reads and writes a <see cref="IGuidId{TSelf}"/> as a lowercase hyphenated GUID string.</summary>
public sealed class GuidIdJsonConverter<T> : JsonConverter<T> where T : struct, IGuidId<T>
{
    public override T Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.String || !reader.TryGetGuid(out var guid))
        {
            throw new JsonException($"Expected a GUID string for {typeof(T).Name}.");
        }

        return T.From(guid);
    }

    public override void Write(Utf8JsonWriter writer, T value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value.Value);

    public override T ReadAsPropertyName(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var text = reader.GetString();
        if (!Guid.TryParseExact(text, "D", out var guid))
        {
            throw new JsonException($"Expected a GUID property name for {typeof(T).Name}.");
        }

        return T.From(guid);
    }

    public override void WriteAsPropertyName(Utf8JsonWriter writer, T value, JsonSerializerOptions options) =>
        writer.WritePropertyName(value.Value.ToString("D", CultureInfo.InvariantCulture));
}

/// <summary>A user account.</summary>
[JsonConverter(typeof(GuidIdJsonConverter<UserId>))]
public readonly record struct UserId(Guid Value) : IGuidId<UserId>, IParsable<UserId>
{
    public static UserId From(Guid value) => new(value);
    public static UserId New() => new(Guid.CreateVersion7());
    public override string ToString() => Value.ToString("D", CultureInfo.InvariantCulture);
    public static UserId Parse(string s, IFormatProvider? provider) => new(Guid.ParseExact(s, "D"));

    public static bool TryParse([NotNullWhen(true)] string? s, IFormatProvider? provider, out UserId result)
    {
        var ok = Guid.TryParseExact(s, "D", out var guid);
        result = new UserId(guid);
        return ok;
    }
}

/// <summary>A registered machine acting for a user.</summary>
[JsonConverter(typeof(GuidIdJsonConverter<DeviceId>))]
public readonly record struct DeviceId(Guid Value) : IGuidId<DeviceId>, IParsable<DeviceId>
{
    public static DeviceId From(Guid value) => new(value);
    public static DeviceId New() => new(Guid.CreateVersion7());
    public override string ToString() => Value.ToString("D", CultureInfo.InvariantCulture);
    public static DeviceId Parse(string s, IFormatProvider? provider) => new(Guid.ParseExact(s, "D"));

    public static bool TryParse([NotNullWhen(true)] string? s, IFormatProvider? provider, out DeviceId result)
    {
        var ok = Guid.TryParseExact(s, "D", out var guid);
        result = new DeviceId(guid);
        return ok;
    }
}

/// <summary>A named, shareable tree of nodes.</summary>
[JsonConverter(typeof(GuidIdJsonConverter<MountId>))]
public readonly record struct MountId(Guid Value) : IGuidId<MountId>, IParsable<MountId>
{
    public static MountId From(Guid value) => new(value);
    public static MountId New() => new(Guid.CreateVersion7());
    public override string ToString() => Value.ToString("D", CultureInfo.InvariantCulture);
    public static MountId Parse(string s, IFormatProvider? provider) => new(Guid.ParseExact(s, "D"));

    public static bool TryParse([NotNullWhen(true)] string? s, IFormatProvider? provider, out MountId result)
    {
        var ok = Guid.TryParseExact(s, "D", out var guid);
        result = new MountId(guid);
        return ok;
    }
}

/// <summary>A file or folder in a mount. Minted by the client that creates it.</summary>
[JsonConverter(typeof(GuidIdJsonConverter<NodeId>))]
public readonly record struct NodeId(Guid Value) : IGuidId<NodeId>, IParsable<NodeId>
{
    public static NodeId From(Guid value) => new(value);
    public static NodeId New() => new(Guid.CreateVersion7());
    public override string ToString() => Value.ToString("D", CultureInfo.InvariantCulture);
    public static NodeId Parse(string s, IFormatProvider? provider) => new(Guid.ParseExact(s, "D"));

    public static bool TryParse([NotNullWhen(true)] string? s, IFormatProvider? provider, out NodeId result)
    {
        var ok = Guid.TryParseExact(s, "D", out var guid);
        result = new NodeId(guid);
        return ok;
    }
}

/// <summary>One committed content state of a file node.</summary>
[JsonConverter(typeof(GuidIdJsonConverter<VersionId>))]
public readonly record struct VersionId(Guid Value) : IGuidId<VersionId>, IParsable<VersionId>
{
    public static VersionId From(Guid value) => new(value);
    public static VersionId New() => new(Guid.CreateVersion7());
    public override string ToString() => Value.ToString("D", CultureInfo.InvariantCulture);
    public static VersionId Parse(string s, IFormatProvider? provider) => new(Guid.ParseExact(s, "D"));

    public static bool TryParse([NotNullWhen(true)] string? s, IFormatProvider? provider, out VersionId result)
    {
        var ok = Guid.TryParseExact(s, "D", out var guid);
        result = new VersionId(guid);
        return ok;
    }
}

/// <summary>
/// An upload in progress. Minted by the client and used as the idempotency key for the intent,
/// so repeating an intent with the same session id returns the same session.
/// </summary>
[JsonConverter(typeof(GuidIdJsonConverter<UploadSessionId>))]
public readonly record struct UploadSessionId(Guid Value) : IGuidId<UploadSessionId>, IParsable<UploadSessionId>
{
    public static UploadSessionId From(Guid value) => new(value);
    public static UploadSessionId New() => new(Guid.CreateVersion7());
    public override string ToString() => Value.ToString("D", CultureInfo.InvariantCulture);
    public static UploadSessionId Parse(string s, IFormatProvider? provider) => new(Guid.ParseExact(s, "D"));

    public static bool TryParse([NotNullWhen(true)] string? s, IFormatProvider? provider, out UploadSessionId result)
    {
        var ok = Guid.TryParseExact(s, "D", out var guid);
        result = new UploadSessionId(guid);
        return ok;
    }
}
