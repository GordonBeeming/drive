using System.Security.Cryptography;
using System.Text.Json;
using Drive.Contracts;
using Drive.Contracts.Auth;
using Drive.Contracts.Client;
using Drive.Contracts.Errors;
using Drive.Contracts.Mounts;
using Drive.Contracts.Nodes;
using Drive.Contracts.Sync;
using Drive.Sync.Chunking;

namespace Drive.Sync.Tests.Fakes;

/// <summary>
/// An in-memory stand-in for the API that enforces the rules the engine depends on: one lease holder per file,
/// intents that block other devices, version numbers checked on intent and commit, a missing-chunk answer per
/// intent, a numbered change feed with a prunable start, and the request size limits. It counts the bytes it receives
/// so tests can assert how much a change cost.
/// </summary>
public sealed class FakeDriveServer
{
    private readonly object _gate = new();
    private readonly Dictionary<MountId, FakeMount> _mounts = [];

    /// <summary>Called at the start of every API call with the call's name; may delay or fail it.</summary>
    public Func<DeviceId, string, CancellationToken, Task>? Hook { get; set; }

    /// <summary>
    /// Called after a batch commit has been applied and before its answer goes back: a test holds the answer there, as a
    /// slow network would, while other things happen on the server.
    /// </summary>
    public Func<DeviceId, string, CancellationToken, Task>? AfterHook { get; set; }

    /// <summary>When set, every call fails as if the network were down.</summary>
    public bool Offline { get; set; }

    /// <summary>How long an empty change feed request is held open.</summary>
    public int LongPollMilliseconds { get; set; } = 100;

    /// <summary>When set, chunk downloads return bytes flipped in one place.</summary>
    public bool CorruptChunkDownloads { get; set; }

    /// <summary>When set, the next commit succeeds on the server but the response never reaches the client.</summary>
    public bool LoseNextCommitResponse { get; set; }

    internal bool TakeLoseCommitResponse()
    {
        lock (_gate)
        {
            var lose = LoseNextCommitResponse;
            LoseNextCommitResponse = false;
            return lose;
        }
    }

    private readonly Dictionary<string, int> _calls = [];

    /// <summary>When set, the next commit finds the session's chunks gone, as if the store had lost them.</summary>
    public bool DropChunksBeforeNextCommit { get; set; }

    internal bool TakeDropChunks()
    {
        lock (_gate)
        {
            var drop = DropChunksBeforeNextCommit;
            DropChunksBeforeNextCommit = false;
            return drop;
        }
    }

    /// <summary>How many requests of each kind reached the server. A batch counts once, however many items it carries.</summary>
    public IReadOnlyDictionary<string, int> Calls
    {
        get
        {
            lock (_gate)
            {
                return new Dictionary<string, int>(_calls);
            }
        }
    }

    public int CallCount(string name) => Calls.GetValueOrDefault(name);

    /// <summary>Every request except the change feed's long polls.</summary>
    public int TotalRequests => Calls.Where(kv => kv.Key != nameof(IDriveApi.GetChangesAsync)).Sum(kv => kv.Value);

    internal void CountCall(string name)
    {
        lock (_gate)
        {
            _calls[name] = _calls.GetValueOrDefault(name) + 1;
        }
    }

    /// <summary>
    /// Whether a batch declare names the device it took a lease from. The real route has not always done so; a test
    /// turns it off to show the engine does not depend on it.
    /// </summary>
    public bool ReportPreviousHolder { get; set; }

    /// <summary>Adds <paramref name="count"/> empty files to a folder in one step, for tests that need a very wide folder.</summary>
    public void SeedManyEmptyFiles(MountId mount, string folder, int count)
    {
        lock (_gate)
        {
            var m = _mounts[mount];
            var actor = DeviceId.From(Guid.Empty);
            var parent = m.EnsureFolder(m.Nodes[m.RootId], folder, actor);
            for (var i = 0; i < count; i++)
            {
                var node = new FakeNode(NodeId.New(), parent.Id, $"file-{i:000000}.txt", NodeKind.File) { CreatedBy = actor };
                m.Nodes[node.Id] = node;
                m.Append(ChangeKind.NodeCreated, actor, node.Id, parent.Id, node.Name, NodeKind.File, null, null);
                var version = new VersionInfo(VersionId.New(), node.Id, 1, ContentHash.Compute([]), 0, actor, DateTimeOffset.UtcNow);
                node.Versions.Add(new FakeVersion(version, []));
                m.Append(ChangeKind.VersionCommitted, actor, node.Id, null, null, null, version, null);
            }
        }
    }

    /// <summary>The API's sibling-name key: form C, lower-cased invariantly, form C again. Two names with one key clash.</summary>
    public static string NameKey(string name) =>
        name.Normalize(System.Text.NormalizationForm.FormC).ToLowerInvariant().Normalize(System.Text.NormalizationForm.FormC);

    /// <summary>How long a lease lasts before the sweep may take it back. The real one is 24 hours.</summary>
    public TimeSpan LeaseLength { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>The server's sweep: takes back every held lease that has lapsed and says so on the feed, naming no device.</summary>
    public int SweepLapsedLeases(MountId mount)
    {
        lock (_gate)
        {
            var m = _mounts[mount];
            var lapsed = m.Leases.Where(kv => kv.Value.State == LeaseState.Held && kv.Value.ExpiresAt < DateTimeOffset.UtcNow).ToList();
            foreach (var (node, lease) in lapsed)
            {
                m.Leases.Remove(node);
                m.Append(ChangeKind.LeaseRevoked, DeviceId.From(Guid.Empty), node, null, null, null, null, lease.Device, m.LeaseGenerations.GetValueOrDefault(node));
            }

            return lapsed.Count;
        }
    }

    /// <summary>The largest request body the server accepts, as serialized JSON. The real limit is 8 MiB.</summary>
    public int RequestBodyLimit { get; set; } = DriveLimits.RequestMaxBytes;

    public int RefusedTooLarge { get; private set; }

    /// <summary>How long change feed answers are held back before they are returned, to simulate a feed that is behind.</summary>
    public TimeSpan FeedDelay { get; set; }

    private int _writesInFlight;

    /// <summary>The most mount writes (batches, deletes, renames, leases) the server had in flight at the same moment.</summary>
    public int MaxConcurrentWrites { get; private set; }

    internal IDisposable TrackWrite()
    {
        lock (_gate)
        {
            _writesInFlight++;
            MaxConcurrentWrites = Math.Max(MaxConcurrentWrites, _writesInFlight);
        }

        return new WriteScope(this);
    }

    private sealed class WriteScope(FakeDriveServer server) : IDisposable
    {
        public void Dispose()
        {
            lock (server._gate)
            {
                server._writesInFlight--;
            }
        }
    }

    internal void NoteTooLarge()
    {
        lock (_gate)
        {
            RefusedTooLarge++;
        }
    }

    /// <summary>When set, the next change feed page that has more than one change loses its first change.</summary>
    public bool DropFirstChangeOfNextPage { get; set; }

    internal bool TakeDropFirst()
    {
        lock (_gate)
        {
            var drop = DropFirstChangeOfNextPage;
            DropFirstChangeOfNextPage = false;
            return drop;
        }
    }

    /// <summary>Puts a revocation notice for a given lease generation on the feed without touching any lease, as a late or repeated notice looks.</summary>
    public void AnnounceRevocation(MountId mount, string path, DeviceId target, long generation)
    {
        lock (_gate)
        {
            var info = Find(mount, path) ?? throw new InvalidOperationException("No such file.");
            _mounts[mount].Append(ChangeKind.LeaseRevoked, DeviceId.From(Guid.NewGuid()), info.Id, null, null, null, null, target, generation);
        }
    }

    /// <summary>The server takes the lease from <paramref name="target"/> and says so on the feed, as the lease sweep does.</summary>
    public void ExpireLease(MountId mount, string path, DeviceId target)
    {
        lock (_gate)
        {
            var info = Find(mount, path) ?? throw new InvalidOperationException("No such file.");
            var m = _mounts[mount];
            m.Leases.Remove(info.Id);
            m.Append(ChangeKind.LeaseRevoked, DeviceId.From(Guid.Empty), info.Id, null, null, null, null, target, m.LeaseGenerations.GetValueOrDefault(info.Id));
        }
    }

    public long ChunkBytesReceived { get; private set; }

    public int ChunkUploadRequests { get; private set; }

    public int LargestChunkRequestBytes { get; private set; }

    public int ChunkFetches { get; private set; }

    public int IntentsDeclared { get; private set; }

    public int Commits { get; private set; }

    public int BatchLeaseCalls { get; private set; }

    public int LargestBatchLease { get; private set; }

    public MountInfo CreateMount(string name)
    {
        lock (_gate)
        {
            var mount = new FakeMount(MountId.New(), name);
            _mounts[mount.Id] = mount;
            return mount.Info();
        }
    }

    public IReadOnlyList<MountInfo> AllMounts()
    {
        lock (_gate)
        {
            return _mounts.Values.Select(m => m.Info()).ToList();
        }
    }

    public FakeDriveApi CreateClient(DeviceId device) => new(this, device);

    internal T WithMount<T>(MountId id, Func<FakeMount, T> work)
    {
        lock (_gate)
        {
            return work(_mounts.TryGetValue(id, out var mount) ? mount : throw Problem(ErrorCodes.NotFound));
        }
    }

    internal T WithNode<T>(NodeId id, Func<FakeMount, FakeNode, T> work)
    {
        lock (_gate)
        {
            foreach (var mount in _mounts.Values)
            {
                if (mount.Nodes.TryGetValue(id, out var node))
                {
                    return work(mount, node);
                }
            }

            throw Problem(ErrorCodes.NotFound);
        }
    }

    internal T WithSession<T>(UploadSessionId id, Func<FakeMount, FakeSession, T> work)
    {
        lock (_gate)
        {
            foreach (var mount in _mounts.Values)
            {
                if (mount.Sessions.TryGetValue(id, out var session))
                {
                    return work(mount, session);
                }
            }

            throw Problem(ErrorCodes.NotFound);
        }
    }

    internal T WithVersion<T>(VersionId id, Func<FakeMount, FakeVersion, T> work)
    {
        lock (_gate)
        {
            foreach (var mount in _mounts.Values)
            {
                var version = mount.Nodes.Values.SelectMany(n => n.Versions).FirstOrDefault(v => v.Info.Id == id);
                if (version is not null)
                {
                    return work(mount, version);
                }
            }

            throw Problem(ErrorCodes.NotFound);
        }
    }

    internal void Count(Action<FakeDriveServer> update)
    {
        lock (_gate)
        {
            update(this);
        }
    }

    internal void AddChunkBytes(long bytes, int requestBytes)
    {
        ChunkBytesReceived += bytes;
        ChunkUploadRequests++;
        LargestChunkRequestBytes = Math.Max(LargestChunkRequestBytes, requestBytes);
    }

    internal void NoteIntent() => IntentsDeclared++;

    internal void NoteCommit() => Commits++;

    internal void NoteFetch() => ChunkFetches++;

    internal void NoteBatch(int size)
    {
        BatchLeaseCalls++;
        LargestBatchLease = Math.Max(LargestBatchLease, size);
    }

    internal static DriveApiException Problem(string code, string? detail = null) => new(ApiProblem.For(code, detail));

    // ---- test helpers that look at the server directly ----

    public NodeInfo? Find(MountId mount, string path)
    {
        lock (_gate)
        {
            var m = _mounts[mount];
            var current = m.Nodes[m.RootId];
            if (path.Length > 0)
            {
                foreach (var segment in path.Split('/'))
                {
                    current = m.Nodes.Values.FirstOrDefault(n => n.ParentId == current.Id && n.Name == segment);
                    if (current is null)
                    {
                        return null;
                    }
                }
            }

            return current.Info(mount);
        }
    }

    public byte[]? ReadFile(MountId mount, string path)
    {
        lock (_gate)
        {
            var m = _mounts[mount];
            var info = Find(mount, path);
            if (info is null || info.Kind != NodeKind.File)
            {
                return null;
            }

            var node = m.Nodes[info.Id];
            if (node.Versions.Count == 0)
            {
                return [];
            }

            using var stream = new MemoryStream();
            foreach (var chunk in node.Versions[^1].Chunks)
            {
                stream.Write(m.Chunks[chunk.Hash]);
            }

            return stream.ToArray();
        }
    }

    public IReadOnlyList<string> AllPaths(MountId mount)
    {
        lock (_gate)
        {
            var m = _mounts[mount];
            string PathOf(FakeNode node)
            {
                if (node.ParentId is null)
                {
                    return string.Empty;
                }

                var parent = PathOf(m.Nodes[node.ParentId.Value]);
                return parent.Length == 0 ? node.Name : parent + "/" + node.Name;
            }

            return m.Nodes.Values.Where(n => n.ParentId is not null).Select(PathOf).OrderBy(p => p, StringComparer.Ordinal).ToList();
        }
    }

    public DeviceId? LeaseHolder(MountId mount, string path)
    {
        lock (_gate)
        {
            var info = Find(mount, path);
            return info is not null && _mounts[mount].Leases.TryGetValue(info.Id, out var lease) ? lease.Device : null;
        }
    }

    /// <summary>Whether <paramref name="device"/> holds the file's lease with an upload declared, the state in which another device is refused.</summary>
    public bool HasDeclaredUpload(MountId mount, string path, DeviceId device)
    {
        lock (_gate)
        {
            var info = Find(mount, path);
            return info is not null
                && _mounts[mount].Leases.TryGetValue(info.Id, out var lease)
                && lease.Device == device
                && lease.State == LeaseState.Declared;
        }
    }

    public int OpenSessions()
    {
        lock (_gate)
        {
            return _mounts.Values.SelectMany(m => m.Sessions.Values).Count(s => s.State == UploadState.Open);
        }
    }

    public long HeadSeq(MountId mount)
    {
        lock (_gate)
        {
            return _mounts[mount].Changes.Count == 0 ? 0 : _mounts[mount].Changes[^1].Seq;
        }
    }

    /// <summary>Forgets feed entries up to <paramref name="seq"/>, so clients behind it must list again.</summary>
    public void PruneChanges(MountId mount, long seq)
    {
        lock (_gate)
        {
            _mounts[mount].PrunedThrough = seq;
        }
    }

    /// <summary>Creates a file node that has no committed version yet, as the server does when another client starts an upload.</summary>
    public void SeedUncommittedFile(MountId mount, string path, DeviceId? device = null)
    {
        lock (_gate)
        {
            var m = _mounts[mount];
            var actor = device ?? DeviceId.From(Guid.Empty);
            var parent = m.Nodes[m.RootId];
            var segments = path.Split('/');
            for (var i = 0; i < segments.Length - 1; i++)
            {
                parent = m.EnsureFolder(parent, segments[i], actor);
            }

            var node = new FakeNode(NodeId.New(), parent.Id, segments[^1], NodeKind.File) { CreatedBy = actor };
            m.Nodes[node.Id] = node;
            m.Append(ChangeKind.NodeCreated, actor, node.Id, parent.Id, node.Name, NodeKind.File, null, null);
        }
    }

    /// <summary>Renames or moves a node as another client would; the new folder is created when it is missing.</summary>
    public void RenameNode(MountId mount, string path, string newPath)
    {
        lock (_gate)
        {
            var m = _mounts[mount];
            var actor = DeviceId.From(Guid.Empty);
            var node = FindNodeLocked(m, path) ?? throw new InvalidOperationException($"No node at {path}.");
            var parent = m.Nodes[m.RootId];
            var segments = newPath.Split('/');
            for (var i = 0; i < segments.Length - 1; i++)
            {
                parent = m.EnsureFolder(parent, segments[i], actor);
            }

            node.ParentId = parent.Id;
            node.Name = segments[^1];
            m.Append(ChangeKind.NodeUpdated, actor, node.Id, parent.Id, node.Name, null, null, null);
        }
    }

    /// <summary>Deletes a node as another client would.</summary>
    public void DeleteNode(MountId mount, string path)
    {
        lock (_gate)
        {
            var m = _mounts[mount];
            var node = FindNodeLocked(m, path) ?? throw new InvalidOperationException($"No node at {path}.");
            m.Nodes.Remove(node.Id);
            m.Leases.Remove(node.Id);
            m.Append(ChangeKind.NodeDeleted, DeviceId.From(Guid.Empty), node.Id, null, null, null, null, null);
        }
    }

    private static FakeNode? FindNodeLocked(FakeMount m, string path)
    {
        var current = m.Nodes[m.RootId];
        foreach (var segment in path.Split('/'))
        {
            var found = m.Nodes.Values.FirstOrDefault(n => n.ParentId == current.Id && n.Name == segment);
            if (found is null)
            {
                return null;
            }

            current = found;
        }

        return current;
    }

    /// <summary>Creates or replaces a file as if another client had uploaded it.</summary>
    public async Task SeedFileAsync(MountId mount, string path, byte[] content, DeviceId? device = null)
    {
        var chunks = await new FastCdcChunker().ChunkAsync(new MemoryStream(content), CancellationToken.None);
        lock (_gate)
        {
            var m = _mounts[mount];
            var actor = device ?? DeviceId.From(Guid.Empty);
            var parent = m.Nodes[m.RootId];
            var segments = path.Split('/');
            for (var i = 0; i < segments.Length - 1; i++)
            {
                parent = m.EnsureFolder(parent, segments[i], actor);
            }

            var name = segments[^1];
            var node = m.Nodes.Values.FirstOrDefault(n => n.ParentId == parent.Id && n.Name == name);
            if (node is null)
            {
                node = new FakeNode(NodeId.New(), parent.Id, name, NodeKind.File) { CreatedBy = actor };
                m.Nodes[node.Id] = node;
                m.Append(ChangeKind.NodeCreated, actor, node.Id, parent.Id, name, NodeKind.File, null, null);
            }

            foreach (var span in chunks.Chunks)
            {
                m.Chunks[span.Hash] = content.AsSpan((int)span.Offset, span.Length).ToArray();
            }

            var version = new VersionInfo(
                VersionId.New(), node.Id, node.Versions.Count + 1, chunks.Hash, chunks.Size, actor, DateTimeOffset.UtcNow);
            node.Versions.Add(new FakeVersion(version, chunks.Chunks.Select(c => new ChunkRef(c.Hash, c.Length)).ToList()));
            m.Append(ChangeKind.VersionCommitted, actor, node.Id, null, null, null, version, null);
        }
    }
}

public sealed class FakeNode(NodeId id, NodeId? parentId, string name, NodeKind kind)
{
    public NodeId Id { get; } = id;

    public NodeId? ParentId { get; set; } = parentId;

    public string Name { get; set; } = name;

    public NodeKind Kind { get; } = kind;

    public List<FakeVersion> Versions { get; } = [];

    /// <summary>The device that made the node, which alone may lease it while it has no version, as the API rules.</summary>
    public DeviceId? CreatedBy { get; set; }

    public NodeInfo Info(MountId mount) =>
        new(Id, mount, ParentId, Name, Kind, Versions.Count == 0 ? null : Versions[^1].Info, DateTimeOffset.UtcNow);
}

public sealed record FakeVersion(VersionInfo Info, List<ChunkRef> Chunks);

public sealed class FakeLease
{
    public DeviceId Device { get; set; }

    public LeaseState State { get; set; }

    public DateTimeOffset ExpiresAt { get; set; }

    /// <summary>The upload this lease was declared for; a commit of any other session is refused, as the API does.</summary>
    public UploadSessionId? Session { get; set; }
}

public sealed class FakeSession
{
    public UploadSessionId Id { get; init; }

    public NodeId NodeId { get; init; }

    public DeviceId Device { get; init; }

    public DeclareIntentRequest Request { get; init; } = null!;

    public UploadState State { get; set; }

    public VersionInfo? Committed { get; set; }
}

public sealed class FakeMount(MountId id, string name)
{
    private readonly List<TaskCompletionSource> _waiters = [];

    public MountId Id { get; } = id;

    public string Name { get; } = name;

    public NodeId RootId { get; } = NodeId.New();

    public Dictionary<NodeId, FakeNode> Nodes { get; } = new() { };

    public Dictionary<NodeId, long> LeaseGenerations { get; } = [];

    public Dictionary<UploadSessionId, (DeviceId? PreviousHolder, long Generation)> DeclaredLeases { get; } = [];

    public Dictionary<ContentHash, byte[]> Chunks { get; } = [];

    public Dictionary<NodeId, FakeLease> Leases { get; } = [];

    public Dictionary<UploadSessionId, FakeSession> Sessions { get; } = [];

    public List<Change> Changes { get; } = [];

    public long PrunedThrough { get; set; }

    public FakeNode Root
    {
        get
        {
            if (!Nodes.TryGetValue(RootId, out var root))
            {
                root = new FakeNode(RootId, null, string.Empty, NodeKind.Folder);
                Nodes[RootId] = root;
            }

            return root;
        }
    }

    public MountInfo Info(MountRole role = MountRole.Owner) =>
        new(Id, Name, Root.Id, role, Changes.Count == 0 ? 0 : Changes[^1].Seq, DateTimeOffset.UtcNow);

    public FakeNode EnsureFolder(FakeNode parent, string name, DeviceId actor)
    {
        var existing = Nodes.Values.FirstOrDefault(n => n.ParentId == parent.Id && n.Name == name);
        if (existing is not null)
        {
            return existing;
        }

        var node = new FakeNode(NodeId.New(), parent.Id, name, NodeKind.Folder);
        Nodes[node.Id] = node;
        Append(ChangeKind.NodeCreated, actor, node.Id, parent.Id, name, NodeKind.Folder, null, null);
        return node;
    }

    public void Append(
        ChangeKind kind, DeviceId origin, NodeId? node, NodeId? parent, string? name, NodeKind? nodeKind, VersionInfo? version, DeviceId? target,
        long? leaseGeneration = null)
    {
        var seq = Changes.Count == 0 ? 1 : Changes[^1].Seq + 1;
        Changes.Add(new Change(seq, kind, node, parent, name, nodeKind, version, origin, target, DateTimeOffset.UtcNow, leaseGeneration));
        foreach (var waiter in _waiters.ToList())
        {
            waiter.TrySetResult();
        }

        _waiters.Clear();
    }

    public Task WaitForChangeAsync()
    {
        var waiter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _waiters.Add(waiter);
        return waiter.Task;
    }
}

/// <summary>One device's view of a <see cref="FakeDriveServer"/>.</summary>
public sealed class FakeDriveApi(FakeDriveServer server, DeviceId device) : IDriveApi
{
    /// <summary>The role this device has in every mount; a Reader cannot write or take leases.</summary>
    public MountRole Role { get; set; } = MountRole.Owner;

    private void RequireWriter()
    {
        if (Role == MountRole.Reader)
        {
            throw FakeDriveServer.Problem(ErrorCodes.InsufficientRole, "Your role in this mount does not allow this.");
        }
    }


    public DeviceId Device { get; } = device;

    // The batch routes are composed from the single-item logic; those inner calls are not requests of their own.
    private static readonly AsyncLocal<bool> InsideBatch = new();

    private sealed class BatchScope : IDisposable
    {
        public BatchScope() => InsideBatch.Value = true;

        public void Dispose() => InsideBatch.Value = false;
    }

    private void EnforceBodyLimit(int bytes)
    {
        if (bytes > server.RequestBodyLimit)
        {
            server.NoteTooLarge();
            throw FakeDriveServer.Problem(ErrorCodes.LimitExceeded, "The request body is too large.");
        }
    }

    private async Task EnterAsync(string call, CancellationToken ct)
    {
        if (!InsideBatch.Value)
        {
            server.CountCall(call);
        }

        ct.ThrowIfCancellationRequested();
        if (server.Offline)
        {
            throw new HttpRequestException("The fake server is offline.");
        }

        if (server.Hook is { } hook)
        {
            await hook(Device, call, ct).ConfigureAwait(false);
        }
    }

    public async Task<WhoAmIResponse> WhoAmIAsync(CancellationToken cancellationToken)
    {
        await EnterAsync(nameof(WhoAmIAsync), cancellationToken);
        return new WhoAmIResponse(UserId.New(), "user@example.test", false, Device);
    }

    public async Task<MountInfo> GetMountAsync(MountId mountId, CancellationToken cancellationToken)
    {
        await EnterAsync(nameof(GetMountAsync), cancellationToken);
        return server.WithMount(mountId, m => m.Info(Role));
    }

    public async Task<MountList> ListMountsAsync(CancellationToken cancellationToken)
    {
        await EnterAsync(nameof(ListMountsAsync), cancellationToken);
        return new MountList(server.AllMounts());
    }

    public async Task<NodeInfo> CreateNodeAsync(MountId mountId, CreateNodeRequest request, CancellationToken cancellationToken)
    {
        await EnterAsync(nameof(CreateNodeAsync), cancellationToken);
        RequireWriter();
        return server.WithMount(mountId, m =>
        {
            if (!m.Nodes.TryGetValue(request.ParentId, out var parent) || parent.Kind != NodeKind.Folder)
            {
                throw FakeDriveServer.Problem(ErrorCodes.NotFound);
            }

            if (m.Nodes.TryGetValue(request.Id, out var existing))
            {
                if (existing.ParentId == request.ParentId && existing.Name == request.Name && existing.Kind == request.Kind)
                {
                    return existing.Info(mountId);
                }

                throw FakeDriveServer.Problem(ErrorCodes.AlreadyExists);
            }

            if (m.Nodes.Values.Any(n => n.ParentId == request.ParentId && FakeDriveServer.NameKey(n.Name) == FakeDriveServer.NameKey(request.Name)))
            {
                throw FakeDriveServer.Problem(ErrorCodes.NameConflict);
            }

            var node = new FakeNode(request.Id, request.ParentId, request.Name, request.Kind) { CreatedBy = Device };
            m.Nodes[node.Id] = node;
            m.Append(ChangeKind.NodeCreated, Device, node.Id, node.ParentId, node.Name, node.Kind, null, null);
            return node.Info(mountId);
        });
    }

    public async Task<NodeInfo> GetNodeAsync(NodeId nodeId, CancellationToken cancellationToken)
    {
        await EnterAsync(nameof(GetNodeAsync), cancellationToken);
        return server.WithNode(nodeId, (m, n) => n.Info(m.Id));
    }

    public async Task<NodePage> ListChildrenAsync(NodeId nodeId, string? cursor, int? limit, CancellationToken cancellationToken)
    {
        await EnterAsync(nameof(ListChildrenAsync), cancellationToken);
        return server.WithNode(nodeId, (m, n) =>
        {
            var size = Math.Min(limit ?? DriveLimits.PageSize, DriveLimits.PageSize);
            var all = m.Nodes.Values.Where(c => c.ParentId == n.Id).OrderBy(c => c.Name, StringComparer.Ordinal).ToList();
            var start = cursor is null ? 0 : int.Parse(cursor, System.Globalization.CultureInfo.InvariantCulture);
            var items = all.Skip(start).Take(size).Select(c => c.Info(m.Id)).ToList();
            var next = start + items.Count < all.Count ? (start + items.Count).ToString(System.Globalization.CultureInfo.InvariantCulture) : null;
            return new NodePage(items, next);
        });
    }

    public async Task<NodeInfo> UpdateNodeAsync(NodeId nodeId, UpdateNodeRequest request, CancellationToken cancellationToken)
    {
        await EnterAsync(nameof(UpdateNodeAsync), cancellationToken);
        RequireWriter();
        return server.WithNode(nodeId, (m, n) =>
        {
            var parent = request.ParentId ?? n.ParentId;
            var name = request.Name ?? n.Name;
            if (m.Nodes.Values.Any(c => c.Id != n.Id && c.ParentId == parent && FakeDriveServer.NameKey(c.Name) == FakeDriveServer.NameKey(name)))
            {
                throw FakeDriveServer.Problem(ErrorCodes.NameConflict);
            }

            if (parent != n.ParentId || name != n.Name)
            {
                n.ParentId = parent;
                n.Name = name;
                m.Append(ChangeKind.NodeUpdated, Device, n.Id, parent, name, null, null, null);
            }

            return n.Info(m.Id);
        });
    }

    public async Task DeleteNodeAsync(NodeId nodeId, DeleteNodeRequest request, CancellationToken cancellationToken)
    {
        await EnterAsync(nameof(DeleteNodeAsync), cancellationToken);
        RequireWriter();
        DeleteChecked(nodeId, request);
    }

    /// <summary>A delete by a device that has seen everything on the server, for tests where another device removes a node.</summary>
    public async Task DeleteSeeingEverythingAsync(NodeId nodeId)
    {
        await EnterAsync(nameof(DeleteNodeAsync), CancellationToken.None);
        DeleteChecked(nodeId, null);
    }

    private void DeleteChecked(NodeId nodeId, DeleteNodeRequest? request)
    {
        try
        {
            server.WithNode(nodeId, (m, n) =>
            {
                var below = new List<FakeNode>();
                void Collect(NodeId id)
                {
                    foreach (var child in m.Nodes.Values.Where(c => c.ParentId == id).ToList())
                    {
                        below.Add(child);
                        Collect(child.Id);
                    }
                }

                Collect(n.Id);
                static long VersionOf(FakeNode node) => node.Versions.Count == 0 ? 0 : node.Versions[^1].Info.Number;

                if (request is not null)
                {
                    if (n.Kind == NodeKind.File)
                    {
                        if (request.ExpectedVersion is not { } expected)
                        {
                            throw FakeDriveServer.Problem(ErrorCodes.InvalidRequest);
                        }

                        if (expected != VersionOf(n))
                        {
                            throw FakeDriveServer.Problem(ErrorCodes.VersionConflict);
                        }
                    }
                    else if (below.Count > 0 && !request.Recursive)
                    {
                        throw FakeDriveServer.Problem(ErrorCodes.NotEmpty);
                    }
                    else if (request.Recursive)
                    {
                        if (request.ExpectedDescendantCount is not { } count || request.ExpectedSubtreeDigest is not { } digest)
                        {
                            throw FakeDriveServer.Problem(ErrorCodes.InvalidRequest);
                        }

                        if (count != below.Count || digest != SubtreeDigest.Compute(below.Select(b => (b.Id, b.Kind == NodeKind.File ? VersionOf(b) : 0L))))
                        {
                            throw FakeDriveServer.Problem(ErrorCodes.SubtreeChanged);
                        }
                    }
                }

                foreach (var id in below.Select(b => b.Id).Append(n.Id))
                {
                    m.Nodes.Remove(id);
                    m.Leases.Remove(id);
                }

                m.Append(ChangeKind.NodeDeleted, Device, n.Id, null, null, null, null, null);
                return 0;
            });
        }
        catch (DriveApiException ex) when (ex.Code == ErrorCodes.NotFound)
        {
            // Deleting what is already gone succeeds.
        }
    }

    public async Task<RenewLeaseItem> RenewLeaseAsync(NodeId nodeId, RenewLeaseRequest request, CancellationToken cancellationToken)
    {
        await EnterAsync(nameof(RenewLeaseAsync), cancellationToken);
        RequireWriter();
        return server.WithNode(nodeId, (m, n) => Renew(m, n.Id, request.Generation));
    }

    public async Task<BatchRenewResponse> RenewLeasesAsync(MountId mountId, BatchRenewRequest request, CancellationToken cancellationToken)
    {
        await EnterAsync(nameof(RenewLeasesAsync), cancellationToken);
        RequireWriter();
        if (request.Items.Count > DriveLimits.LeaseBatchMax)
        {
            throw FakeDriveServer.Problem(ErrorCodes.LimitExceeded);
        }

        server.Count(s => s.NoteBatch(request.Items.Count));
        return server.WithMount(mountId, m => new BatchRenewResponse(request.Items.Select(i => Renew(m, i.NodeId, i.Generation)).ToList()));
    }

    private RenewLeaseItem Renew(FakeMount m, NodeId id, long generation)
    {
        if (!m.Nodes.TryGetValue(id, out var node) || node.Kind != NodeKind.File)
        {
            return new RenewLeaseItem(id, null, ErrorCodes.NotFound);
        }

        var current = m.LeaseGenerations.GetValueOrDefault(id);
        if (!m.Leases.TryGetValue(id, out var lease))
        {
            return new RenewLeaseItem(id, null, current == 0 ? ErrorCodes.LeaseNotHeld : ErrorCodes.LeaseLapsed, null, current);
        }

        if (lease.Device != Device)
        {
            return new RenewLeaseItem(id, null, ErrorCodes.LeaseTaken, lease.Device, current);
        }

        if (current != generation)
        {
            return new RenewLeaseItem(id, null, ErrorCodes.LeaseStale, lease.Device, current);
        }

        if (lease.State == LeaseState.Held)
        {
            lease.ExpiresAt = DateTimeOffset.UtcNow + server.LeaseLength;
        }

        return new RenewLeaseItem(
            id, new LeaseInfo(id, Device, lease.State, lease.ExpiresAt, node.Versions.Count == 0 ? null : node.Versions[^1].Info, null, current), null, Device, current);
    }

    public async Task<ChangePage> GetChangesAsync(MountId mountId, long since, int? limit, CancellationToken cancellationToken)
    {
        await EnterAsync(nameof(GetChangesAsync), cancellationToken);
        Task? wait = null;
        var page = server.WithMount(mountId, m =>
        {
            var headNow = m.Changes.Count == 0 ? 0 : m.Changes[^1].Seq;
            if (since < m.PrunedThrough || since > headNow)
            {
                throw FakeDriveServer.Problem(ErrorCodes.CursorTooOld);
            }

            var size = Math.Min(limit ?? DriveLimits.PageSize, DriveLimits.PageSize);
            var items = m.Changes.Where(c => c.Seq > since).Take(size).ToList();
            if (items.Count > 1 && server.TakeDropFirst())
            {
                items.RemoveAt(0);
            }

            var head = m.Changes.Count == 0 ? 0 : m.Changes[^1].Seq;
            if (items.Count == 0)
            {
                wait = m.WaitForChangeAsync();
                return new ChangePage([], since, head, false);
            }

            return new ChangePage(items, items[^1].Seq, head, items[^1].Seq < head);
        });

        if (wait is null)
        {
            await DelayFeedAsync(cancellationToken);
            return page;
        }

        try
        {
            await wait.WaitAsync(TimeSpan.FromMilliseconds(server.LongPollMilliseconds), cancellationToken);
        }
        catch (TimeoutException)
        {
            // Nothing arrived while the request was held open.
        }

        await DelayFeedAsync(cancellationToken);
        return server.WithMount(mountId, m =>
        {
            var items = m.Changes.Where(c => c.Seq > since).Take(DriveLimits.PageSize).ToList();
            var head = m.Changes.Count == 0 ? 0 : m.Changes[^1].Seq;
            return items.Count == 0
                ? new ChangePage([], since, head, false)
                : new ChangePage(items, items[^1].Seq, head, items[^1].Seq < head);
        });
    }

    private async Task DelayFeedAsync(CancellationToken ct)
    {
        if (server.FeedDelay > TimeSpan.Zero)
        {
            await Task.Delay(server.FeedDelay, ct);
        }
    }

    public async Task<LeaseInfo> RequestLeaseAsync(NodeId nodeId, CancellationToken cancellationToken)
    {
        await EnterAsync(nameof(RequestLeaseAsync), cancellationToken);
        RequireWriter();
        return server.WithNode(nodeId, (m, n) => GrantLease(m, n));
    }

    private LeaseInfo GrantLease(FakeMount m, FakeNode n, bool declaring = false)
    {
        if (n.Kind != NodeKind.File)
        {
            throw FakeDriveServer.Problem(ErrorCodes.InvalidRequest, "Only files have leases.");
        }

        DeviceId? previous = null;
        if (n.Versions.Count == 0 && n.CreatedBy != Device
            && !(n.CreatedBy is null && m.Leases.TryGetValue(n.Id, out var own) && own.Device == Device))
        {
            // As the API: a file with no version yet is leased only to the device that made it, and one whose maker was
            // never recorded goes to the first device to declare an upload while nobody holds a live lease.
            var claimable = declaring && n.CreatedBy is null
                && !(m.Leases.TryGetValue(n.Id, out var live) && live.ExpiresAt > DateTimeOffset.UtcNow);
            if (!claimable)
            {
                throw FakeDriveServer.Problem(ErrorCodes.PendingUpload);
            }

            n.CreatedBy = Device;
        }

        if (m.Leases.TryGetValue(n.Id, out var held) && held.Device != Device)
        {
            if (held.State == LeaseState.Declared && held.ExpiresAt > DateTimeOffset.UtcNow)
            {
                throw FakeDriveServer.Problem(ErrorCodes.PendingUpload);
            }

            previous = held.Device;
            m.Append(ChangeKind.LeaseRevoked, Device, n.Id, null, null, null, null, held.Device, m.LeaseGenerations.GetValueOrDefault(n.Id));
            m.Leases.Remove(n.Id);
        }

        if (!m.Leases.TryGetValue(n.Id, out var lease))
        {
            // A new grant: after another device held it, or after a release, a lapse or a revocation. The count never goes down.
            m.LeaseGenerations[n.Id] = m.LeaseGenerations.GetValueOrDefault(n.Id) + 1;
            lease = new FakeLease { Device = Device, State = LeaseState.Held };
            m.Leases[n.Id] = lease;
        }

        lease.ExpiresAt = DateTimeOffset.UtcNow + server.LeaseLength;
        return new LeaseInfo(
            n.Id, Device, lease.State, lease.ExpiresAt, n.Versions.Count == 0 ? null : n.Versions[^1].Info, previous,
            m.LeaseGenerations.GetValueOrDefault(n.Id));
    }

    public async Task<BatchLeaseResponse> RequestLeasesAsync(MountId mountId, BatchLeaseRequest request, CancellationToken cancellationToken)
    {
        await EnterAsync(nameof(RequestLeasesAsync), cancellationToken);
        RequireWriter();
        if (request.NodeIds.Count > DriveLimits.LeaseBatchMax)
        {
            throw FakeDriveServer.Problem(ErrorCodes.LimitExceeded);
        }

        server.Count(s => s.NoteBatch(request.NodeIds.Count));
        return server.WithMount(mountId, m =>
        {
            var items = new List<BatchLeaseItem>();
            foreach (var id in request.NodeIds)
            {
                try
                {
                    if (!m.Nodes.TryGetValue(id, out var node))
                    {
                        throw FakeDriveServer.Problem(ErrorCodes.NotFound);
                    }

                    items.Add(new BatchLeaseItem(id, GrantLease(m, node), null));
                }
                catch (DriveApiException ex)
                {
                    items.Add(new BatchLeaseItem(id, null, ex.Code));
                }
            }

            return new BatchLeaseResponse(items);
        });
    }

    public async Task ReleaseLeaseAsync(NodeId nodeId, CancellationToken cancellationToken)
    {
        await EnterAsync(nameof(ReleaseLeaseAsync), cancellationToken);
        server.WithNode(nodeId, (m, n) =>
        {
            if (m.Leases.TryGetValue(n.Id, out var lease) && lease.Device == Device && lease.State == LeaseState.Held)
            {
                m.Leases.Remove(n.Id);
            }

            return 0;
        });
    }

    public async Task UnlockAsync(NodeId nodeId, CancellationToken cancellationToken)
    {
        await EnterAsync(nameof(UnlockAsync), cancellationToken);
        throw new NotSupportedException();
    }

    public async Task<DeclareIntentResponse> DeclareIntentAsync(NodeId nodeId, DeclareIntentRequest request, CancellationToken cancellationToken)
    {
        await EnterAsync(nameof(DeclareIntentAsync), cancellationToken);
        RequireWriter();
        return server.WithNode(nodeId, (m, n) =>
        {
            if (!m.Leases.TryGetValue(n.Id, out var lease) || lease.Device != Device)
            {
                throw FakeDriveServer.Problem(ErrorCodes.LeaseNotHeld);
            }

            if (m.Sessions.TryGetValue(request.UploadSessionId, out var existing))
            {
                if (existing.NodeId != n.Id || existing.Device != Device)
                {
                    throw FakeDriveServer.Problem(ErrorCodes.AlreadyExists);
                }

                return new DeclareIntentResponse(
                    existing.Id, DateTimeOffset.UtcNow.AddHours(DriveLimits.IntentExpiryHours), Missing(m, existing));
            }

            if (n.Versions.Count == 0 && n.CreatedBy is { } maker && maker != Device)
            {
                // As the API: a file with no version is its maker's to upload, whoever holds its lease.
                throw FakeDriveServer.Problem(ErrorCodes.PendingUpload);
            }

            var current = n.Versions.Count == 0 ? 0 : n.Versions[^1].Info.Number;
            if (request.BaseVersion != current)
            {
                throw FakeDriveServer.Problem(ErrorCodes.VersionConflict);
            }

            if (request.Chunks.Count > DriveLimits.ChunkListMax
                || request.Chunks.Any(c => c.Size is < 1 or > DriveLimits.ChunkMaxBytes)
                || request.Chunks.Sum(c => (long)c.Size) != request.Size)
            {
                throw FakeDriveServer.Problem(ErrorCodes.LimitExceeded);
            }

            foreach (var stale in m.Sessions.Values.Where(s => s.NodeId == n.Id && s.State == UploadState.Open))
            {
                stale.State = UploadState.Aborted;
            }

            var session = new FakeSession
            {
                Id = request.UploadSessionId,
                NodeId = n.Id,
                Device = Device,
                Request = request,
                State = UploadState.Open,
            };
            m.Sessions[session.Id] = session;
            lease.State = LeaseState.Declared;
            lease.Session = session.Id;
            lease.ExpiresAt = DateTimeOffset.UtcNow.AddHours(DriveLimits.IntentExpiryHours);
            server.Count(s => s.NoteIntent());
            return new DeclareIntentResponse(session.Id, lease.ExpiresAt, Missing(m, session));
        });
    }

    private static List<ContentHash> Missing(FakeMount m, FakeSession session) =>
        session.Request.Chunks.Select(c => c.Hash).Distinct().Where(h => !m.Chunks.ContainsKey(h)).ToList();

    public async Task<UploadStatus> GetUploadAsync(UploadSessionId uploadSessionId, CancellationToken cancellationToken)
    {
        await EnterAsync(nameof(GetUploadAsync), cancellationToken);
        return server.WithSession(uploadSessionId, (m, s) =>
            new UploadStatus(s.Id, s.NodeId, s.State, DateTimeOffset.UtcNow.AddHours(1), s.State == UploadState.Open ? Missing(m, s) : [], s.Committed));
    }

    public async Task<ChunkUploadResponse> UploadChunksAsync(UploadSessionId uploadSessionId, Stream pack, CancellationToken cancellationToken)
    {
        await EnterAsync(nameof(UploadChunksAsync), cancellationToken);
        RequireWriter();
        using var buffered = new MemoryStream();
        await pack.CopyToAsync(buffered, cancellationToken);
        if (buffered.Length > DriveLimits.RequestMaxBytes)
        {
            throw FakeDriveServer.Problem(ErrorCodes.LimitExceeded);
        }

        buffered.Position = 0;
        var entries = new List<ChunkPackEntry>();
        try
        {
            await foreach (var entry in ChunkPackReader.ReadAsync(buffered, cancellationToken))
            {
                entries.Add(entry);
            }
        }
        catch (ChunkPackException ex)
        {
            throw FakeDriveServer.Problem(ex.ErrorCode, ex.Message);
        }

        return server.WithSession(uploadSessionId, (m, s) =>
        {
            if (s.State != UploadState.Open)
            {
                throw FakeDriveServer.Problem(ErrorCodes.UploadExpired);
            }

            var declared = s.Request.Chunks.Select(c => c.Hash).ToHashSet();
            var stored = new List<ContentHash>();
            var present = new List<ContentHash>();
            foreach (var entry in entries)
            {
                if (!declared.Contains(entry.Hash))
                {
                    throw FakeDriveServer.Problem(ErrorCodes.InvalidRequest, "A chunk is not part of this upload.");
                }

                if (m.Chunks.ContainsKey(entry.Hash))
                {
                    present.Add(entry.Hash);
                }
                else
                {
                    m.Chunks[entry.Hash] = entry.Payload.ToArray();
                    stored.Add(entry.Hash);
                }
            }

            server.Count(x => x.AddChunkBytes(entries.Sum(e => (long)e.Payload.Length), (int)buffered.Length));
            return new ChunkUploadResponse(stored, present, Missing(m, s));
        });
    }

    public async Task<CommitUploadResponse> CommitUploadAsync(UploadSessionId uploadSessionId, CancellationToken cancellationToken)
    {
        await EnterAsync(nameof(CommitUploadAsync), cancellationToken);
        RequireWriter();
        var dropChunks = server.TakeDropChunks();
        var committed = server.WithSession(uploadSessionId, (m, s) =>
        {
            if (dropChunks && s.State == UploadState.Open)
            {
                foreach (var chunk in s.Request.Chunks)
                {
                    m.Chunks.Remove(chunk.Hash);
                }
            }

            var node = m.Nodes[s.NodeId];
            if (s.State == UploadState.Committed && s.Committed is { } done)
            {
                return new CommitUploadResponse(node.Info(m.Id), done);
            }

            if (s.State != UploadState.Open)
            {
                throw FakeDriveServer.Problem(ErrorCodes.UploadExpired);
            }

            if (!m.Leases.TryGetValue(node.Id, out var held) || held.Device != s.Device || held.Session != s.Id)
            {
                throw FakeDriveServer.Problem(ErrorCodes.LeaseNotHeld);
            }

            var missing = Missing(m, s);
            if (missing.Count > 0)
            {
                throw new DriveApiException(ApiProblem.For(ErrorCodes.ChunksMissing) with { MissingChunks = missing });
            }

            var current = node.Versions.Count == 0 ? 0 : node.Versions[^1].Info.Number;
            if (s.Request.BaseVersion != current)
            {
                throw FakeDriveServer.Problem(ErrorCodes.VersionConflict);
            }

            // Like the API, the whole-file hash the client declared is taken as given: chunk hashes and sizes are what
            // is checked, so re-reading every byte at commit does not undo delta sync.
            var version = new VersionInfo(VersionId.New(), node.Id, current + 1, s.Request.Hash, s.Request.Size, Device, DateTimeOffset.UtcNow);
            node.Versions.Add(new FakeVersion(version, [.. s.Request.Chunks]));
            s.State = UploadState.Committed;
            s.Committed = version;
            held.State = LeaseState.Held;
            held.Session = null;

            m.Append(ChangeKind.VersionCommitted, Device, node.Id, null, null, null, version, null);
            server.Count(x => x.NoteCommit());
            return new CommitUploadResponse(node.Info(m.Id), version);
        });
        if (server.TakeLoseCommitResponse())
        {
            throw new HttpRequestException("The response was lost.");
        }

        return committed;
    }

    public async Task AbortUploadAsync(UploadSessionId uploadSessionId, CancellationToken cancellationToken)
    {
        await EnterAsync(nameof(AbortUploadAsync), cancellationToken);
        server.WithSession(uploadSessionId, (m, s) =>
        {
            if (s.State == UploadState.Open)
            {
                s.State = UploadState.Aborted;
                if (m.Leases.TryGetValue(s.NodeId, out var lease))
                {
                    lease.State = LeaseState.Held;
                }
            }

            return 0;
        });
    }

    public async Task<VersionChunkList> GetVersionChunksAsync(VersionId versionId, CancellationToken cancellationToken)
    {
        await EnterAsync(nameof(GetVersionChunksAsync), cancellationToken);
        return server.WithVersion(versionId, (m, v) =>
            new VersionChunkList(v.Info.Id, v.Info.NodeId, m.Id, v.Info.Hash, v.Info.Size, v.Chunks));
    }

    public async Task<Stream> OpenChunkAsync(MountId mountId, ContentHash hash, CancellationToken cancellationToken)
    {
        await EnterAsync(nameof(OpenChunkAsync), cancellationToken);
        var bytes = server.WithMount(mountId, m => m.Chunks.TryGetValue(hash, out var data) ? data.ToArray() : throw FakeDriveServer.Problem(ErrorCodes.NotFound));
        server.Count(s => s.NoteFetch());
        if (server.CorruptChunkDownloads)
        {
            bytes[bytes.Length / 2] ^= 0xFF;
        }

        return new MemoryStream(bytes);
    }

    // ---- not needed by the engine ----

    public Task<TokenResponse> LoginAsync(LoginRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task<TokenResponse> RefreshAsync(RefreshRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task LogoutAsync(LogoutRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task<UserInfo> CreateUserAsync(CreateUserRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task<RegisterDeviceResponse> RegisterDeviceAsync(RegisterDeviceRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task<DeviceList> ListDevicesAsync(CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task<MountInfo> CreateMountAsync(CreateMountRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task<MemberList> ListMembersAsync(MountId mountId, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task<MemberInfo> ShareMountAsync(MountId mountId, ShareMountRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task RemoveMemberAsync(MountId mountId, UserId userId, CancellationToken cancellationToken) => throw new NotSupportedException();

    // Batch routes, composed from the single-item calls above so the two paths cannot drift apart.

    public async Task<BatchCreateNodesResponse> CreateNodesAsync(MountId mountId, BatchCreateNodesRequest request, CancellationToken cancellationToken)
    {
        await EnterAsync(nameof(CreateNodesAsync), cancellationToken);
        using var write = server.TrackWrite();
        if (request.Items.Count > DriveLimits.BatchNodesMax)
        {
            throw FakeDriveServer.Problem(ErrorCodes.LimitExceeded);
        }

        EnforceBodyLimit(JsonSerializer.SerializeToUtf8Bytes(request, DriveJsonContext.Default.BatchCreateNodesRequest).Length);
        using var scope = new BatchScope();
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
        await EnterAsync(nameof(DeclareIntentsAsync), cancellationToken);
        using var write = server.TrackWrite();
        if (request.Items.Count > DriveLimits.BatchIntentsMax || request.Items.Sum(i => i.Chunks.Count) > DriveLimits.BatchChunkRefsMax)
        {
            throw FakeDriveServer.Problem(ErrorCodes.LimitExceeded);
        }

        EnforceBodyLimit(JsonSerializer.SerializeToUtf8Bytes(request, DriveJsonContext.Default.BatchDeclareIntentsRequest).Length);
        using var scope = new BatchScope();
        var results = new List<BatchIntentResult>();
        var missing = new List<ContentHash>();
        var seenMissing = new HashSet<ContentHash>();
        var seenNodes = new HashSet<NodeId>();
        foreach (var item in request.Items)
        {
            try
            {
                if (!seenNodes.Add(item.NodeId))
                {
                    throw FakeDriveServer.Problem(ErrorCodes.InvalidRequest, "The same file twice in one batch.");
                }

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

                // The API compares the base version before it grants anything, so a stale declare takes no lease.
                var stale = server.WithNode(item.NodeId, (m, n) =>
                    !m.Sessions.ContainsKey(item.UploadSessionId) && item.BaseVersion != (n.Versions.Count == 0 ? 0 : n.Versions[^1].Info.Number));
                if (stale)
                {
                    throw FakeDriveServer.Problem(ErrorCodes.VersionConflict);
                }

                RequireWriter();
                var lease = server.WithNode(item.NodeId, (m, n) => GrantLease(m, n, declaring: true));
                var intent = await DeclareIntentAsync(
                    item.NodeId,
                    new DeclareIntentRequest(item.UploadSessionId, item.BaseVersion, item.Hash, item.Size, item.Chunks),
                    cancellationToken);
                missing.AddRange(intent.MissingChunks.Where(seenMissing.Add));
                // What the first answer said is what a replay says again, even though the lease was already ours by then.
                lease = server.WithMount(mountId, m =>
                {
                    if (m.DeclaredLeases.TryGetValue(item.UploadSessionId, out var first))
                    {
                        return lease with { PreviousHolder = first.PreviousHolder, Generation = first.Generation };
                    }

                    m.DeclaredLeases[item.UploadSessionId] = (lease.PreviousHolder, lease.Generation);
                    return lease;
                });

                results.Add(new BatchIntentResult(item.UploadSessionId, item.NodeId, intent.ExpiresAt, lease with { State = LeaseState.Declared, PreviousHolder = server.ReportPreviousHolder ? lease.PreviousHolder : null }, null));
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
        await EnterAsync(nameof(CommitUploadsAsync), cancellationToken);
        using var write = server.TrackWrite();
        if (request.UploadSessionIds.Count > DriveLimits.BatchCommitMax)
        {
            throw FakeDriveServer.Problem(ErrorCodes.LimitExceeded);
        }

        using var scope = new BatchScope();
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

        if (server.AfterHook is { } after)
        {
            await after(Device, nameof(CommitUploadsAsync), cancellationToken);
        }

        return new BatchCommitResponse(items);
    }

    public async Task<MountChunkUploadResponse> UploadMountChunksAsync(MountId mountId, Stream pack, CancellationToken cancellationToken)
    {
        await EnterAsync(nameof(UploadMountChunksAsync), cancellationToken);
        using var buffered = new MemoryStream();
        await pack.CopyToAsync(buffered, cancellationToken);
        if (buffered.Length > DriveLimits.RequestMaxBytes)
        {
            throw FakeDriveServer.Problem(ErrorCodes.LimitExceeded);
        }

        buffered.Position = 0;
        var entries = new List<ChunkPackEntry>();
        try
        {
            await foreach (var entry in ChunkPackReader.ReadAsync(buffered, cancellationToken))
            {
                entries.Add(entry);
            }
        }
        catch (ChunkPackException ex)
        {
            throw FakeDriveServer.Problem(ex.ErrorCode, ex.Message);
        }

        return server.WithMount(mountId, m =>
        {
            // The real API refuses the whole pack when any chunk is not listed, at that exact size, by an open
            // upload of this device in this mount; nothing from a refused pack is kept.
            var listed = m.Sessions.Values
                .Where(s => s.Device == Device && s.State == UploadState.Open)
                .SelectMany(s => s.Request.Chunks)
                .Select(c => (c.Hash, c.Size))
                .ToHashSet();
            if (entries.Any(e => !listed.Contains((e.Hash, e.Payload.Length))))
            {
                throw FakeDriveServer.Problem(ErrorCodes.InvalidRequest, "A chunk is not listed by an open upload of this device.");
            }

            var stored = new List<ContentHash>();
            var present = new List<ContentHash>();
            foreach (var entry in entries)
            {
                if (m.Chunks.ContainsKey(entry.Hash))
                {
                    present.Add(entry.Hash);
                }
                else
                {
                    m.Chunks[entry.Hash] = entry.Payload.ToArray();
                    stored.Add(entry.Hash);
                }
            }

            server.Count(x => x.AddChunkBytes(entries.Sum(e => (long)e.Payload.Length), (int)buffered.Length));
            return new MountChunkUploadResponse(stored, present);
        });
    }

}
