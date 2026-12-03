using System.Net;
using Drive.Api.Tests.Infrastructure;
using Drive.Contracts;
using Drive.Contracts.Errors;
using Drive.Contracts.Mounts;
using Drive.Contracts.Nodes;
using Drive.Contracts.Sync;

namespace Drive.Api.Tests;

/// <summary>Checked deletes and renew-only lease renewal.</summary>
public sealed class ReviewFourTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    private async Task<(TestUser A, TestUser B, MountInfo Mount)> StartAsync()
    {
        var a = await TestUser.CreateAsync(factory);
        var b = await a.AddDeviceAsync();
        return (a, b, await a.CreateMountAsync());
    }

    private static Task<HttpResponseMessage> Delete(TestUser who, NodeInfo node, DeleteNodeRequest request) =>
        who.Client.SendAsync(HttpMethod.Post, Routes.NodeDelete(node.Id), request);

    private static async Task<bool> Exists(TestUser who, NodeInfo node)
    {
        using var response = await who.Client.SendAsync(HttpMethod.Get, Routes.Node(node.Id));
        return response.StatusCode == HttpStatusCode.OK;
    }

    private static async Task<string> DigestOfAsync(TestUser who, NodeInfo folder)
    {
        var rows = new List<(NodeId, long)>();
        var pending = new Queue<NodeId>([folder.Id]);
        while (pending.Count > 0)
        {
            var page = await who.Client.GetAsync<NodePage>(Routes.NodeChildren(pending.Dequeue()));
            foreach (var child in page.Items)
            {
                rows.Add((child.Id, child.Kind == NodeKind.File ? child.Version?.Number ?? 0 : 0));
                if (child.Kind == NodeKind.Folder)
                {
                    pending.Enqueue(child.Id);
                }
            }
        }

        return SubtreeDigest.Compute(rows);
    }

    // ---- 4: a delete carries what the caller saw ----

    [Fact]
    public async Task A_file_is_deleted_only_at_the_version_the_caller_saw()
    {
        var (a, b, mount) = await StartAsync();
        var file = await a.CreateNodeAsync(mount, mount.RootNodeId, "f.txt");
        await a.UploadAsync(file, TestUser.RandomBytes(500));

        // Another device commits version 2 after the caller looked at version 1.
        await b.UploadAsync(file, TestUser.RandomBytes(600));
        using var stale = await Delete(a, file, new DeleteNodeRequest(false, ExpectedVersion: 1));
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        Assert.Equal(ErrorCodes.VersionConflict, (await ApiClient.ReadAsync<ApiProblem>(stale)).Code);
        Assert.True(await Exists(a, file));

        using var fresh = await Delete(a, file, new DeleteNodeRequest(false, ExpectedVersion: 2));
        Assert.Equal(HttpStatusCode.NoContent, fresh.StatusCode);
        Assert.False(await Exists(a, file));

        // Deleting what is already gone still succeeds.
        using var again = await Delete(a, file, new DeleteNodeRequest(false, ExpectedVersion: 2));
        Assert.Equal(HttpStatusCode.NoContent, again.StatusCode);
    }

    [Fact]
    public async Task A_file_delete_without_the_version_seen_is_refused()
    {
        var (a, _, mount) = await StartAsync();
        var file = await a.CreateNodeAsync(mount, mount.RootNodeId, "f.txt");

        await a.Client.ExpectAsync(HttpMethod.Post, Routes.NodeDelete(file.Id), 400, ErrorCodes.InvalidRequest, new DeleteNodeRequest(false));
        Assert.True(await Exists(a, file));
    }

    [Fact]
    public async Task A_folder_that_gained_a_file_is_not_deleted_non_recursively()
    {
        var (a, b, mount) = await StartAsync();
        var folder = await a.CreateNodeAsync(mount, mount.RootNodeId, "d", NodeKind.Folder);

        // The caller saw it empty; the other device adds a file before the delete arrives.
        var added = await b.CreateNodeAsync(mount, folder.Id, "late.txt");
        await a.Client.ExpectAsync(HttpMethod.Post, Routes.NodeDelete(folder.Id), 409, ErrorCodes.NotEmpty, new DeleteNodeRequest(false));
        Assert.True(await Exists(a, folder));
        Assert.True(await Exists(a, added));

        // Emptied, it goes.
        await b.Client.NoContentAsync(HttpMethod.Delete, Routes.Node(added.Id));
        using var done = await Delete(a, folder, new DeleteNodeRequest(false));
        Assert.Equal(HttpStatusCode.NoContent, done.StatusCode);
        Assert.False(await Exists(a, folder));
    }

    [Fact]
    public async Task A_recursive_delete_removes_exactly_the_subtree_the_caller_saw()
    {
        var (a, _, mount) = await StartAsync();
        var folder = await a.CreateNodeAsync(mount, mount.RootNodeId, "d", NodeKind.Folder);
        var inner = await a.CreateNodeAsync(mount, folder.Id, "inner", NodeKind.Folder);
        var one = await a.CreateNodeAsync(mount, folder.Id, "one.txt");
        var two = await a.CreateNodeAsync(mount, inner.Id, "two.txt");
        await a.UploadAsync(two, TestUser.RandomBytes(300));
        var digest = await DigestOfAsync(a, folder);

        // A required field missing is not a delete.
        await a.Client.ExpectAsync(HttpMethod.Post, Routes.NodeDelete(folder.Id), 400, ErrorCodes.InvalidRequest, new DeleteNodeRequest(true));

        using var done = await Delete(a, folder, new DeleteNodeRequest(true, ExpectedDescendantCount: 3, ExpectedSubtreeDigest: digest));
        Assert.Equal(HttpStatusCode.NoContent, done.StatusCode);
        foreach (var gone in new[] { folder, inner, one, two })
        {
            Assert.False(await Exists(a, gone));
        }
    }

    [Fact]
    public async Task A_recursive_delete_refuses_a_subtree_that_changed_and_deletes_nothing()
    {
        var (a, b, mount) = await StartAsync();
        var folder = await a.CreateNodeAsync(mount, mount.RootNodeId, "d", NodeKind.Folder);
        var kept = await a.CreateNodeAsync(mount, folder.Id, "kept.txt");
        await a.UploadAsync(kept, TestUser.RandomBytes(300));
        var seen = await DigestOfAsync(a, folder);

        // A new file beneath the folder.
        var late = await b.CreateNodeAsync(mount, folder.Id, "late.txt");
        await a.Client.ExpectAsync(
            HttpMethod.Post, Routes.NodeDelete(folder.Id), 409, ErrorCodes.SubtreeChanged,
            new DeleteNodeRequest(true, ExpectedDescendantCount: 1, ExpectedSubtreeDigest: seen));
        Assert.True(await Exists(a, folder) && await Exists(a, late) && await Exists(a, kept));

        // A new version of a file the caller saw: same ids, same count, different digest.
        await b.Client.NoContentAsync(HttpMethod.Delete, Routes.Node(late.Id));
        await b.UploadAsync(kept, TestUser.RandomBytes(400));
        var head = await HeadAsync(a, mount);
        await a.Client.ExpectAsync(
            HttpMethod.Post, Routes.NodeDelete(folder.Id), 409, ErrorCodes.SubtreeChanged,
            new DeleteNodeRequest(true, ExpectedDescendantCount: 1, ExpectedSubtreeDigest: seen));
        Assert.True(await Exists(a, folder) && await Exists(a, kept));

        // The refusal wrote nothing to the feed.
        Assert.Equal(head, await HeadAsync(a, mount));
    }

    private static async Task<long> HeadAsync(TestUser who, MountInfo mount) => (await who.ChangesAsync(mount.Id, 0)).HeadSeq;

    // ---- 5: renewal can never take a lease ----

    [Fact]
    public async Task The_holder_renews_at_its_generation_and_the_expiry_moves()
    {
        var (a, _, mount) = await StartAsync();
        var file = await a.CreateNodeAsync(mount, mount.RootNodeId, "f.txt");
        var held = await a.LeaseAsync(file.Id);

        factory.Clock.Advance(TimeSpan.FromHours(2));
        await a.RenewAsync();
        var renewed = await a.Client.PostAsync<RenewLeaseItem>(Routes.NodeLeaseRenew(file.Id), new RenewLeaseRequest(held.Generation));

        Assert.Null(renewed.ErrorCode);
        Assert.Equal(held.Generation, renewed.Lease!.Generation);
        Assert.Equal(a.DeviceId, renewed.Lease.DeviceId);
        Assert.Equal(held.ExpiresAt.AddHours(2), renewed.Lease.ExpiresAt);
    }

    [Fact]
    public async Task A_renewal_never_takes_a_lease_another_device_took_in_between()
    {
        var (a, b, mount) = await StartAsync();
        var file = await a.CreateNodeAsync(mount, mount.RootNodeId, "f.txt");
        var first = await a.LeaseAsync(file.Id);
        var taken = await b.LeaseAsync(file.Id);
        var head = await HeadAsync(a, mount);

        var refused = await a.Client.PostAsync<RenewLeaseItem>(Routes.NodeLeaseRenew(file.Id), new RenewLeaseRequest(first.Generation));

        Assert.Equal(ErrorCodes.LeaseTaken, refused.ErrorCode);
        Assert.Null(refused.Lease);
        Assert.Equal(b.DeviceId, refused.CurrentHolder);
        Assert.Equal(taken.Generation, refused.CurrentGeneration);

        // Nothing moved: B still holds it at the same generation and expiry, and the feed is untouched.
        var stillB = await b.Client.PostAsync<RenewLeaseItem>(Routes.NodeLeaseRenew(file.Id), new RenewLeaseRequest(taken.Generation));
        Assert.Null(stillB.ErrorCode);
        Assert.Equal(head, await HeadAsync(a, mount));
    }

    [Fact]
    public async Task A_renewal_says_whether_the_lease_was_never_held_lapsed_or_granted_again()
    {
        var (a, b, mount) = await StartAsync();
        var never = await a.CreateNodeAsync(mount, mount.RootNodeId, "never.txt");
        var released = await a.CreateNodeAsync(mount, mount.RootNodeId, "released.txt");
        var regranted = await a.CreateNodeAsync(mount, mount.RootNodeId, "regranted.txt");

        var neverResult = await a.Client.PostAsync<RenewLeaseItem>(Routes.NodeLeaseRenew(never.Id), new RenewLeaseRequest(1));
        Assert.Equal(ErrorCodes.LeaseNotHeld, neverResult.ErrorCode);
        Assert.Equal(0, neverResult.CurrentGeneration);

        var held = await a.LeaseAsync(released.Id);
        await a.Client.NoContentAsync(HttpMethod.Delete, Routes.NodeLease(released.Id));
        var lapsed = await a.Client.PostAsync<RenewLeaseItem>(Routes.NodeLeaseRenew(released.Id), new RenewLeaseRequest(held.Generation));
        Assert.Equal(ErrorCodes.LeaseLapsed, lapsed.ErrorCode);
        Assert.Null(lapsed.CurrentHolder);
        Assert.Equal(held.Generation, lapsed.CurrentGeneration);
        Assert.Null(await HolderAsync(b, released));

        var one = await a.LeaseAsync(regranted.Id);
        await b.LeaseAsync(regranted.Id);
        var back = await a.LeaseAsync(regranted.Id);
        var stale = await a.Client.PostAsync<RenewLeaseItem>(Routes.NodeLeaseRenew(regranted.Id), new RenewLeaseRequest(one.Generation));
        Assert.Equal(ErrorCodes.LeaseStale, stale.ErrorCode);
        Assert.Equal(a.DeviceId, stale.CurrentHolder);
        Assert.Equal(back.Generation, stale.CurrentGeneration);
        Assert.NotEqual(one.Generation, back.Generation);
    }

    /// <summary>Who holds a file's lease, found without taking it: a renewal at generation 0 reports the current holder.</summary>
    private static async Task<DeviceId?> HolderAsync(TestUser who, NodeInfo file) =>
        (await who.Client.PostAsync<RenewLeaseItem>(Routes.NodeLeaseRenew(file.Id), new RenewLeaseRequest(0))).CurrentHolder;

    [Fact]
    public async Task A_batch_renewal_answers_each_item_in_order_and_isolates_refusals()
    {
        var (a, b, mount) = await StartAsync();
        var mine = await a.CreateNodeAsync(mount, mount.RootNodeId, "mine.txt");
        var theirs = await a.CreateNodeAsync(mount, mount.RootNodeId, "theirs.txt");
        var folder = await a.CreateNodeAsync(mount, mount.RootNodeId, "d", NodeKind.Folder);
        var heldMine = await a.LeaseAsync(mine.Id);
        var heldTheirs = await a.LeaseAsync(theirs.Id);
        await b.LeaseAsync(theirs.Id);
        var missing = NodeId.New();

        var response = await a.Client.PostAsync<BatchRenewResponse>(
            Routes.MountLeasesRenew(mount.Id),
            new BatchRenewRequest(
            [
                new RenewLeaseEntry(theirs.Id, heldTheirs.Generation),
                new RenewLeaseEntry(mine.Id, heldMine.Generation),
                new RenewLeaseEntry(folder.Id, 1),
                new RenewLeaseEntry(missing, 1),
            ]));

        Assert.Equal([theirs.Id, mine.Id, folder.Id, missing], response.Items.Select(i => i.NodeId));
        Assert.Equal([ErrorCodes.LeaseTaken, null, ErrorCodes.InvalidRequest, ErrorCodes.NotFound], response.Items.Select(i => i.ErrorCode));
        Assert.Equal(heldMine.Generation, response.Items[1].Lease!.Generation);
    }

    [Fact]
    public async Task A_batch_renewal_with_a_null_entry_is_a_bad_request_and_a_reader_cannot_renew()
    {
        var (a, _, mount) = await StartAsync();
        var file = await a.CreateNodeAsync(mount, mount.RootNodeId, "f.txt");
        var held = await a.LeaseAsync(file.Id);

        using var nullEntry = await a.Client.SendAsync(
            HttpMethod.Post, Routes.MountLeasesRenew(mount.Id),
            content: new StringContent("{\"items\":[null]}", System.Text.Encoding.UTF8, DriveMediaTypes.Json));
        Assert.Equal(HttpStatusCode.BadRequest, nullEntry.StatusCode);

        var reader = await TestUser.CreateAsync(factory);
        await a.ShareAsync(mount, reader, MountRole.Reader);
        await reader.Client.ExpectAsync(
            HttpMethod.Post, Routes.NodeLeaseRenew(file.Id), 403, ErrorCodes.InsufficientRole, new RenewLeaseRequest(held.Generation));
    }
}
