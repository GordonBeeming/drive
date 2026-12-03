using System.Text.Json;
using System.Text.Json.Serialization;
using Drive.Contracts.Auth;
using Drive.Contracts.Errors;
using Drive.Contracts.Mounts;
using Drive.Contracts.Nodes;
using Drive.Contracts.Sync;

namespace Drive.Contracts;

/// <summary>
/// Source-generated JSON metadata for every DTO, so the trimmed, ahead-of-time compiled daemon and the
/// API serialise identically without reflection. Property names are camelCase, enums are strings,
/// nulls are omitted, and non-nullable members are enforced on read.
/// </summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DictionaryKeyPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    UseStringEnumConverter = true,
    RespectNullableAnnotations = true,
    WriteIndented = false)]
// Auth
[JsonSerializable(typeof(LoginRequest))]
[JsonSerializable(typeof(TokenResponse))]
[JsonSerializable(typeof(RefreshRequest))]
[JsonSerializable(typeof(LogoutRequest))]
[JsonSerializable(typeof(WhoAmIResponse))]
[JsonSerializable(typeof(CreateUserRequest))]
[JsonSerializable(typeof(UserInfo))]
[JsonSerializable(typeof(RegisterDeviceRequest))]
[JsonSerializable(typeof(DeviceInfo))]
[JsonSerializable(typeof(RegisterDeviceResponse))]
[JsonSerializable(typeof(DeviceList))]
// Mounts
[JsonSerializable(typeof(CreateMountRequest))]
[JsonSerializable(typeof(MountInfo))]
[JsonSerializable(typeof(MountList))]
[JsonSerializable(typeof(ShareMountRequest))]
[JsonSerializable(typeof(MemberInfo))]
[JsonSerializable(typeof(MemberList))]
// Nodes
[JsonSerializable(typeof(CreateNodeRequest))]
[JsonSerializable(typeof(UpdateNodeRequest))]
[JsonSerializable(typeof(NodeInfo))]
[JsonSerializable(typeof(NodePage))]
[JsonSerializable(typeof(VersionInfo))]
[JsonSerializable(typeof(ChunkRef))]
[JsonSerializable(typeof(VersionChunkList))]
[JsonSerializable(typeof(DeleteNodeRequest))]
// Change feed
[JsonSerializable(typeof(Change))]
[JsonSerializable(typeof(ChangePage))]
// Leases
[JsonSerializable(typeof(LeaseInfo))]
[JsonSerializable(typeof(BatchLeaseRequest))]
[JsonSerializable(typeof(BatchLeaseItem))]
[JsonSerializable(typeof(BatchLeaseResponse))]
[JsonSerializable(typeof(RenewLeaseRequest))]
[JsonSerializable(typeof(RenewLeaseItem))]
[JsonSerializable(typeof(BatchRenewRequest))]
[JsonSerializable(typeof(BatchRenewResponse))]
// Upload
[JsonSerializable(typeof(DeclareIntentRequest))]
[JsonSerializable(typeof(DeclareIntentResponse))]
[JsonSerializable(typeof(UploadStatus))]
[JsonSerializable(typeof(ChunkUploadResponse))]
[JsonSerializable(typeof(CommitUploadResponse))]
// Batches
[JsonSerializable(typeof(BatchCreateNodesRequest))]
[JsonSerializable(typeof(BatchCreateNodeItem))]
[JsonSerializable(typeof(BatchCreateNodesResponse))]
[JsonSerializable(typeof(NewFile))]
[JsonSerializable(typeof(BatchIntentItem))]
[JsonSerializable(typeof(BatchDeclareIntentsRequest))]
[JsonSerializable(typeof(BatchIntentResult))]
[JsonSerializable(typeof(BatchDeclareIntentsResponse))]
[JsonSerializable(typeof(MountChunkUploadResponse))]
[JsonSerializable(typeof(BatchCommitRequest))]
[JsonSerializable(typeof(BatchCommitItem))]
[JsonSerializable(typeof(BatchCommitResponse))]
// Errors
[JsonSerializable(typeof(ApiProblem))]
public sealed partial class DriveJsonContext : JsonSerializerContext
{
}
