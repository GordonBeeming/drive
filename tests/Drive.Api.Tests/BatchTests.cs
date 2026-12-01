using System.Net;
using Drive.Api.Tests.Infrastructure;
using Drive.Contracts;
using Drive.Contracts.Errors;
using Drive.Contracts.Mounts;
using Drive.Contracts.Nodes;
using Drive.Contracts.Sync;

namespace Drive.Api.Tests;

public sealed class BatchTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    private sealed record File(NodeId Id, UploadSessionId Session, byte[] Content, List<(ChunkRef Ref, byte[] Bytes)> Parts)
    {
        public BatchIntentItem Item(NodeId parent, string name, long baseVersion = 0) =>
            new(Session, Id, new NewFile(parent, name), baseVersion, ContentHash.Compute(Content), Content.Length, Parts.Select(p => p.Ref).ToList());

        public BatchIntentItem ItemForExisting(long baseVersion = 0) =>
            new(Session, Id, null, baseVersion, ContentHash.Compute(Content), Content.Length, Parts.Select(p => p.Ref).ToList());
    }

    private static File NewFile(byte[]? content = null, int chunkSize = 1000) =>
        MakeFile(NodeId.New(), content ?? TestUser.RandomBytes(2500), chunkSize);

    private static File MakeFile(NodeId id, byte[] content, int chunkSize = 1000) =>
        new(id, UploadSessionId.New(), content, TestUser.Split(content, chunkSize));

    private async Task<(TestUser User, MountInfo Mount)> StartAsync()
    {
        var user = await TestUser.CreateAsync(factory);
        return (user, await user.CreateMountAsync());
    }

    private static async Task<MountChunkUploadResponse> SendPackAsync(TestUser who, MountInfo mount, params (ChunkRef Ref, byte[] Bytes)[] chunks)
    {
        var writer = new ChunkPackWriter();
        foreach (var (r, bytes) in chunks)
        {
            Assert.True(writer.TryAdd(r.Hash, bytes));
        }

        using var response = await PutMountPackAsync(who, mount, await writer.ToArrayAsync());
        await ApiClient.EnsureAsync(response, HttpStatusCode.OK);
        return await ApiClient.ReadAsync<MountChunkUploadResponse>(response);
    }

    private static Task<HttpResponseMessage> PutMountPackAsync(TestUser who, MountInfo mount, byte[] body)
    {
        var content = new ByteArrayContent(body);
        content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(DriveMediaTypes.ChunkPack);
        return who.Client.SendAsync(HttpMethod.Put, Routes.MountChunks(mount.Id), content: content);
    }

    private static Task<BatchDeclareIntentsResponse> DeclareAsync(TestUser who, MountInfo mount, params BatchIntentItem[] items) =>
        who.Client.PostAsync<BatchDeclareIntentsResponse>(Routes.MountIntentsBatch(mount.Id), new BatchDeclareIntentsRequest(items));

    private static Task<BatchCommitResponse> CommitAsync(TestUser who, MountInfo mount, bool release = false, params UploadSessionId[] sessions) =>
        who.Client.PostAsync<BatchCommitResponse>(Routes.MountCommitBatch(mount.Id), new BatchCommitRequest(sessions, release));

    // ---- nodes ----

    [Fact]
    public async Task A_batch_creates_a_tree_with_parents_from_the_same_batch_and_one_change_each_in_order()
    {
        var (user, mount) = await StartAsync();
        var dir = NodeId.New();
        var sub = NodeId.New();
        var file = NodeId.New();

        var response = await user.Client.PostAsync<BatchCreateNodesResponse>(
            Routes.MountNodesBatch(mount.Id),
            new BatchCreateNodesRequest(
            [
                new CreateNodeRequest(dir, mount.RootNodeId, "dir", NodeKind.Folder),
                new CreateNodeRequest(sub, dir, "sub", NodeKind.Folder),
                new CreateNodeRequest(file, sub, "f.txt", NodeKind.File),
            ]));

        Assert.All(response.Items, i => Assert.Null(i.ErrorCode));
        Assert.Equal([dir, sub, file], response.Items.Select(i => i.Node!.Id));
        Assert.Equal(sub, response.Items[2].Node!.ParentId);
        var feed = await user.ChangesAsync(mount.Id, 0);
        Assert.Equal([1L, 2, 3], feed.Changes.Select(c => c.Seq));
        Assert.Equal([dir, sub, file], feed.Changes.Select(c => c.NodeId!.Value));
        Assert.Equal("f.txt", (await user.Client.GetAsync<NodeInfo>(Routes.Node(file))).Name);
    }

    [Fact]
    public async Task Each_node_in_a_batch_is_idempotent_and_failures_do_not_stop_the_rest()
    {
        var (user, mount) = await StartAsync();
        var taken = await user.CreateNodeAsync(mount, mount.RootNodeId, "taken");
        var file = await user.CreateNodeAsync(mount, mount.RootNodeId, "plain");
        var again = new CreateNodeRequest(taken.Id, mount.RootNodeId, "taken", NodeKind.File);
        var batch = new BatchCreateNodesRequest(
        [
            again,
            new CreateNodeRequest(NodeId.New(), mount.RootNodeId, "taken", NodeKind.File),
            new CreateNodeRequest(taken.Id, mount.RootNodeId, "other-name", NodeKind.File),
            new CreateNodeRequest(NodeId.New(), NodeId.New(), "orphan", NodeKind.File),
            new CreateNodeRequest(NodeId.New(), mount.RootNodeId, "a/b", NodeKind.File),
            new CreateNodeRequest(NodeId.New(), file.Id, "under-a-file", NodeKind.File),
            new CreateNodeRequest(NodeId.New(), mount.RootNodeId, "fine", NodeKind.File),
        ]);
        var headBefore = (await user.ChangesAsync(mount.Id, 0)).HeadSeq;

        var response = await user.Client.PostAsync<BatchCreateNodesResponse>(Routes.MountNodesBatch(mount.Id), batch);

        Assert.Equal(taken.Id, response.Items[0].Node!.Id);
        Assert.Equal(
            [null, ErrorCodes.NameConflict, ErrorCodes.AlreadyExists, ErrorCodes.NotFound, ErrorCodes.InvalidRequest, ErrorCodes.InvalidRequest, null],
            response.Items.Select(i => i.ErrorCode));
        Assert.Equal(headBefore + 1, (await user.ChangesAsync(mount.Id, 0)).HeadSeq);

        // Sending the whole batch again changes nothing.
        var repeat = await user.Client.PostAsync<BatchCreateNodesResponse>(Routes.MountNodesBatch(mount.Id), batch);
        Assert.Equal(response.Items.Select(i => i.ErrorCode).Take(6), repeat.Items.Select(i => i.ErrorCode).Take(6));
        Assert.Equal(headBefore + 1, (await user.ChangesAsync(mount.Id, 0)).HeadSeq);
    }

    [Fact]
    public async Task A_node_batch_is_bounded_and_empty_is_fine()
    {
        var (user, mount) = await StartAsync();
        var many = Enumerable.Range(0, DriveLimits.BatchNodesMax + 1)
            .Select(i => new CreateNodeRequest(NodeId.New(), mount.RootNodeId, $"n{i}", NodeKind.File)).ToList();

        var problem = await user.Client.ExpectAsync(HttpMethod.Post, Routes.MountNodesBatch(mount.Id), 400, ErrorCodes.LimitExceeded, new BatchCreateNodesRequest(many));
        Assert.Equal(DriveLimits.BatchNodesMax, problem.Limit);

        var atLimit = await user.Client.PostAsync<BatchCreateNodesResponse>(
            Routes.MountNodesBatch(mount.Id), new BatchCreateNodesRequest(many.Take(DriveLimits.BatchNodesMax).ToList()));
        Assert.Equal(DriveLimits.BatchNodesMax, atLimit.Items.Count(i => i.ErrorCode is null));

        Assert.Empty((await user.Client.PostAsync<BatchCreateNodesResponse>(Routes.MountNodesBatch(mount.Id), new BatchCreateNodesRequest([]))).Items);
    }

    // ---- uploads ----

    [Fact]
    public async Task A_batch_creates_files_takes_leases_declares_intents_and_lists_each_missing_chunk_once()
    {
        var (user, mount) = await StartAsync();
        var shared = TestUser.RandomBytes(1000);
        var a = MakeFile(NodeId.New(), shared.Concat(TestUser.RandomBytes(1000)).ToArray());
        var b = MakeFile(NodeId.New(), shared.Concat(TestUser.RandomBytes(500)).ToArray());
        var c = MakeFile(NodeId.New(), []);

        var response = await DeclareAsync(user, mount, a.Item(mount.RootNodeId, "a"), b.Item(mount.RootNodeId, "b"), c.Item(mount.RootNodeId, "c"));

        Assert.All(response.Items, i => Assert.Null(i.ErrorCode));
        Assert.All(response.Items, i => Assert.Equal(LeaseState.Declared, i.Lease!.State));
        Assert.All(response.Items, i => Assert.Equal(user.DeviceId, i.Lease!.DeviceId));
        // a: shared + 1 own, b: shared + 1 own, c: none. The shared chunk is listed once.
        Assert.Equal(3, response.MissingChunks.Count);
        Assert.Equal(response.MissingChunks.Count, response.MissingChunks.Distinct().Count());
        Assert.Equal("a", (await user.Client.GetAsync<NodeInfo>(Routes.Node(a.Id))).Name);

        var status = await user.Client.GetAsync<UploadStatus>(Routes.Upload(a.Session));
        Assert.Equal(UploadState.Open, status.State);
        Assert.Equal(2, status.MissingChunks.Count);
    }

    [Fact]
    public async Task The_whole_small_file_flow_is_three_batch_calls_and_a_chunk_pack()
    {
        var (user, mount) = await StartAsync();
        var files = Enumerable.Range(0, 40).Select(_ => NewFile(TestUser.RandomBytes(700))).ToList();
        var nodes = files.Select((f, i) => f.Item(mount.RootNodeId, $"f{i}")).ToArray();

        var declared = await DeclareAsync(user, mount, nodes);
        Assert.Equal(files.Count, declared.MissingChunks.Count);

        var all = files.SelectMany(f => f.Parts).ToArray();
        var sent = await SendPackAsync(user, mount, all);
        Assert.Equal(files.Count, sent.Stored.Count);

        var commit = await CommitAsync(user, mount, release: false, files.Select(f => f.Session).ToArray());
        Assert.All(commit.Items, i => Assert.Null(i.ErrorCode));
        Assert.All(commit.Items, i => Assert.Equal(1, i.Result!.Version.Number));

        var feed = await user.ChangesAsync(mount.Id, 0, 200);
        Assert.Equal(files.Count * 2, feed.Changes.Count);
        Assert.Equal(Enumerable.Range(1, files.Count * 2).Select(i => (long)i), feed.Changes.Select(c => c.Seq));
        var first = commit.Items[0].Result!;
        var list = await user.Client.GetAsync<VersionChunkList>(Routes.VersionChunks(first.Version.Id));
        Assert.Equal(files[0].Parts.Select(p => p.Ref), list.Chunks);
        using var download = await user.Client.SendAsync(HttpMethod.Get, Routes.MountChunk(mount.Id, list.Chunks[0].Hash));
        Assert.Equal(files[0].Parts[0].Bytes, await download.Content.ReadAsByteArrayAsync());
    }

    [Fact]
    public async Task Upload_items_fail_on_their_own_and_a_repeat_of_the_batch_is_harmless()
    {
        var (user, mount) = await StartAsync();
        var other = await TestUser.CreateAsync(factory);
        await user.ShareAsync(mount, other, MountRole.Writer);

        var held = await other.CreateNodeAsync(mount, mount.RootNodeId, "held");
        var heldFile = MakeFile(held.Id, TestUser.RandomBytes(300));
        await other.LeaseAsync(held.Id);
        var declaredByOther = MakeFile(held.Id, TestUser.RandomBytes(300));
        await other.Client.PostAsync<DeclareIntentResponse>(
            Routes.NodeIntent(held.Id),
            new DeclareIntentRequest(declaredByOther.Session, 0, ContentHash.Compute(declaredByOther.Content), declaredByOther.Content.Length, declaredByOther.Parts.Select(p => p.Ref).ToList()));

        var taken = await user.CreateNodeAsync(mount, mount.RootNodeId, "taken");
        var good = NewFile(TestUser.RandomBytes(400));
        var conflict = NewFile(TestUser.RandomBytes(400));
        var versioned = NewFile(TestUser.RandomBytes(400));
        var missingNode = MakeFile(NodeId.New(), TestUser.RandomBytes(400));
        var badSize = new BatchIntentItem(UploadSessionId.New(), NodeId.New(), new NewFile(mount.RootNodeId, "bad"), 0, ContentHash.Compute([1]), 99, [new ChunkRef(ContentHash.Compute([1]), 1)]);
        var items = new[]
        {
            good.Item(mount.RootNodeId, "good"),
            heldFile.ItemForExisting(),
            conflict.Item(mount.RootNodeId, "taken"),
            versioned.Item(mount.RootNodeId, "versioned", baseVersion: 3),
            missingNode.ItemForExisting(),
            badSize,
        };

        var response = await DeclareAsync(user, mount, items);

        Assert.Equal(
            [null, ErrorCodes.PendingUpload, ErrorCodes.NameConflict, ErrorCodes.VersionConflict, ErrorCodes.NotFound, ErrorCodes.InvalidRequest],
            response.Items.Select(i => i.ErrorCode));
        Assert.Null(await FindNameAsync(user, mount, "versioned"));
        Assert.Equal(taken.Id, (await FindNameAsync(user, mount, "taken"))!.Id);

        var repeat = await DeclareAsync(user, mount, items);
        Assert.Equal(response.Items.Select(i => i.ErrorCode), repeat.Items.Select(i => i.ErrorCode));
        Assert.Equal(response.Items[0].ExpiresAt, repeat.Items[0].ExpiresAt);
        Assert.Equal(response.MissingChunks, repeat.MissingChunks);
        Assert.Single((await user.Client.GetAsync<NodePage>(Routes.NodeChildren(mount.RootNodeId))).Items, n => n.Name == "good");
    }

    private static async Task<NodeInfo?> FindNameAsync(TestUser user, MountInfo mount, string name) =>
        (await user.Client.GetAsync<NodePage>(Routes.NodeChildren(mount.RootNodeId, null, 500))).Items.FirstOrDefault(n => n.Name == name);

    [Fact]
    public async Task A_second_version_declared_in_a_batch_reports_only_new_chunks_and_a_file_twice_in_one_batch_is_refused()
    {
        var (user, mount) = await StartAsync();
        var node = NodeId.New();
        var v1 = MakeFile(node, TestUser.RandomBytes(3000));
        await DeclareAsync(user, mount, v1.Item(mount.RootNodeId, "doc"));
        await SendPackAsync(user, mount, v1.Parts.ToArray());
        await CommitAsync(user, mount, false, v1.Session);

        var edited = (byte[])v1.Content.Clone();
        edited[1500] ^= 0xFF;
        var v2 = MakeFile(node, edited);
        var v2again = MakeFile(node, edited);
        var response = await DeclareAsync(user, mount, v2.ItemForExisting(1), v2again.ItemForExisting(1));

        Assert.Null(response.Items[0].ErrorCode);
        Assert.Equal(ErrorCodes.InvalidRequest, response.Items[1].ErrorCode);
        Assert.Equal([v2.Parts[1].Ref.Hash], response.MissingChunks);
        Assert.Equal(1, response.Items[0].Lease!.Version!.Number);
    }

    [Fact]
    public async Task An_intent_batch_is_bounded_in_items_and_in_chunk_entries()
    {
        var (user, mount) = await StartAsync();
        var one = new ChunkRef(ContentHash.Compute([1]), 1);
        BatchIntentItem Tiny() => new(UploadSessionId.New(), NodeId.New(), new NewFile(mount.RootNodeId, "x"), 0, ContentHash.Compute([1]), 1, [one]);

        var tooMany = Enumerable.Range(0, DriveLimits.BatchIntentsMax + 1).Select(_ => Tiny()).ToList();
        var items = await user.Client.ExpectAsync(HttpMethod.Post, Routes.MountIntentsBatch(mount.Id), 400, ErrorCodes.LimitExceeded, new BatchDeclareIntentsRequest(tooMany));
        Assert.Equal(DriveLimits.BatchIntentsMax, items.Limit);

        var big = Enumerable.Repeat(one, 60_000).ToList();
        var heavy = new BatchIntentItem(UploadSessionId.New(), NodeId.New(), new NewFile(mount.RootNodeId, "h1"), 0, ContentHash.Compute([1]), 60_000, big);
        var heavy2 = heavy with { UploadSessionId = UploadSessionId.New(), NodeId = NodeId.New() };
        var refs = await user.Client.ExpectAsync(HttpMethod.Post, Routes.MountIntentsBatch(mount.Id), 400, ErrorCodes.LimitExceeded, new BatchDeclareIntentsRequest([heavy, heavy2]));
        Assert.Equal(DriveLimits.BatchChunkRefsMax, refs.Limit);
    }

    // ---- mount-level chunks ----

    [Fact]
    public async Task The_mount_chunk_route_takes_only_chunks_an_open_upload_of_this_device_lists()
    {
        var (user, mount) = await StartAsync();
        var file = NewFile(TestUser.RandomBytes(2000), 1000);
        await DeclareAsync(user, mount, file.Item(mount.RootNodeId, "f"));

        var stranger = TestUser.RandomBytes(500);
        var unlisted = (new ChunkRef(ContentHash.Compute(stranger), stranger.Length), stranger);
        using (var response = await PutMountPackAsync(user, mount, await PackAsync(file.Parts[0], unlisted)))
        {
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Equal(ErrorCodes.InvalidRequest, (await ApiClient.ReadAsync<ApiProblem>(response)).Code);
        }

        // Nothing from the refused pack was kept, not even the chunk that was listed.
        Assert.Equal(2, (await user.Client.GetAsync<UploadStatus>(Routes.Upload(file.Session))).MissingChunks.Count);

        var ok = await SendPackAsync(user, mount, file.Parts[0]);
        Assert.Equal([file.Parts[0].Ref.Hash], ok.Stored);
        var again = await SendPackAsync(user, mount, file.Parts[0]);
        Assert.Empty(again.Stored);
        Assert.Equal([file.Parts[0].Ref.Hash], again.AlreadyPresent);

        // The right hash at a size the upload never declared is refused too.
        var cut = file.Parts[1].Bytes[..100];
        using var wrongSize = await PutMountPackAsync(user, mount, await PackAsync((new ChunkRef(ContentHash.Compute(cut), 100), cut)));
        Assert.Equal(HttpStatusCode.BadRequest, wrongSize.StatusCode);
    }

    private static async Task<byte[]> PackAsync(params (ChunkRef Ref, byte[] Bytes)[] chunks)
    {
        var writer = new ChunkPackWriter();
        foreach (var (r, bytes) in chunks)
        {
            writer.TryAdd(r.Hash, bytes);
        }

        return await writer.ToArrayAsync();
    }

    [Fact]
    public async Task Another_device_or_an_aborted_upload_cannot_use_the_mount_chunk_route_and_a_pack_over_the_cap_is_refused()
    {
        var (user, mount) = await StartAsync();
        var second = await user.AddDeviceAsync();
        var file = NewFile(TestUser.RandomBytes(900), 1000);
        await DeclareAsync(user, mount, file.Item(mount.RootNodeId, "f"));

        using (var otherDevice = await PutMountPackAsync(second, mount, await PackAsync(file.Parts[0])))
        {
            Assert.Equal(HttpStatusCode.BadRequest, otherDevice.StatusCode);
        }

        using (var huge = await PutMountPackAsync(user, mount, new byte[DriveLimits.RequestMaxBytes + 1]))
        {
            Assert.Equal(ErrorCodes.LimitExceeded, (await ApiClient.ReadAsync<ApiProblem>(huge)).Code);
        }

        await user.Client.NoContentAsync(HttpMethod.Delete, Routes.Upload(file.Session));
        using var aborted = await PutMountPackAsync(user, mount, await PackAsync(file.Parts[0]));
        Assert.Equal(HttpStatusCode.BadRequest, aborted.StatusCode);
    }

    // ---- commits ----

    [Fact]
    public async Task A_commit_batch_answers_per_session_and_a_repeat_returns_the_same_results()
    {
        var (user, mount) = await StartAsync();
        var done = NewFile(TestUser.RandomBytes(1500));
        var partial = NewFile(TestUser.RandomBytes(1500));
        await DeclareAsync(user, mount, done.Item(mount.RootNodeId, "done"), partial.Item(mount.RootNodeId, "partial"));
        await SendPackAsync(user, mount, [.. done.Parts, partial.Parts[0]]);
        var unknown = UploadSessionId.New();

        var first = await CommitAsync(user, mount, false, done.Session, partial.Session, unknown);

        Assert.Null(first.Items[0].ErrorCode);
        Assert.Equal(ErrorCodes.ChunksMissing, first.Items[1].ErrorCode);
        Assert.Equal([partial.Parts[1].Ref.Hash], first.Items[1].MissingChunks);
        Assert.Equal(ErrorCodes.NotFound, first.Items[2].ErrorCode);

        var again = await CommitAsync(user, mount, false, done.Session, partial.Session, unknown);
        Assert.Equal(first.Items[0].Result!.Version, again.Items[0].Result!.Version);
        Assert.Equal(1, factory.WithDb(db => db.FileVersions.Count(v => v.NodeId == done.Id.Value)));
        Assert.Equal(1, (await user.ChangesAsync(mount.Id, 0, 100)).Changes.Count(c => c.Kind == ChangeKind.VersionCommitted));

        // The partial one finishes once its last chunk arrives.
        await SendPackAsync(user, mount, partial.Parts[1]);
        Assert.Null((await CommitAsync(user, mount, false, partial.Session)).Items[0].ErrorCode);
    }

    [Fact]
    public async Task Release_leases_frees_the_files_and_the_default_keeps_them()
    {
        var (user, mount) = await StartAsync();
        var kept = NewFile(TestUser.RandomBytes(100));
        var freed = NewFile(TestUser.RandomBytes(100));
        await DeclareAsync(user, mount, kept.Item(mount.RootNodeId, "kept"), freed.Item(mount.RootNodeId, "freed"));
        await SendPackAsync(user, mount, [kept.Parts[0], freed.Parts[0]]);

        await CommitAsync(user, mount, false, kept.Session);
        await CommitAsync(user, mount, true, freed.Session);

        Assert.Equal(1, factory.WithDb(db => db.Leases.Count(l => l.NodeId == kept.Id.Value)));
        Assert.Equal(0, factory.WithDb(db => db.Leases.Count(l => l.NodeId == freed.Id.Value)));
        Assert.Equal(LeaseState.Held, factory.WithDb(db => db.Leases.Single(l => l.NodeId == kept.Id.Value).State));
    }

    [Fact]
    public async Task A_commit_batch_is_bounded_and_refuses_a_stale_base_and_other_devices_sessions()
    {
        var (user, mount) = await StartAsync();
        var limit = await user.Client.ExpectAsync(
            HttpMethod.Post, Routes.MountCommitBatch(mount.Id), 400, ErrorCodes.LimitExceeded,
            new BatchCommitRequest(Enumerable.Range(0, DriveLimits.BatchCommitMax + 1).Select(_ => UploadSessionId.New()).ToList()));
        Assert.Equal(DriveLimits.BatchCommitMax, limit.Limit);

        var file = NewFile(TestUser.RandomBytes(100));
        await DeclareAsync(user, mount, file.Item(mount.RootNodeId, "f"));
        await SendPackAsync(user, mount, file.Parts[0]);
        var second = await user.AddDeviceAsync();
        Assert.Equal(ErrorCodes.NotFound, (await CommitAsync(second, mount, false, file.Session)).Items[0].ErrorCode);

        await factory.ExecuteAsync($"UPDATE Nodes SET CurrentVersionNumber = 4 WHERE Id = '{file.Id}'");
        Assert.Equal(ErrorCodes.VersionConflict, (await CommitAsync(user, mount, false, file.Session)).Items[0].ErrorCode);
    }

    [Fact]
    public async Task Parallel_batches_on_one_mount_leave_a_gapless_sequence()
    {
        var (owner, mount) = await StartAsync();
        var writers = new List<TestUser> { owner };
        for (var i = 0; i < 3; i++)
        {
            var other = await TestUser.CreateAsync(factory);
            await owner.ShareAsync(mount, other, MountRole.Writer);
            writers.Add(other);
        }

        var shares = writers.Count - 1;
        var perWriter = 6;
        var results = await Task.WhenAll(writers.Select(async (writer, w) =>
        {
            var files = Enumerable.Range(0, perWriter).Select(_ => NewFile(TestUser.RandomBytes(300))).ToList();
            await DeclareAsync(writer, mount, files.Select((f, i) => f.Item(mount.RootNodeId, $"w{w}-{i}")).ToArray());
            await SendPackAsync(writer, mount, files.SelectMany(f => f.Parts).ToArray());
            var commit = await CommitAsync(writer, mount, false, files.Select(f => f.Session).ToArray());
            var nodes = await writer.Client.PostAsync<BatchCreateNodesResponse>(
                Routes.MountNodesBatch(mount.Id),
                new BatchCreateNodesRequest(Enumerable.Range(0, 5).Select(i => new CreateNodeRequest(NodeId.New(), mount.RootNodeId, $"d{w}-{i}", NodeKind.Folder)).ToList()));
            return commit.Items.Count(i => i.ErrorCode is null) + nodes.Items.Count(i => i.ErrorCode is null);
        }));

        // Per writer: 6 node creates and 6 commits from the upload flow, plus 5 folders.
        var expected = shares + writers.Count * (perWriter * 2 + 5);
        Assert.Equal(writers.Count * (perWriter + 5), results.Sum());
        var all = new List<Change>();
        long since = 0;
        while (true)
        {
            var page = await owner.ChangesAsync(mount.Id, since, 100);
            all.AddRange(page.Changes);
            since = page.NextSeq;
            if (!page.HasMore)
            {
                break;
            }
        }

        Assert.Equal(expected, all.Count);
        Assert.Equal(Enumerable.Range(1, expected).Select(i => (long)i), all.Select(c => c.Seq));
        Assert.Equal(expected, (await owner.Client.GetAsync<MountInfo>(Routes.Mount(mount.Id))).HeadSeq);
    }

    // ---- authorisation ----

    [Fact]
    public async Task A_stranger_gets_not_found_on_every_batch_route_and_a_reader_cannot_write()
    {
        var (owner, mount) = await StartAsync();
        var stranger = await TestUser.CreateAsync(factory);
        var reader = await TestUser.CreateAsync(factory);
        await owner.ShareAsync(mount, reader, MountRole.Reader);
        var file = NewFile(TestUser.RandomBytes(100));
        await DeclareAsync(owner, mount, file.Item(mount.RootNodeId, "f"));
        var headBefore = (await owner.ChangesAsync(mount.Id, 0)).HeadSeq;

        var requests = new (HttpMethod Method, string Path, object? Body, Func<HttpContent?> Content)[]
        {
            (HttpMethod.Post, Routes.MountNodesBatch(mount.Id), new BatchCreateNodesRequest([new CreateNodeRequest(NodeId.New(), mount.RootNodeId, "x", NodeKind.File)]), () => null),
            (HttpMethod.Post, Routes.MountIntentsBatch(mount.Id), new BatchDeclareIntentsRequest([NewFile(TestUser.RandomBytes(10)).Item(mount.RootNodeId, "y")]), () => null),
            (HttpMethod.Post, Routes.MountCommitBatch(mount.Id), new BatchCommitRequest([file.Session]), () => null),
            (HttpMethod.Put, Routes.MountChunks(mount.Id), null, () =>
            {
                var content = new ByteArrayContent(PackAsync(file.Parts[0]).GetAwaiter().GetResult());
                content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(DriveMediaTypes.ChunkPack);
                return content;
            }),
        };

        foreach (var (method, path, body, content) in requests)
        {
            await stranger.Client.ExpectAsync(method, path, 404, ErrorCodes.NotFound, body, content());
            await reader.Client.ExpectAsync(method, path, 409, ErrorCodes.InsufficientRole, body, content());
        }

        Assert.Equal(headBefore, (await owner.ChangesAsync(mount.Id, 0)).HeadSeq);
        Assert.Single((await owner.Client.GetAsync<UploadStatus>(Routes.Upload(file.Session))).MissingChunks);

        // A stranger who knows the owner's session and node ids can use neither in a mount of their own.
        var own = await stranger.CreateMountAsync();
        var probe = await DeclareAsync(stranger, own, file.ItemForExisting());
        Assert.Equal(ErrorCodes.AlreadyExists, probe.Items[0].ErrorCode);
        var commit = await CommitAsync(stranger, own, false, file.Session);
        Assert.Equal(ErrorCodes.NotFound, commit.Items[0].ErrorCode);
    }
}
