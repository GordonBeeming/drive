using System.Text.Json.Serialization;

namespace Drive.Client.Storage;

/// <summary>Source-generated JSON for the files the client keeps on disk.</summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    RespectNullableAnnotations = true,
    WriteIndented = true)]
[JsonSerializable(typeof(StoredTokens))]
[JsonSerializable(typeof(DriveConfig))]
internal sealed partial class ClientJsonContext : JsonSerializerContext
{
}
