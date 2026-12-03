using System.Net;
using Drive.Api.Tests.Infrastructure;
using Drive.Contracts;
using Drive.Contracts.Errors;
using Drive.Contracts.Mounts;
using Drive.Contracts.Nodes;
using Drive.Contracts.Sync;

namespace Drive.Api.Tests;

/// <summary>
/// The crossing tests: for every route that takes an id, a second user who is in none of the first user's
/// mounts asks for the first user's mount, node, version, upload, lease or chunk and learns nothing.
/// </summary>
public sealed class AuthorizationTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    private sealed record World(
        TestUser Owner,
        TestUser Stranger,
        MountInfo Mount,
        NodeInfo Folder,
        NodeInfo File,
        NodeInfo Leased,
        UploadSessionId OpenUpload,
        VersionInfo Version,
        ContentHash Chunk);

    private async Task<World> BuildAsync()
    {
        var owner = await TestUser.CreateAsync(factory);
        var stranger = await TestUser.CreateAsync(factory);
        var mount = await owner.CreateMountAsync("private");
        var folder = await owner.CreateNodeAsync(mount, mount.RootNodeId, "dir", NodeKind.Folder);
        var file = await owner.CreateNodeAsync(mount, folder.Id, "file");
        var committed = await owner.UploadAsync(file, TestUser.RandomBytes(2048));

        var leased = await owner.CreateNodeAsync(mount, mount.RootNodeId, "leased");
        await owner.LeaseAsync(leased.Id);
        var content = TestUser.RandomBytes(600);
        var session = UploadSessionId.New();
        var parts = TestUser.Split(content, 256);
        await owner.Client.PostAsync<DeclareIntentResponse>(
            Routes.NodeIntent(leased.Id),
            new DeclareIntentRequest(session, 0, ContentHash.Compute(content), content.Length, parts.Select(p => p.Ref).ToList()));

        return new World(owner, stranger, mount, folder, file, leased, session, committed.Commit.Version, committed.Chunks[0].Hash);
    }

    private static byte[] OnePack()
    {
        var bytes = new byte[10];
        var writer = new ChunkPackWriter();
        writer.TryAdd(ContentHash.Compute(bytes), bytes);
        return writer.ToArrayAsync().GetAwaiter().GetResult();
    }

    /// <summary>Every route that names an id, called by the stranger with the owner's ids.</summary>
    private static IEnumerable<(string Name, HttpMethod Method, string Path, object? Body, HttpContent? Content)> Routes_(World w)
    {
        var hash = ContentHash.Compute([5]);
        yield return ("get mount", HttpMethod.Get, Routes.Mount(w.Mount.Id), null, null);
        yield return ("list members", HttpMethod.Get, Routes.MountMembers(w.Mount.Id), null, null);
        yield return ("share mount", HttpMethod.Post, Routes.MountMembers(w.Mount.Id), new ShareMountRequest(w.Stranger.Email, MountRole.Owner), null);
        yield return ("remove member", HttpMethod.Delete, Routes.MountMember(w.Mount.Id, w.Owner.UserId), null, null);
        yield return ("create node", HttpMethod.Post, Routes.MountNodes(w.Mount.Id), new CreateNodeRequest(NodeId.New(), w.Mount.RootNodeId, "x", NodeKind.File), null);
        yield return ("get node", HttpMethod.Get, Routes.Node(w.File.Id), null, null);
        yield return ("list children", HttpMethod.Get, Routes.NodeChildren(w.Folder.Id), null, null);
        yield return ("update node", HttpMethod.Patch, Routes.Node(w.File.Id), new UpdateNodeRequest("hijacked", null), null);
        yield return ("delete node", HttpMethod.Delete, Routes.Node(w.File.Id), null, null);
        yield return ("checked delete", HttpMethod.Post, Routes.NodeDelete(w.File.Id), new DeleteNodeRequest(false, ExpectedVersion: 0), null);
        yield return ("renew lease", HttpMethod.Post, Routes.NodeLeaseRenew(w.Leased.Id), new RenewLeaseRequest(1), null);
        yield return ("batch renew", HttpMethod.Post, Routes.MountLeasesRenew(w.Mount.Id), new BatchRenewRequest([new RenewLeaseEntry(w.Leased.Id, 1)]), null);
        yield return ("changes", HttpMethod.Get, Routes.MountChanges(w.Mount.Id, 0), null, null);
        yield return ("request lease", HttpMethod.Put, Routes.NodeLease(w.Leased.Id), null, null);
        yield return ("release lease", HttpMethod.Delete, Routes.NodeLease(w.Leased.Id), null, null);
        yield return ("unlock", HttpMethod.Post, Routes.NodeUnlock(w.Leased.Id), null, null);
        yield return ("batch lease", HttpMethod.Post, Routes.MountLeasesBatch(w.Mount.Id), new BatchLeaseRequest([w.File.Id]), null);
        yield return ("declare intent", HttpMethod.Post, Routes.NodeIntent(w.File.Id),
            new DeclareIntentRequest(UploadSessionId.New(), 1, hash, 1, [new ChunkRef(hash, 1)]), null);
        yield return ("upload status", HttpMethod.Get, Routes.Upload(w.OpenUpload), null, null);
        yield return ("upload chunks", HttpMethod.Put, Routes.UploadChunks(w.OpenUpload), null, PackContent());
        yield return ("commit", HttpMethod.Post, Routes.UploadCommit(w.OpenUpload), null, null);
        yield return ("abort upload", HttpMethod.Delete, Routes.Upload(w.OpenUpload), null, null);
        yield return ("version chunks", HttpMethod.Get, Routes.VersionChunks(w.Version.Id), null, null);
        yield return ("download chunk", HttpMethod.Get, Routes.MountChunk(w.Mount.Id, w.Chunk), null, null);
    }

    private static ByteArrayContent PackContent()
    {
        var content = new ByteArrayContent(OnePack());
        content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(DriveMediaTypes.ChunkPack);
        return content;
    }

    [Fact]
    public async Task A_stranger_gets_not_found_for_every_route_and_nothing_changes()
    {
        var w = await BuildAsync();
        var headBefore = (await w.Owner.ChangesAsync(w.Mount.Id, 0)).HeadSeq;

        foreach (var (name, method, path, body, content) in Routes_(w))
        {
            using var response = await w.Stranger.Client.SendAsync(method, path, body, content);
            Assert.True(
                response.StatusCode == HttpStatusCode.NotFound,
                $"{name}: expected 404 but got {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
            var problem = await ApiClient.ReadAsync<ApiProblem>(response);
            Assert.Equal(ErrorCodes.NotFound, problem.Code);
        }

        // The refusals had no effect, and the owner's state is as it was.
        Assert.Equal(headBefore, (await w.Owner.ChangesAsync(w.Mount.Id, 0)).HeadSeq);
        Assert.Equal("file", (await w.Owner.Client.GetAsync<NodeInfo>(Routes.Node(w.File.Id))).Name);
        Assert.Equal(w.Owner.DeviceId, (await w.Owner.LeaseAsync(w.Leased.Id)).DeviceId);
        Assert.Equal(UploadState.Open, (await w.Owner.Client.GetAsync<UploadStatus>(Routes.Upload(w.OpenUpload))).State);
        Assert.DoesNotContain((await w.Stranger.Client.GetAsync<MountList>(Routes.Mounts)).Items, m => m.Id == w.Mount.Id);
    }

    [Fact]
    public async Task Ids_that_do_not_exist_look_exactly_like_ids_the_caller_cannot_see()
    {
        var w = await BuildAsync();

        var real = await w.Stranger.Client.ExpectAsync(HttpMethod.Get, Routes.Node(w.File.Id), 404, ErrorCodes.NotFound);
        var fake = await w.Stranger.Client.ExpectAsync(HttpMethod.Get, Routes.Node(NodeId.New()), 404, ErrorCodes.NotFound);
        Assert.Equal(real.Detail, fake.Detail);
        Assert.Equal(real.Title, fake.Title);
    }

    [Fact]
    public async Task A_stranger_cannot_reach_the_owners_nodes_through_their_own_mount()
    {
        var w = await BuildAsync();
        var own = await w.Stranger.CreateMountAsync();
        var ownFile = await w.Stranger.CreateNodeAsync(own, own.RootNodeId, "mine");

        // A parent from the other mount.
        await w.Stranger.Client.ExpectAsync(
            HttpMethod.Post, Routes.MountNodes(own.Id), 404, ErrorCodes.NotFound,
            new CreateNodeRequest(NodeId.New(), w.Folder.Id, "planted", NodeKind.File));

        // A move into the other mount's folder.
        await w.Stranger.Client.ExpectAsync(
            HttpMethod.Patch, Routes.Node(ownFile.Id), 404, ErrorCodes.NotFound, new UpdateNodeRequest(null, w.Folder.Id));

        // Batch leases name nodes of another mount: each item is not_found, none is granted.
        var batch = await w.Stranger.Client.PostAsync<BatchLeaseResponse>(
            Routes.MountLeasesBatch(own.Id), new BatchLeaseRequest([w.Leased.Id, w.File.Id]));
        Assert.All(batch.Items, i => Assert.Equal(ErrorCodes.NotFound, i.ErrorCode));
        Assert.Equal(w.Owner.DeviceId, (await w.Owner.LeaseAsync(w.Leased.Id)).DeviceId);

        // The owner's chunk hash asked through the stranger's own mount.
        await w.Stranger.Client.ExpectAsync(HttpMethod.Get, Routes.MountChunk(own.Id, w.Chunk), 404, ErrorCodes.NotFound);
    }

    [Fact]
    public async Task A_removed_member_loses_sight_of_everything_again()
    {
        var w = await BuildAsync();
        await w.Owner.ShareAsync(w.Mount, w.Stranger, MountRole.Writer);
        _ = await w.Stranger.Client.GetAsync<NodeInfo>(Routes.Node(w.File.Id));

        await w.Owner.Client.NoContentAsync(HttpMethod.Delete, Routes.MountMember(w.Mount.Id, w.Stranger.UserId));

        foreach (var (name, method, path, body, content) in Routes_(w).Where(r => r.Name is "get node" or "changes" or "download chunk" or "version chunks"))
        {
            using var response = await w.Stranger.Client.SendAsync(method, path, body, content);
            Assert.True(response.StatusCode == HttpStatusCode.NotFound, name);
        }
    }

    [Fact]
    public async Task Another_device_of_the_same_user_is_not_the_holder()
    {
        var w = await BuildAsync();
        var second = await w.Owner.AddDeviceAsync();

        await second.Client.ExpectAsync(HttpMethod.Get, Routes.Upload(w.OpenUpload), 404, ErrorCodes.NotFound);
        await second.Client.ExpectAsync(HttpMethod.Put, Routes.UploadChunks(w.OpenUpload), 404, ErrorCodes.NotFound, content: PackContent());
        await second.Client.ExpectAsync(HttpMethod.Post, Routes.NodeIntent(w.Leased.Id), 409, ErrorCodes.LeaseNotHeld,
            new DeclareIntentRequest(UploadSessionId.New(), 0, ContentHash.Compute([1]), 1, [new ChunkRef(ContentHash.Compute([1]), 1)]));
    }

    [Fact]
    public async Task Readers_read_and_writers_write_and_only_owners_share_and_unlock()
    {
        var owner = await TestUser.CreateAsync(factory);
        var reader = await TestUser.CreateAsync(factory);
        var writer = await TestUser.CreateAsync(factory);
        var mount = await owner.CreateMountAsync();
        await owner.ShareAsync(mount, reader, MountRole.Reader);
        await owner.ShareAsync(mount, writer, MountRole.Writer);
        var file = await owner.CreateNodeAsync(mount, mount.RootNodeId, "f");
        var upload = await owner.UploadAsync(file, TestUser.RandomBytes(500));
        await owner.LeaseAsync(file.Id);

        // Reader: every read works.
        _ = await reader.Client.GetAsync<MountInfo>(Routes.Mount(mount.Id));
        _ = await reader.Client.GetAsync<MemberList>(Routes.MountMembers(mount.Id));
        _ = await reader.Client.GetAsync<NodeInfo>(Routes.Node(file.Id));
        _ = await reader.Client.GetAsync<NodePage>(Routes.NodeChildren(mount.RootNodeId));
        _ = await reader.ChangesAsync(mount.Id, 0);
        _ = await reader.Client.GetAsync<VersionChunkList>(Routes.VersionChunks(upload.Commit.Version.Id));
        using (var chunk = await reader.Client.SendAsync(HttpMethod.Get, Routes.MountChunk(mount.Id, upload.Chunks[0].Hash)))
        {
            Assert.Equal(HttpStatusCode.OK, chunk.StatusCode);
        }

        // Reader: no write works.
        const int Role = 403;
        var hash = ContentHash.Compute([1]);
        await reader.Client.ExpectAsync(HttpMethod.Post, Routes.MountNodes(mount.Id), Role, ErrorCodes.InsufficientRole, new CreateNodeRequest(NodeId.New(), mount.RootNodeId, "x", NodeKind.File));
        await reader.Client.ExpectAsync(HttpMethod.Patch, Routes.Node(file.Id), Role, ErrorCodes.InsufficientRole, new UpdateNodeRequest("x", null));
        await reader.Client.ExpectAsync(HttpMethod.Delete, Routes.Node(file.Id), Role, ErrorCodes.InsufficientRole);
        await reader.Client.ExpectAsync(HttpMethod.Put, Routes.NodeLease(file.Id), Role, ErrorCodes.InsufficientRole);
        await reader.Client.ExpectAsync(HttpMethod.Post, Routes.MountLeasesBatch(mount.Id), Role, ErrorCodes.InsufficientRole, new BatchLeaseRequest([file.Id]));
        await reader.Client.ExpectAsync(HttpMethod.Post, Routes.NodeIntent(file.Id), Role, ErrorCodes.InsufficientRole, new DeclareIntentRequest(UploadSessionId.New(), 1, hash, 1, [new ChunkRef(hash, 1)]));

        // Writer: writes work, sharing and unlocking do not.
        var made = await writer.CreateNodeAsync(mount, mount.RootNodeId, "by-writer");
        await writer.Client.SendAsync<NodeInfo>(HttpMethod.Patch, Routes.Node(made.Id), new UpdateNodeRequest("renamed", null));
        await writer.UploadAsync(made, TestUser.RandomBytes(100));
        await writer.Client.NoContentAsync(HttpMethod.Delete, Routes.Node(made.Id));
        await writer.Client.ExpectAsync(HttpMethod.Post, Routes.MountMembers(mount.Id), Role, ErrorCodes.InsufficientRole, new ShareMountRequest(reader.Email, MountRole.Writer));
        await writer.Client.ExpectAsync(HttpMethod.Delete, Routes.MountMember(mount.Id, reader.UserId), Role, ErrorCodes.InsufficientRole);
        await writer.Client.ExpectAsync(HttpMethod.Post, Routes.NodeUnlock(file.Id), Role, ErrorCodes.InsufficientRole);

        // Owner: all of it.
        await owner.Client.NoContentAsync(HttpMethod.Post, Routes.NodeUnlock(file.Id));
        await owner.ShareAsync(mount, reader, MountRole.Writer);
        await reader.CreateNodeAsync(mount, mount.RootNodeId, "now-allowed");
    }
}
