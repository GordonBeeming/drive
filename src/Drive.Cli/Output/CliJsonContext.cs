using System.Text.Json.Serialization;
using Drive.Cli.Commands;
using Drive.Contracts.Auth;
using Drive.Contracts.Mounts;
using Drive.Contracts.Nodes;
using Drive.Sync.Rules;

namespace Drive.Cli.Output;

/// <summary>
/// Source-generated, indented JSON for the <c>--json</c> flag. The contract context writes compact JSON
/// for the wire; people reading a terminal want it spread out.
/// </summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    UseStringEnumConverter = true,
    WriteIndented = true)]
[JsonSerializable(typeof(WhoAmIResponse))]
[JsonSerializable(typeof(MountList))]
[JsonSerializable(typeof(MemberList))]
[JsonSerializable(typeof(IReadOnlyList<NodeInfo>))]
[JsonSerializable(typeof(ServiceStatusReport))]
[JsonSerializable(typeof(StatusReport))]
[JsonSerializable(typeof(RuleSet))]
[JsonSerializable(typeof(PutResult))]
[JsonSerializable(typeof(DetachReport))]
internal sealed partial class CliJsonContext : JsonSerializerContext
{
}
