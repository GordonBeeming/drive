using System.Net;
using Drive.Api.Tests.Infrastructure;
using Drive.Contracts;
using Drive.Contracts.Errors;
using Drive.Contracts.Mounts;
using Drive.Contracts.Nodes;
using Drive.Contracts.Sync;

namespace Drive.Api.Tests;

public sealed class MountTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    [Fact]
    public async Task A_new_mount_has_a_root_folder_and_its_creator_as_owner()
    {
        var user = await TestUser.CreateAsync(factory);
        var mount = await user.CreateMountAsync("docs");

        Assert.Equal(MountRole.Owner, mount.Role);
        Assert.Equal(0, mount.HeadSeq);
        var root = await user.Client.GetAsync<NodeInfo>(Routes.Node(mount.RootNodeId));
        Assert.Equal(NodeKind.Folder, root.Kind);
        Assert.Null(root.ParentId);
        Assert.Equal(mount.Id, root.MountId);

        var fetched = await user.Client.GetAsync<MountInfo>(Routes.Mount(mount.Id));
        Assert.Equal(mount.Id, fetched.Id);
        Assert.Contains((await user.Client.GetAsync<MountList>(Routes.Mounts)).Items, m => m.Id == mount.Id);
    }

    [Fact]
    public async Task Creating_a_mount_twice_returns_it_and_a_different_name_conflicts()
    {
        var user = await TestUser.CreateAsync(factory);
        var request = new CreateMountRequest(MountId.New(), "same");

        var first = await user.Client.PostAsync<MountInfo>(Routes.Mounts, request, HttpStatusCode.Created);
        var again = await user.Client.PostAsync<MountInfo>(Routes.Mounts, request);
        Assert.Equal(first.RootNodeId, again.RootNodeId);

        await user.Client.ExpectAsync(HttpMethod.Post, Routes.Mounts, 409, ErrorCodes.AlreadyExists, request with { Name = "other" });
        Assert.Single((await user.Client.GetAsync<MountList>(Routes.Mounts)).Items, m => m.Id == first.Id);
    }

    [Fact]
    public async Task A_mount_id_that_belongs_to_someone_else_is_a_conflict_not_a_leak()
    {
        var a = await TestUser.CreateAsync(factory);
        var b = await TestUser.CreateAsync(factory);
        var mount = await a.CreateMountAsync("private");

        await b.Client.ExpectAsync(HttpMethod.Post, Routes.Mounts, 409, ErrorCodes.AlreadyExists, new CreateMountRequest(mount.Id, "private"));
        Assert.DoesNotContain((await b.Client.GetAsync<MountList>(Routes.Mounts)).Items, m => m.Id == mount.Id);
    }

    [Fact]
    public async Task Mount_names_are_validated()
    {
        var user = await TestUser.CreateAsync(factory);
        await user.Client.ExpectAsync(HttpMethod.Post, Routes.Mounts, 400, ErrorCodes.InvalidRequest, new CreateMountRequest(MountId.New(), "  "));
        var problem = await user.Client.ExpectAsync(
            HttpMethod.Post, Routes.Mounts, 400, ErrorCodes.LimitExceeded,
            new CreateMountRequest(MountId.New(), new string('x', DriveLimits.MountNameMaxLength + 1)));
        Assert.Equal(DriveLimits.MountNameMaxLength, problem.Limit);
    }

    [Fact]
    public async Task An_owner_shares_changes_and_removes_members_and_each_step_is_audited_and_announced()
    {
        var owner = await TestUser.CreateAsync(factory);
        var friend = await TestUser.CreateAsync(factory);
        var mount = await owner.CreateMountAsync();

        var added = await owner.Client.PostAsync<MemberInfo>(Routes.MountMembers(mount.Id), new ShareMountRequest(friend.Email, MountRole.Reader));
        Assert.Equal(MountRole.Reader, added.Role);

        // Repeating it changes nothing.
        await owner.Client.PostAsync<MemberInfo>(Routes.MountMembers(mount.Id), new ShareMountRequest(friend.Email, MountRole.Reader));

        Assert.Equal(MountRole.Reader, (await friend.Client.GetAsync<MountInfo>(Routes.Mount(mount.Id))).Role);
        await owner.Client.PostAsync<MemberInfo>(Routes.MountMembers(mount.Id), new ShareMountRequest(friend.Email, MountRole.Writer));
        var members = await owner.Client.GetAsync<MemberList>(Routes.MountMembers(mount.Id));
        Assert.Equal(2, members.Items.Count);
        Assert.Contains(members.Items, m => m.Email == friend.Email && m.Role == MountRole.Writer);

        await owner.Client.NoContentAsync(HttpMethod.Delete, Routes.MountMember(mount.Id, friend.UserId));
        await owner.Client.NoContentAsync(HttpMethod.Delete, Routes.MountMember(mount.Id, friend.UserId));
        await friend.Client.ExpectAsync(HttpMethod.Get, Routes.Mount(mount.Id), 404, ErrorCodes.NotFound);

        var audit = factory.WithDb(db => db.MembershipAudits
            .Where(a => a.MountId == mount.Id.Value)
            .OrderBy(a => a.Id)
            .Select(a => a.Action)
            .ToList());
        Assert.Equal(["added", "added", "role_changed", "removed"], audit);

        var feed = await owner.ChangesAsync(mount.Id, 0);
        Assert.Equal(3, feed.Changes.Count(c => c.Kind == ChangeKind.MembershipChanged));
    }

    [Fact]
    public async Task A_mount_always_keeps_an_owner()
    {
        var owner = await TestUser.CreateAsync(factory);
        var mount = await owner.CreateMountAsync();

        await owner.Client.ExpectAsync(HttpMethod.Delete, Routes.MountMember(mount.Id, owner.UserId), 400, ErrorCodes.InvalidRequest);
        await owner.Client.ExpectAsync(
            HttpMethod.Post, Routes.MountMembers(mount.Id), 400, ErrorCodes.InvalidRequest,
            new ShareMountRequest(owner.Email, MountRole.Writer));
    }

    [Fact]
    public async Task Sharing_with_an_unknown_email_is_not_found_and_a_bad_role_is_invalid()
    {
        var owner = await TestUser.CreateAsync(factory);
        var mount = await owner.CreateMountAsync();

        await owner.Client.ExpectAsync(HttpMethod.Post, Routes.MountMembers(mount.Id), 404, ErrorCodes.NotFound, new ShareMountRequest("nobody@test.local", MountRole.Reader));
        await owner.Client.ExpectAsync(HttpMethod.Post, Routes.MountMembers(mount.Id), 400, ErrorCodes.InvalidRequest, new ShareMountRequest(owner.Email, (MountRole)9));
    }

    [Fact]
    public async Task Removing_a_member_drops_the_leases_their_devices_held()
    {
        var owner = await TestUser.CreateAsync(factory);
        var writer = await TestUser.CreateAsync(factory);
        var mount = await owner.CreateMountAsync();
        await owner.ShareAsync(mount, writer, MountRole.Writer);
        var file = await owner.CreateFileAsync(mount, mount.RootNodeId, "f.txt");
        await writer.LeaseAsync(file.Id);

        await owner.Client.NoContentAsync(HttpMethod.Delete, Routes.MountMember(mount.Id, writer.UserId));

        var lease = await owner.LeaseAsync(file.Id);
        Assert.Null(lease.PreviousHolder);
    }
}
