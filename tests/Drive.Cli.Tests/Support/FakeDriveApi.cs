using Drive.Contracts;
using Drive.Contracts.Auth;
using Drive.Contracts.Client;
using Drive.Contracts.Errors;
using Drive.Contracts.Mounts;
using Drive.Contracts.Nodes;
using Drive.Contracts.Sync;

namespace Drive.Cli.Tests.Support;

/// <summary>
/// An in-memory API for command tests. It implements what the CLI calls and records every call by name,
/// so a test can say which calls a command made as well as what it printed.
/// </summary>
public sealed class FakeDriveApi : IDriveApi, IDisposable
{
    public List<string> Calls { get; } = [];

    public List<MountInfo> Mounts { get; } = [];

    public Dictionary<MountId, List<MemberInfo>> Members { get; } = [];

    public Dictionary<NodeId, NodeInfo> Nodes { get; } = [];

    public int PageSize { get; set; } = DriveLimits.PageSize;

    public List<int?> RequestedLimits { get; } = [];

    public Func<LoginRequest, TokenResponse>? OnLogin { get; set; }

    public Func<RegisterDeviceRequest, RegisterDeviceResponse>? OnRegister { get; set; }

    public Exception? FailLogoutWith { get; set; }

    public Exception? FailEverythingWith { get; set; }

    public bool Disposed { get; private set; }

    public LoginRequest? LastLogin { get; private set; }

    public CreateUserRequest? LastCreateUser { get; private set; }

    public UpdateNodeRequest? LastUpdate { get; private set; }

    public MountInfo AddMount(string name, MountRole role = MountRole.Owner)
    {
        var mount = Samples.Mount(name, role);
        Mounts.Add(mount);
        Nodes[mount.RootNodeId] = Samples.Folder(mount, null, "/", mount.RootNodeId);
        return mount;
    }

    public NodeInfo AddFolder(MountInfo mount, NodeInfo parent, string name) => Add(Samples.Folder(mount, parent.Id, name));

    public NodeInfo AddFile(MountInfo mount, NodeInfo parent, string name, long size = 10) => Add(Samples.File(mount, parent.Id, name, size));

    public NodeInfo Root(MountInfo mount) => Nodes[mount.RootNodeId];

    public void Dispose() => Disposed = true;

    private NodeInfo Add(NodeInfo node)
    {
        Nodes[node.Id] = node;
        return node;
    }

    private void Record(string name)
    {
        Calls.Add(name);
        if (FailEverythingWith is not null)
        {
            throw FailEverythingWith;
        }
    }

    public Task<TokenResponse> LoginAsync(LoginRequest request, CancellationToken cancellationToken)
    {
        Record(nameof(LoginAsync));
        LastLogin = request;
        return Task.FromResult(OnLogin?.Invoke(request) ?? Samples.Tokens("login-access", "login-refresh", device: request.DeviceId));
    }

    public Task<RegisterDeviceResponse> RegisterDeviceAsync(RegisterDeviceRequest request, CancellationToken cancellationToken)
    {
        Record(nameof(RegisterDeviceAsync));
        var response = OnRegister?.Invoke(request) ?? new RegisterDeviceResponse(
            new DeviceInfo(request.DeviceId, request.Name, request.Platform, Samples.Now, null),
            Samples.Tokens("device-access", "device-refresh", device: request.DeviceId));
        return Task.FromResult(response);
    }

    public Task LogoutAsync(LogoutRequest request, CancellationToken cancellationToken)
    {
        Record(nameof(LogoutAsync));
        return FailLogoutWith is null ? Task.CompletedTask : Task.FromException(FailLogoutWith);
    }

    public Task<WhoAmIResponse> WhoAmIAsync(CancellationToken cancellationToken)
    {
        Record(nameof(WhoAmIAsync));
        return Task.FromResult(new WhoAmIResponse(UserId.New(), "me@example.com", false, DeviceId.New()));
    }

    public Task<UserInfo> CreateUserAsync(CreateUserRequest request, CancellationToken cancellationToken)
    {
        Record(nameof(CreateUserAsync));
        LastCreateUser = request;
        return Task.FromResult(new UserInfo(UserId.New(), request.Email, request.IsAdmin, Samples.Now));
    }

    public Task<MountInfo> CreateMountAsync(CreateMountRequest request, CancellationToken cancellationToken)
    {
        Record(nameof(CreateMountAsync));
        var mount = new MountInfo(request.Id, request.Name, NodeId.New(), MountRole.Owner, 0, Samples.Now);
        Mounts.Add(mount);
        return Task.FromResult(mount);
    }

    public Task<MountList> ListMountsAsync(CancellationToken cancellationToken)
    {
        Record(nameof(ListMountsAsync));
        return Task.FromResult(new MountList(Mounts.ToList()));
    }

    public Task<MemberList> ListMembersAsync(MountId mountId, CancellationToken cancellationToken)
    {
        Record(nameof(ListMembersAsync));
        return Task.FromResult(new MemberList(Members.GetValueOrDefault(mountId) ?? []));
    }

    public Task<MemberInfo> ShareMountAsync(MountId mountId, ShareMountRequest request, CancellationToken cancellationToken)
    {
        Record($"{nameof(ShareMountAsync)}:{request.Email}:{request.Role}");
        var member = new MemberInfo(UserId.New(), request.Email, request.Role);
        if (!Members.TryGetValue(mountId, out var list))
        {
            Members[mountId] = list = [];
        }

        list.Add(member);
        return Task.FromResult(member);
    }

    public Task RemoveMemberAsync(MountId mountId, UserId userId, CancellationToken cancellationToken)
    {
        Record(nameof(RemoveMemberAsync));
        Members[mountId].RemoveAll(m => m.UserId == userId);
        return Task.CompletedTask;
    }

    public Task<NodeInfo> CreateNodeAsync(MountId mountId, CreateNodeRequest request, CancellationToken cancellationToken)
    {
        Record($"{nameof(CreateNodeAsync)}:{request.Name}");
        var node = new NodeInfo(request.Id, mountId, request.ParentId, request.Name, request.Kind, null, Samples.Now);
        Nodes[node.Id] = node;
        return Task.FromResult(node);
    }

    public Task<NodeInfo> GetNodeAsync(NodeId nodeId, CancellationToken cancellationToken)
    {
        Record(nameof(GetNodeAsync));
        return Nodes.TryGetValue(nodeId, out var node)
            ? Task.FromResult(node)
            : Task.FromException<NodeInfo>(new DriveApiException(ApiProblem.For(ErrorCodes.NotFound)));
    }

    public Task<NodePage> ListChildrenAsync(NodeId nodeId, string? cursor, int? limit, CancellationToken cancellationToken)
    {
        Record(nameof(ListChildrenAsync));
        RequestedLimits.Add(limit);

        var children = Nodes.Values.Where(n => n.ParentId == nodeId).OrderBy(n => n.Name, StringComparer.Ordinal).ToList();
        var skip = cursor is null ? 0 : int.Parse(cursor, System.Globalization.CultureInfo.InvariantCulture);
        var take = Math.Min(limit ?? PageSize, PageSize);
        var items = children.Skip(skip).Take(take).ToList();
        var next = skip + items.Count < children.Count ? (skip + items.Count).ToString(System.Globalization.CultureInfo.InvariantCulture) : null;
        return Task.FromResult(new NodePage(items, next));
    }

    public Task<NodeInfo> UpdateNodeAsync(NodeId nodeId, UpdateNodeRequest request, CancellationToken cancellationToken)
    {
        Record(nameof(UpdateNodeAsync));
        LastUpdate = request;
        var node = Nodes[nodeId] with { Name = request.Name ?? Nodes[nodeId].Name, ParentId = request.ParentId ?? Nodes[nodeId].ParentId };
        Nodes[nodeId] = node;
        return Task.FromResult(node);
    }

    public Task DeleteNodeAsync(NodeId nodeId, CancellationToken cancellationToken) => DeleteNodeAsync(nodeId, new DeleteNodeRequest(true), cancellationToken);

    public Task DeleteNodeAsync(NodeId nodeId, DeleteNodeRequest request, CancellationToken cancellationToken)
    {
        Record(nameof(DeleteNodeAsync));
        LastDelete = request;
        Nodes.Remove(nodeId);
        return Task.CompletedTask;
    }

    public Task UnlockAsync(NodeId nodeId, CancellationToken cancellationToken)
    {
        Record($"{nameof(UnlockAsync)}:{nodeId}");
        return Task.CompletedTask;
    }

    // Upload

    public HashSet<ContentHash> StoredChunks { get; } = [];

    public Dictionary<ContentHash, int> UploadedPayloadSizes { get; } = [];

    public List<int> PackCounts { get; } = [];

    public bool FailCommit { get; set; }

    public Dictionary<ContentHash, byte[]> ChunkData { get; } = [];

    public Dictionary<VersionId, VersionChunkList> VersionChunks { get; } = [];

    /// <summary>Changes the bytes a download returns for a chunk, to simulate corruption.</summary>
    public Func<ContentHash, byte[], byte[]>? CorruptChunk { get; set; }

    public List<NodeId> HeldLeases { get; } = [];

    private readonly Dictionary<UploadSessionId, (NodeId Node, DeclareIntentRequest Request)> _sessions = [];

    public Task<LeaseInfo> RequestLeaseAsync(NodeId nodeId, CancellationToken cancellationToken)
    {
        Record(nameof(RequestLeaseAsync));
        HeldLeases.Add(nodeId);
        return Task.FromResult(new LeaseInfo(nodeId, DeviceId.New(), LeaseState.Held, Samples.Now.AddHours(1), Nodes[nodeId].Version, null));
    }

    public Task ReleaseLeaseAsync(NodeId nodeId, CancellationToken cancellationToken)
    {
        Record(nameof(ReleaseLeaseAsync));
        HeldLeases.Remove(nodeId);
        return Task.CompletedTask;
    }

    public Task<DeclareIntentResponse> DeclareIntentAsync(NodeId nodeId, DeclareIntentRequest request, CancellationToken cancellationToken)
    {
        Record(nameof(DeclareIntentAsync));
        _sessions[request.UploadSessionId] = (nodeId, request);
        var missing = request.Chunks.Select(c => c.Hash).Where(h => !StoredChunks.Contains(h)).Distinct().ToList();
        return Task.FromResult(new DeclareIntentResponse(request.UploadSessionId, Samples.Now.AddHours(24), missing));
    }

    public async Task<ChunkUploadResponse> UploadChunksAsync(UploadSessionId uploadSessionId, Stream pack, CancellationToken cancellationToken)
    {
        Record(nameof(UploadChunksAsync));
        var stored = new List<ContentHash>();
        var count = 0;
        await foreach (var entry in ChunkPackReader.ReadAsync(pack, cancellationToken))
        {
            if (StoredChunks.Add(entry.Hash))
            {
                stored.Add(entry.Hash);
                UploadedPayloadSizes[entry.Hash] = entry.Payload.Length;
                ChunkData[entry.Hash] = entry.Payload.ToArray();
            }

            count++;
        }

        PackCounts.Add(count);
        return new ChunkUploadResponse(stored, [], []);
    }

    public Task<CommitUploadResponse> CommitUploadAsync(UploadSessionId uploadSessionId, CancellationToken cancellationToken)
    {
        Record(nameof(CommitUploadAsync));
        if (FailCommit)
        {
            return Task.FromException<CommitUploadResponse>(new DriveApiException(ApiProblem.For(ErrorCodes.VersionConflict)));
        }

        var (node, request) = _sessions[uploadSessionId];
        var number = (Nodes[node].Version?.Number ?? 0) + 1;
        var version = new VersionInfo(VersionId.New(), node, number, request.Hash, request.Size, DeviceId.New(), Samples.Now);
        Nodes[node] = Nodes[node] with { Version = version };
        VersionChunks[version.Id] = new VersionChunkList(version.Id, node, Nodes[node].MountId, request.Hash, request.Size, request.Chunks);
        return Task.FromResult(new CommitUploadResponse(Nodes[node], version));
    }

    public List<UploadSessionId> Aborted { get; } = [];

    public Task AbortUploadAsync(UploadSessionId uploadSessionId, CancellationToken cancellationToken)
    {
        Record(nameof(AbortUploadAsync));
        Aborted.Add(uploadSessionId);
        return Task.CompletedTask;
    }

    public Task<TokenResponse> RefreshAsync(RefreshRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task<DeviceList> ListDevicesAsync(CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task<MountInfo> GetMountAsync(MountId mountId, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task<ChangePage> GetChangesAsync(MountId mountId, long since, int? limit, CancellationToken cancellationToken) => throw new NotSupportedException();

    /// <summary>What the CLI sent with the last delete.</summary>
    public DeleteNodeRequest? LastDelete { get; private set; }

    public Task<RenewLeaseItem> RenewLeaseAsync(NodeId nodeId, RenewLeaseRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task<BatchRenewResponse> RenewLeasesAsync(MountId mountId, BatchRenewRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task<BatchLeaseResponse> RequestLeasesAsync(MountId mountId, BatchLeaseRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task<UploadStatus> GetUploadAsync(UploadSessionId uploadSessionId, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task<VersionChunkList> GetVersionChunksAsync(VersionId versionId, CancellationToken cancellationToken)
    {
        Record(nameof(GetVersionChunksAsync));
        return Task.FromResult(VersionChunks[versionId]);
    }

    public Task<Stream> OpenChunkAsync(MountId mountId, ContentHash hash, CancellationToken cancellationToken)
    {
        Record(nameof(OpenChunkAsync));
        var data = ChunkData[hash];
        return Task.FromResult<Stream>(new MemoryStream(CorruptChunk?.Invoke(hash, data) ?? data));
    }

    // Batch routes, composed from the single-item calls above so the two paths cannot drift apart.

    public async Task<BatchCreateNodesResponse> CreateNodesAsync(MountId mountId, BatchCreateNodesRequest request, CancellationToken cancellationToken)
    {
        var items = new List<BatchCreateNodeItem>();
        foreach (var item in request.Items)
        {
            try
            {
                items.Add(new BatchCreateNodeItem(item.Id, await CreateNodeAsync(mountId, item, cancellationToken), null));
            }
            catch (DriveApiException ex)
            {
                items.Add(new BatchCreateNodeItem(item.Id, null, ex.Code));
            }
        }

        return new BatchCreateNodesResponse(items);
    }

    public async Task<BatchDeclareIntentsResponse> DeclareIntentsAsync(MountId mountId, BatchDeclareIntentsRequest request, CancellationToken cancellationToken)
    {
        var results = new List<BatchIntentResult>();
        var missing = new List<ContentHash>();
        foreach (var item in request.Items)
        {
            try
            {
                if (item.Create is { } create)
                {
                    try
                    {
                        await CreateNodeAsync(mountId, new CreateNodeRequest(item.NodeId, create.ParentId, create.Name, NodeKind.File), cancellationToken);
                    }
                    catch (DriveApiException ex) when (ex.Code == ErrorCodes.AlreadyExists)
                    {
                        // The node is already there; the create part of the item has nothing to do.
                    }
                }

                var lease = await RequestLeaseAsync(item.NodeId, cancellationToken);
                var intent = await DeclareIntentAsync(
                    item.NodeId,
                    new DeclareIntentRequest(item.UploadSessionId, item.BaseVersion, item.Hash, item.Size, item.Chunks),
                    cancellationToken);
                missing.AddRange(intent.MissingChunks.Where(h => !missing.Contains(h)));
                results.Add(new BatchIntentResult(item.UploadSessionId, item.NodeId, intent.ExpiresAt, lease with { State = LeaseState.Declared }, null));
            }
            catch (DriveApiException ex)
            {
                results.Add(new BatchIntentResult(item.UploadSessionId, item.NodeId, null, null, ex.Code));
            }
        }

        return new BatchDeclareIntentsResponse(results, missing);
    }

    public async Task<BatchCommitResponse> CommitUploadsAsync(MountId mountId, BatchCommitRequest request, CancellationToken cancellationToken)
    {
        var items = new List<BatchCommitItem>();
        foreach (var id in request.UploadSessionIds)
        {
            try
            {
                var result = await CommitUploadAsync(id, cancellationToken);
                if (request.ReleaseLeases)
                {
                    await ReleaseLeaseAsync(result.Node.Id, cancellationToken);
                }

                items.Add(new BatchCommitItem(id, result, null, null));
            }
            catch (DriveApiException ex)
            {
                items.Add(new BatchCommitItem(id, null, ex.Code, ex.Problem.MissingChunks));
            }
        }

        return new BatchCommitResponse(items);
    }

    public async Task<MountChunkUploadResponse> UploadMountChunksAsync(MountId mountId, Stream pack, CancellationToken cancellationToken)
    {
        Record(nameof(UploadMountChunksAsync));
        var stored = new List<ContentHash>();
        var already = new List<ContentHash>();
        var count = 0;
        await foreach (var entry in ChunkPackReader.ReadAsync(pack, cancellationToken))
        {
            if (StoredChunks.Add(entry.Hash))
            {
                stored.Add(entry.Hash);
                UploadedPayloadSizes[entry.Hash] = entry.Payload.Length;
                ChunkData[entry.Hash] = entry.Payload.ToArray();
            }
            else
            {
                already.Add(entry.Hash);
            }

            count++;
        }

        PackCounts.Add(count);
        return new MountChunkUploadResponse(stored, already);
    }

}
