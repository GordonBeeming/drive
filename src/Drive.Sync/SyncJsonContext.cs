using System.Text.Json.Serialization;
using Drive.Contracts;
using Drive.Contracts.Nodes;
using Drive.Sync.Control;
using Drive.Sync.Rules;

namespace Drive.Sync;

internal sealed record UploadPlan(
    UploadSessionId SessionId,
    long BaseVersion,
    ContentHash Hash,
    long Size,
    IReadOnlyList<ChunkRef> Chunks,
    bool Declared,
    bool LeaseLost = false);

internal sealed record RenamePayload(NodeId ParentId, string Name);

/// <summary>Source-generated JSON for the daemon's own stored payloads and its control protocol.</summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DictionaryKeyPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    UseStringEnumConverter = true,
    RespectNullableAnnotations = true,
    WriteIndented = false)]
[JsonSerializable(typeof(RuleSet))]
[JsonSerializable(typeof(UploadPlan))]
[JsonSerializable(typeof(RenamePayload))]
[JsonSerializable(typeof(ControlRequest))]
[JsonSerializable(typeof(ControlResponse))]
internal sealed partial class SyncJsonContext : JsonSerializerContext
{
}
