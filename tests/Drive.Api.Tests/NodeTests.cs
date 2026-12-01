using System.Net;
using Drive.Api.Tests.Infrastructure;
using Drive.Contracts;
using Drive.Contracts.Errors;
using Drive.Contracts.Mounts;
using Drive.Contracts.Nodes;
using Drive.Contracts.Sync;

namespace Drive.Api.Tests;

public sealed class NodeTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    private async Task<(TestUser User, MountInfo Mount)> StartAsync()
    {
        var user = await TestUser.CreateAsync(factory);
        return (user, await user.CreateMountAsync());
    }

    [Fact]
    public async Task Create_is_idempotent_and_conflicts_are_told_apart()
    {
        var (user, mount) = await StartAsync();
        var request = new CreateNodeRequest(NodeId.New(), mount.RootNodeId, "a.txt", NodeKind.File);

        var created = await user.Client.PostAsync<NodeInfo>(Routes.MountNodes(mount.Id), request, HttpStatusCode.Created);
        Assert.Null(created.Version);
        var again = await user.Client.PostAsync<NodeInfo>(Routes.MountNodes(mount.Id), request);
        Assert.Equal(created.Id, again.Id);

        await user.Client.ExpectAsync(HttpMethod.Post, Routes.MountNodes(mount.Id), 409, ErrorCodes.AlreadyExists, request with { Name = "renamed.txt" });
        await user.Client.ExpectAsync(HttpMethod.Post, Routes.MountNodes(mount.Id), 409, ErrorCodes.AlreadyExists, request with { Kind = NodeKind.Folder });
        await user.Client.ExpectAsync(HttpMethod.Post, Routes.MountNodes(mount.Id), 409, ErrorCodes.NameConflict, request with { Id = NodeId.New() });

        // Only the first create is a change.
        var feed = await user.ChangesAsync(mount.Id, 0);
        Assert.Single(feed.Changes);
    }

    [Fact]
    public async Task Names_are_compared_without_regard_to_case_and_are_validated()
    {
        var (user, mount) = await StartAsync();
        // macOS treats these as one file, so the server does too (see NodeNames.Key).
        await user.CreateNodeAsync(mount, mount.RootNodeId, "Readme");
        await user.Client.ExpectAsync(
            HttpMethod.Post, Routes.MountNodes(mount.Id), 409, ErrorCodes.NameConflict,
            new CreateNodeRequest(NodeId.New(), mount.RootNodeId, "README", NodeKind.File));

        foreach (var bad in new[] { "", " ", ".", "..", "a/b", "a\0b", "tab\there" })
        {
            await user.Client.ExpectAsync(
                HttpMethod.Post, Routes.MountNodes(mount.Id), 400, ErrorCodes.InvalidRequest,
                new CreateNodeRequest(NodeId.New(), mount.RootNodeId, bad, NodeKind.File));
        }

        await user.Client.ExpectAsync(
            HttpMethod.Post, Routes.MountNodes(mount.Id), 400, ErrorCodes.LimitExceeded,
            new CreateNodeRequest(NodeId.New(), mount.RootNodeId, new string('n', DriveLimits.NodeNameMaxLength + 1), NodeKind.File));
    }

    [Fact]
    public async Task A_parent_must_exist_in_the_mount_and_be_a_folder()
    {
        var (user, mount) = await StartAsync();
        var file = await user.CreateNodeAsync(mount, mount.RootNodeId, "f");

        await user.Client.ExpectAsync(
            HttpMethod.Post, Routes.MountNodes(mount.Id), 400, ErrorCodes.InvalidRequest,
            new CreateNodeRequest(NodeId.New(), file.Id, "child", NodeKind.File));
        await user.Client.ExpectAsync(
            HttpMethod.Post, Routes.MountNodes(mount.Id), 404, ErrorCodes.NotFound,
            new CreateNodeRequest(NodeId.New(), NodeId.New(), "child", NodeKind.File));

        // A folder of another mount, even one the same user owns, is not a parent here.
        var other = await user.CreateMountAsync();
        await user.Client.ExpectAsync(
            HttpMethod.Post, Routes.MountNodes(mount.Id), 404, ErrorCodes.NotFound,
            new CreateNodeRequest(NodeId.New(), other.RootNodeId, "child", NodeKind.File));
    }

    [Fact]
    public async Task Children_page_by_name_with_an_opaque_cursor()
    {
        var (user, mount) = await StartAsync();
        var names = Enumerable.Range(0, 7).Select(i => $"file-{i}").ToList();
        foreach (var name in names.AsEnumerable().Reverse())
        {
            await user.CreateNodeAsync(mount, mount.RootNodeId, name);
        }

        var seen = new List<string>();
        string? cursor = null;
        var pages = 0;
        do
        {
            var page = await user.Client.GetAsync<NodePage>(Routes.NodeChildren(mount.RootNodeId, cursor, 3));
            Assert.True(page.Items.Count <= 3);
            seen.AddRange(page.Items.Select(i => i.Name));
            cursor = page.NextCursor;
            pages++;
        }
        while (cursor is not null);

        Assert.Equal(names, seen);
        Assert.Equal(3, pages);
    }

    [Fact]
    public async Task Page_size_and_cursor_are_bounded()
    {
        var (user, mount) = await StartAsync();

        var problem = await user.Client.ExpectAsync(HttpMethod.Get, Routes.NodeChildren(mount.RootNodeId, null, 501), 400, ErrorCodes.LimitExceeded);
        Assert.Equal(DriveLimits.PageSize, problem.Limit);
        await user.Client.ExpectAsync(HttpMethod.Get, Routes.NodeChildren(mount.RootNodeId, null, 0), 400, ErrorCodes.InvalidRequest);
        await user.Client.ExpectAsync(HttpMethod.Get, Routes.NodeChildren(mount.RootNodeId, "***", 10), 400, ErrorCodes.InvalidRequest);
        _ = await user.Client.GetAsync<NodePage>(Routes.NodeChildren(mount.RootNodeId, null, 500));

        var file = await user.CreateNodeAsync(mount, mount.RootNodeId, "f");
        await user.Client.ExpectAsync(HttpMethod.Get, Routes.NodeChildren(file.Id), 400, ErrorCodes.InvalidRequest);
    }

    [Fact]
    public async Task A_listing_shows_each_files_current_version()
    {
        var (user, mount) = await StartAsync();
        var file = await user.CreateNodeAsync(mount, mount.RootNodeId, "f");
        var empty = await user.CreateNodeAsync(mount, mount.RootNodeId, "g");
        var upload = await user.UploadAsync(file, TestUser.RandomBytes(1000));

        var page = await user.Client.GetAsync<NodePage>(Routes.NodeChildren(mount.RootNodeId));
        Assert.Equal(upload.Commit.Version.Id, page.Items.Single(i => i.Id == file.Id).Version!.Id);
        Assert.Null(page.Items.Single(i => i.Id == empty.Id).Version);
    }

    [Fact]
    public async Task Rename_and_move_write_changes_and_conflicts_are_refused()
    {
        var (user, mount) = await StartAsync();
        var folder = await user.CreateNodeAsync(mount, mount.RootNodeId, "dir", NodeKind.Folder);
        var a = await user.CreateNodeAsync(mount, mount.RootNodeId, "a");
        await user.CreateNodeAsync(mount, folder.Id, "taken");

        var renamed = await user.Client.SendAsync<NodeInfo>(HttpMethod.Patch, Routes.Node(a.Id), new UpdateNodeRequest("b", null));
        Assert.Equal("b", renamed.Name);
        var moved = await user.Client.SendAsync<NodeInfo>(HttpMethod.Patch, Routes.Node(a.Id), new UpdateNodeRequest(null, folder.Id));
        Assert.Equal(folder.Id, moved.ParentId);

        // The same values again are accepted and are not a second change.
        var before = (await user.ChangesAsync(mount.Id, 0)).HeadSeq;
        await user.Client.SendAsync<NodeInfo>(HttpMethod.Patch, Routes.Node(a.Id), new UpdateNodeRequest("b", folder.Id));
        Assert.Equal(before, (await user.ChangesAsync(mount.Id, 0)).HeadSeq);

        await user.Client.ExpectAsync(HttpMethod.Patch, Routes.Node(a.Id), 409, ErrorCodes.NameConflict, new UpdateNodeRequest("taken", null));
        await user.Client.ExpectAsync(HttpMethod.Patch, Routes.Node(a.Id), 400, ErrorCodes.InvalidRequest, new UpdateNodeRequest(null, null));
        await user.Client.ExpectAsync(HttpMethod.Patch, Routes.Node(a.Id), 400, ErrorCodes.InvalidRequest, new UpdateNodeRequest("x/y", null));

        var feed = await user.ChangesAsync(mount.Id, 0);
        var updates = feed.Changes.Where(c => c.Kind == ChangeKind.NodeUpdated).ToList();
        Assert.Equal(2, updates.Count);
        Assert.Equal("b", updates[0].Name);
        Assert.Equal(folder.Id, updates[1].ParentId);
    }

    [Fact]
    public async Task A_folder_cannot_move_into_itself_or_its_descendants_and_the_root_stays_put()
    {
        var (user, mount) = await StartAsync();
        var top = await user.CreateNodeAsync(mount, mount.RootNodeId, "top", NodeKind.Folder);
        var mid = await user.CreateNodeAsync(mount, top.Id, "mid", NodeKind.Folder);
        var leaf = await user.CreateNodeAsync(mount, mid.Id, "leaf", NodeKind.Folder);
        var file = await user.CreateNodeAsync(mount, mount.RootNodeId, "f");

        await user.Client.ExpectAsync(HttpMethod.Patch, Routes.Node(top.Id), 400, ErrorCodes.InvalidRequest, new UpdateNodeRequest(null, top.Id));
        await user.Client.ExpectAsync(HttpMethod.Patch, Routes.Node(top.Id), 400, ErrorCodes.InvalidRequest, new UpdateNodeRequest(null, leaf.Id));
        await user.Client.ExpectAsync(HttpMethod.Patch, Routes.Node(mount.RootNodeId), 400, ErrorCodes.InvalidRequest, new UpdateNodeRequest("x", null));
        await user.Client.ExpectAsync(HttpMethod.Patch, Routes.Node(top.Id), 400, ErrorCodes.InvalidRequest, new UpdateNodeRequest(null, file.Id));

        // Moving a folder up is fine.
        var up = await user.Client.SendAsync<NodeInfo>(HttpMethod.Patch, Routes.Node(leaf.Id), new UpdateNodeRequest(null, mount.RootNodeId));
        Assert.Equal(mount.RootNodeId, up.ParentId);
    }

    [Fact]
    public async Task Delete_takes_the_whole_subtree_and_is_idempotent()
    {
        var (user, mount) = await StartAsync();
        var folder = await user.CreateNodeAsync(mount, mount.RootNodeId, "dir", NodeKind.Folder);
        var inner = await user.CreateNodeAsync(mount, folder.Id, "inner", NodeKind.Folder);
        var file = await user.CreateNodeAsync(mount, inner.Id, "f");
        await user.LeaseAsync(file.Id);

        await user.Client.NoContentAsync(HttpMethod.Delete, Routes.Node(folder.Id));
        await user.Client.NoContentAsync(HttpMethod.Delete, Routes.Node(folder.Id));

        foreach (var id in new[] { folder.Id, inner.Id, file.Id })
        {
            await user.Client.ExpectAsync(HttpMethod.Get, Routes.Node(id), 404, ErrorCodes.NotFound);
        }

        var leases = factory.WithDb(db => db.Leases.Count(l => l.NodeId == file.Id.Value));
        Assert.Equal(0, leases);

        var feed = await user.ChangesAsync(mount.Id, 0);
        Assert.Single(feed.Changes, c => c.Kind == ChangeKind.NodeDeleted);
        Assert.Empty((await user.Client.GetAsync<NodePage>(Routes.NodeChildren(mount.RootNodeId))).Items);

        // The name is free again.
        await user.CreateNodeAsync(mount, mount.RootNodeId, "dir", NodeKind.Folder);
    }

    [Fact]
    public async Task The_root_cannot_be_deleted()
    {
        var (user, mount) = await StartAsync();
        await user.Client.ExpectAsync(HttpMethod.Delete, Routes.Node(mount.RootNodeId), 400, ErrorCodes.InvalidRequest);
    }

    [Fact]
    public async Task Deleting_a_file_aborts_its_open_upload()
    {
        var (user, mount) = await StartAsync();
        var file = await user.CreateNodeAsync(mount, mount.RootNodeId, "f");
        await user.LeaseAsync(file.Id);
        var content = TestUser.RandomBytes(5000);
        var parts = TestUser.Split(content, 2000);
        var session = UploadSessionId.New();
        await user.Client.PostAsync<DeclareIntentResponse>(
            Routes.NodeIntent(file.Id),
            new DeclareIntentRequest(session, 0, ContentHash.Compute(content), content.Length, parts.Select(p => p.Ref).ToList()));

        await user.Client.NoContentAsync(HttpMethod.Delete, Routes.Node(file.Id));

        await user.Client.ExpectAsync(HttpMethod.Post, Routes.UploadCommit(session), 410, ErrorCodes.UploadExpired);
    }
}
