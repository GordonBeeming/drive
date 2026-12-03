using System.Globalization;

namespace Drive.Contracts;

/// <summary>
/// Every route of the API. The <c>Template</c> constants carry route parameters in braces for the
/// server to map; the methods build concrete paths for clients. All routes are under <see cref="Prefix"/>
/// and, except <see cref="Login"/>, <see cref="Refresh"/> and the health endpoints, need a bearer JWT.
/// </summary>
public static class Routes
{
    public const string Prefix = "/v1";

    /// <summary>Route parameter names used in the templates.</summary>
    public static class Params
    {
        public const string MountId = "mountId";
        public const string NodeId = "nodeId";
        public const string UserId = "userId";
        public const string VersionId = "versionId";
        public const string UploadSessionId = "uploadSessionId";
        public const string Hash = "hash";
    }

    /// <summary>Query string parameter names.</summary>
    public static class Query
    {
        public const string Since = "since";
        public const string Limit = "limit";
        public const string Cursor = "cursor";
    }

    // Auth
    public const string Login = Prefix + "/auth/login";                                  // POST
    public const string Refresh = Prefix + "/auth/refresh";                              // POST
    public const string Logout = Prefix + "/auth/logout";                                // POST
    public const string WhoAmI = Prefix + "/auth/whoami";                                // GET
    public const string AdminUsers = Prefix + "/admin/users";                            // POST (admin)

    // Devices
    public const string Devices = Prefix + "/devices";                                   // POST register, GET list

    // Mounts
    public const string Mounts = Prefix + "/mounts";                                     // POST create, GET list
    public const string MountTemplate = Prefix + "/mounts/{mountId}";                    // GET
    public const string MountMembersTemplate = Prefix + "/mounts/{mountId}/members";     // GET list, POST share
    public const string MountMemberTemplate = Prefix + "/mounts/{mountId}/members/{userId}"; // DELETE

    // Nodes
    public const string MountNodesTemplate = Prefix + "/mounts/{mountId}/nodes";         // POST create
    public const string NodeTemplate = Prefix + "/nodes/{nodeId}";                       // GET, PATCH rename/move; a delete is POST NodeDeleteTemplate
    public const string NodeDeleteTemplate = Prefix + "/nodes/{nodeId}/delete";          // POST checked delete
    public const string NodeChildrenTemplate = Prefix + "/nodes/{nodeId}/children";      // GET paged

    // Change feed
    public const string MountChangesTemplate = Prefix + "/mounts/{mountId}/changes";     // GET long-poll

    // Leases
    public const string NodeLeaseTemplate = Prefix + "/nodes/{nodeId}/lease";            // PUT request, DELETE release
    public const string NodeUnlockTemplate = Prefix + "/nodes/{nodeId}/unlock";          // POST owner unlock
    public const string NodeLeaseRenewTemplate = Prefix + "/nodes/{nodeId}/lease/renew"; // POST renew only
    public const string MountLeasesRenewTemplate = Prefix + "/mounts/{mountId}/leases/renew"; // POST renew only
    public const string MountLeasesBatchTemplate = Prefix + "/mounts/{mountId}/leases/batch"; // POST

    // Upload
    public const string NodeIntentTemplate = Prefix + "/nodes/{nodeId}/intent";          // POST
    public const string UploadTemplate = Prefix + "/uploads/{uploadSessionId}";          // GET status, DELETE abort
    public const string UploadChunksTemplate = Prefix + "/uploads/{uploadSessionId}/chunks"; // PUT chunk pack
    public const string UploadCommitTemplate = Prefix + "/uploads/{uploadSessionId}/commit"; // POST

    // Download
    public const string VersionChunksTemplate = Prefix + "/versions/{versionId}/chunks"; // GET chunk list
    public const string MountChunkTemplate = Prefix + "/mounts/{mountId}/chunks/{hash}"; // GET chunk bytes

    // Batches
    public const string MountNodesBatchTemplate = Prefix + "/mounts/{mountId}/nodes/batch";           // POST
    public const string MountIntentsBatchTemplate = Prefix + "/mounts/{mountId}/uploads/batch";       // POST
    public const string MountChunksTemplate = Prefix + "/mounts/{mountId}/chunks";                    // PUT chunk pack
    public const string MountCommitBatchTemplate = Prefix + "/mounts/{mountId}/uploads/commit-batch"; // POST

    // Health, outside the versioned prefix
    public const string Health = "/health";
    public const string Alive = "/alive";

    public static string Mount(MountId id) => Format(MountTemplate, (Params.MountId, id));
    public static string MountMembers(MountId id) => Format(MountMembersTemplate, (Params.MountId, id));
    public static string MountMember(MountId id, UserId userId) =>
        Format(MountMemberTemplate, (Params.MountId, id), (Params.UserId, userId));
    public static string MountNodes(MountId id) => Format(MountNodesTemplate, (Params.MountId, id));
    public static string MountNodesBatch(MountId id) => Format(MountNodesBatchTemplate, (Params.MountId, id));
    public static string MountIntentsBatch(MountId id) => Format(MountIntentsBatchTemplate, (Params.MountId, id));
    public static string MountChunks(MountId id) => Format(MountChunksTemplate, (Params.MountId, id));
    public static string MountCommitBatch(MountId id) => Format(MountCommitBatchTemplate, (Params.MountId, id));
    public static string Node(NodeId id) => Format(NodeTemplate, (Params.NodeId, id));

    public static string NodeChildren(NodeId id, string? cursor = null, int? limit = null) =>
        WithQuery(Format(NodeChildrenTemplate, (Params.NodeId, id)), (Query.Cursor, cursor), (Query.Limit, limit));

    public static string MountChanges(MountId id, long since, int? limit = null) =>
        WithQuery(
            Format(MountChangesTemplate, (Params.MountId, id)),
            (Query.Since, since),
            (Query.Limit, limit));

    public static string NodeLease(NodeId id) => Format(NodeLeaseTemplate, (Params.NodeId, id));
    public static string NodeDelete(NodeId id) => Format(NodeDeleteTemplate, (Params.NodeId, id));
    public static string NodeLeaseRenew(NodeId id) => Format(NodeLeaseRenewTemplate, (Params.NodeId, id));
    public static string MountLeasesRenew(MountId id) => Format(MountLeasesRenewTemplate, (Params.MountId, id));
    public static string NodeUnlock(NodeId id) => Format(NodeUnlockTemplate, (Params.NodeId, id));
    public static string MountLeasesBatch(MountId id) => Format(MountLeasesBatchTemplate, (Params.MountId, id));
    public static string NodeIntent(NodeId id) => Format(NodeIntentTemplate, (Params.NodeId, id));
    public static string Upload(UploadSessionId id) => Format(UploadTemplate, (Params.UploadSessionId, id));
    public static string UploadChunks(UploadSessionId id) => Format(UploadChunksTemplate, (Params.UploadSessionId, id));
    public static string UploadCommit(UploadSessionId id) => Format(UploadCommitTemplate, (Params.UploadSessionId, id));
    public static string VersionChunks(VersionId id) => Format(VersionChunksTemplate, (Params.VersionId, id));

    public static string MountChunk(MountId id, ContentHash hash) =>
        Format(MountChunkTemplate, (Params.MountId, id), (Params.Hash, hash));

    private static string Format(string template, params (string Name, object Value)[] values)
    {
        var path = template;
        foreach (var (name, value) in values)
        {
            path = path.Replace("{" + name + "}", Convert.ToString(value, CultureInfo.InvariantCulture), StringComparison.Ordinal);
        }

        return path;
    }

    private static string WithQuery(string path, params (string Name, object? Value)[] pairs)
    {
        var parts = new List<string>(pairs.Length);
        foreach (var (name, value) in pairs)
        {
            if (value is null)
            {
                continue;
            }

            var text = Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty;
            parts.Add($"{name}={Uri.EscapeDataString(text)}");
        }

        return parts.Count == 0 ? path : $"{path}?{string.Join('&', parts)}";
    }
}

/// <summary>Custom HTTP header names.</summary>
public static class DriveHeaders
{
    /// <summary>
    /// Sent by every client on every request, as the product version such as <c>0.1.0</c>. The API
    /// refuses a version below its minimum with <c>426 client_too_old</c>.
    /// </summary>
    public const string ClientVersion = "Drive-Client-Version";
}

/// <summary>Media types used by the API.</summary>
public static class DriveMediaTypes
{
    public const string Json = "application/json";
    public const string ProblemJson = "application/problem+json";

    /// <summary>Request body of <c>PUT /v1/uploads/{id}/chunks</c> and <c>PUT /v1/mounts/{id}/chunks</c>; see <see cref="ChunkPack"/>.</summary>
    public const string ChunkPack = "application/vnd.drive.chunk-pack";

    /// <summary>Response body of a chunk download: the chunk's raw bytes.</summary>
    public const string OctetStream = "application/octet-stream";
}
