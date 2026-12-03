using Drive.Contracts.Auth;
using Drive.Contracts.Mounts;
using Drive.Contracts.Nodes;
using Drive.Contracts.Sync;

namespace Drive.Contracts.Client;

/// <summary>
/// One method per endpoint of the <c>/v1</c> API, so the CLI and daemon code against this interface and
/// tests substitute a fake. An implementation attaches the bearer token, the
/// <see cref="DriveHeaders.ClientVersion"/> header and refreshes tokens as needed. Any problem
/// response surfaces as <see cref="Errors.DriveApiException"/> carrying its code.
/// </summary>
public interface IDriveApi
{
    // Auth

    /// <summary><c>POST /v1/auth/login</c></summary>
    Task<TokenResponse> LoginAsync(LoginRequest request, CancellationToken cancellationToken);

    /// <summary><c>POST /v1/auth/refresh</c></summary>
    Task<TokenResponse> RefreshAsync(RefreshRequest request, CancellationToken cancellationToken);

    /// <summary><c>POST /v1/auth/logout</c></summary>
    Task LogoutAsync(LogoutRequest request, CancellationToken cancellationToken);

    /// <summary><c>GET /v1/auth/whoami</c></summary>
    Task<WhoAmIResponse> WhoAmIAsync(CancellationToken cancellationToken);

    /// <summary><c>POST /v1/admin/users</c>, admin only.</summary>
    Task<UserInfo> CreateUserAsync(CreateUserRequest request, CancellationToken cancellationToken);

    // Devices

    /// <summary><c>POST /v1/devices</c></summary>
    Task<RegisterDeviceResponse> RegisterDeviceAsync(RegisterDeviceRequest request, CancellationToken cancellationToken);

    /// <summary><c>GET /v1/devices</c></summary>
    Task<DeviceList> ListDevicesAsync(CancellationToken cancellationToken);

    // Mounts

    /// <summary><c>POST /v1/mounts</c></summary>
    Task<MountInfo> CreateMountAsync(CreateMountRequest request, CancellationToken cancellationToken);

    /// <summary><c>GET /v1/mounts</c></summary>
    Task<MountList> ListMountsAsync(CancellationToken cancellationToken);

    /// <summary><c>GET /v1/mounts/{mountId}</c></summary>
    Task<MountInfo> GetMountAsync(MountId mountId, CancellationToken cancellationToken);

    /// <summary><c>GET /v1/mounts/{mountId}/members</c></summary>
    Task<MemberList> ListMembersAsync(MountId mountId, CancellationToken cancellationToken);

    /// <summary><c>POST /v1/mounts/{mountId}/members</c>, owner only.</summary>
    Task<MemberInfo> ShareMountAsync(MountId mountId, ShareMountRequest request, CancellationToken cancellationToken);

    /// <summary><c>DELETE /v1/mounts/{mountId}/members/{userId}</c>, owner only.</summary>
    Task RemoveMemberAsync(MountId mountId, UserId userId, CancellationToken cancellationToken);

    // Nodes

    /// <summary><c>POST /v1/mounts/{mountId}/nodes</c></summary>
    Task<NodeInfo> CreateNodeAsync(MountId mountId, CreateNodeRequest request, CancellationToken cancellationToken);

    /// <summary><c>GET /v1/nodes/{nodeId}</c></summary>
    Task<NodeInfo> GetNodeAsync(NodeId nodeId, CancellationToken cancellationToken);

    /// <summary><c>GET /v1/nodes/{nodeId}/children</c></summary>
    Task<NodePage> ListChildrenAsync(NodeId nodeId, string? cursor, int? limit, CancellationToken cancellationToken);

    /// <summary><c>PATCH /v1/nodes/{nodeId}</c></summary>
    Task<NodeInfo> UpdateNodeAsync(NodeId nodeId, UpdateNodeRequest request, CancellationToken cancellationToken);

    /// <summary>
    /// <c>POST /v1/nodes/{nodeId}/delete</c>. Deletes only what <paramref name="request"/> says the caller saw; see
    /// <see cref="DeleteNodeRequest"/>. Fails with <c>version_conflict</c>, <c>not_empty</c> or <c>subtree_changed</c>
    /// and deletes nothing when the server's state differs. Succeeds when the node is already gone.
    /// </summary>
    Task DeleteNodeAsync(NodeId nodeId, DeleteNodeRequest request, CancellationToken cancellationToken);

    /// <summary>
    /// <c>DELETE /v1/nodes/{nodeId}</c>. Deletes whatever is there, with no evidence of what the caller saw. Kept only
    /// until callers send a <see cref="DeleteNodeRequest"/>; the server will then refuse this form.
    /// </summary>
    Task DeleteNodeAsync(NodeId nodeId, CancellationToken cancellationToken);

    // Change feed

    /// <summary>
    /// <c>GET /v1/mounts/{mountId}/changes</c>. Holds the call open up to <see cref="DriveLimits.LongPollSeconds"/>
    /// when nothing is newer than <paramref name="since"/>. A <c>cursor_too_old</c> failure means re-list.
    /// </summary>
    Task<ChangePage> GetChangesAsync(MountId mountId, long since, int? limit, CancellationToken cancellationToken);

    // Leases

    /// <summary><c>PUT /v1/nodes/{nodeId}/lease</c>. Fails with <c>pending_upload</c> while another device has an intent.</summary>
    Task<LeaseInfo> RequestLeaseAsync(NodeId nodeId, CancellationToken cancellationToken);

    /// <summary><c>POST /v1/mounts/{mountId}/leases/batch</c></summary>
    Task<BatchLeaseResponse> RequestLeasesAsync(MountId mountId, BatchLeaseRequest request, CancellationToken cancellationToken);

    /// <summary>
    /// <c>POST /v1/nodes/{nodeId}/lease/renew</c>. Extends the lease only if this device still holds it at
    /// <see cref="RenewLeaseRequest.Generation"/>; never takes or grants one. A refusal is reported in the item, not thrown.
    /// </summary>
    Task<RenewLeaseItem> RenewLeaseAsync(NodeId nodeId, RenewLeaseRequest request, CancellationToken cancellationToken);

    /// <summary><c>POST /v1/mounts/{mountId}/leases/renew</c>. The batch form of <see cref="RenewLeaseAsync"/>.</summary>
    Task<BatchRenewResponse> RenewLeasesAsync(MountId mountId, BatchRenewRequest request, CancellationToken cancellationToken);

    /// <summary><c>DELETE /v1/nodes/{nodeId}/lease</c>. Succeeds when the device does not hold it.</summary>
    Task ReleaseLeaseAsync(NodeId nodeId, CancellationToken cancellationToken);

    /// <summary><c>POST /v1/nodes/{nodeId}/unlock</c>, owner only: clears the lease and any pending intent.</summary>
    Task UnlockAsync(NodeId nodeId, CancellationToken cancellationToken);

    // Upload

    /// <summary><c>POST /v1/nodes/{nodeId}/intent</c></summary>
    Task<DeclareIntentResponse> DeclareIntentAsync(NodeId nodeId, DeclareIntentRequest request, CancellationToken cancellationToken);

    /// <summary><c>GET /v1/uploads/{uploadSessionId}</c></summary>
    Task<UploadStatus> GetUploadAsync(UploadSessionId uploadSessionId, CancellationToken cancellationToken);

    /// <summary>
    /// <c>PUT /v1/uploads/{uploadSessionId}/chunks</c>. <paramref name="pack"/> is a chunk pack
    /// (see <see cref="ChunkPack"/>) of at most <see cref="DriveLimits.RequestMaxBytes"/>.
    /// </summary>
    Task<ChunkUploadResponse> UploadChunksAsync(UploadSessionId uploadSessionId, Stream pack, CancellationToken cancellationToken);

    /// <summary><c>POST /v1/uploads/{uploadSessionId}/commit</c></summary>
    Task<CommitUploadResponse> CommitUploadAsync(UploadSessionId uploadSessionId, CancellationToken cancellationToken);

    /// <summary><c>DELETE /v1/uploads/{uploadSessionId}</c>. Releases the intent; the lease stays held.</summary>
    Task AbortUploadAsync(UploadSessionId uploadSessionId, CancellationToken cancellationToken);

    // Download

    /// <summary><c>GET /v1/versions/{versionId}/chunks</c></summary>
    Task<VersionChunkList> GetVersionChunksAsync(VersionId versionId, CancellationToken cancellationToken);

    /// <summary>
    /// <c>GET /v1/mounts/{mountId}/chunks/{hash}</c>. Returns the chunk's raw bytes as a stream the caller
    /// disposes; the caller verifies the bytes against <paramref name="hash"/>.
    /// </summary>
    Task<Stream> OpenChunkAsync(MountId mountId, ContentHash hash, CancellationToken cancellationToken);

    // Batches

    /// <summary><c>POST /v1/mounts/{mountId}/nodes/batch</c>: up to <see cref="DriveLimits.BatchNodesMax"/> creates, answered per item.</summary>
    Task<BatchCreateNodesResponse> CreateNodesAsync(MountId mountId, BatchCreateNodesRequest request, CancellationToken cancellationToken);

    /// <summary>
    /// <c>POST /v1/mounts/{mountId}/uploads/batch</c>: creates missing file nodes, takes or confirms the lease and
    /// declares the intent for up to <see cref="DriveLimits.BatchIntentsMax"/> files, answered per item.
    /// </summary>
    Task<BatchDeclareIntentsResponse> DeclareIntentsAsync(MountId mountId, BatchDeclareIntentsRequest request, CancellationToken cancellationToken);

    /// <summary>
    /// <c>PUT /v1/mounts/{mountId}/chunks</c>: a chunk pack not tied to one session. A chunk is accepted only
    /// when an open upload of the calling device in this mount lists it.
    /// </summary>
    Task<MountChunkUploadResponse> UploadMountChunksAsync(MountId mountId, Stream pack, CancellationToken cancellationToken);

    /// <summary><c>POST /v1/mounts/{mountId}/uploads/commit-batch</c>: commits up to <see cref="DriveLimits.BatchCommitMax"/> sessions, answered per item.</summary>
    Task<BatchCommitResponse> CommitUploadsAsync(MountId mountId, BatchCommitRequest request, CancellationToken cancellationToken);
}
