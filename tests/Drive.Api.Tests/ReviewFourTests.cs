using System.Net;
using Drive.Api.Tests.Infrastructure;
using Drive.Contracts;
using Drive.Contracts.Auth;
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
        await b.Client.DeleteNodeAsync(added.Id);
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
        await b.Client.DeleteNodeAsync(late.Id);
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
        var file = await a.CreateFileAsync(mount, mount.RootNodeId, "f.txt");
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
        var regranted = await a.CreateFileAsync(mount, mount.RootNodeId, "regranted.txt");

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
        var theirs = await a.CreateFileAsync(mount, mount.RootNodeId, "theirs.txt");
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

    // ---- 10: progress belongs to the uploads the pack carries ----

    private async Task<(NodeInfo Node, UploadSessionId Session, byte[] Content)> DeclareAsync(TestUser who, MountInfo mount, string name)
    {
        var node = await who.CreateNodeAsync(mount, mount.RootNodeId, name);
        await who.LeaseAsync(node.Id);
        var content = TestUser.RandomBytes(900);
        var session = UploadSessionId.New();
        var chunk = new ChunkRef(ContentHash.Compute(content), content.Length);
        await who.Client.PostAsync<DeclareIntentResponse>(
            Routes.NodeIntent(node.Id), new DeclareIntentRequest(session, 0, chunk.Hash, content.Length, [chunk]));
        return (node, session, content);
    }

    private static async Task SendMountPackAsync(TestUser who, MountInfo mount, byte[] content)
    {
        var writer = new ChunkPackWriter();
        Assert.True(writer.TryAdd(ContentHash.Compute(content), content));
        var body = new ByteArrayContent(await writer.ToArrayAsync());
        body.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(DriveMediaTypes.ChunkPack);
        using var response = await who.Client.SendAsync(HttpMethod.Put, Routes.MountChunks(mount.Id), content: body);
        await ApiClient.EnsureAsync(response, HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_pack_extends_only_the_uploads_it_carries_chunks_of_and_only_while_their_lease_is_theirs()
    {
        var (a, _, mount) = await StartAsync();
        var carried = await DeclareAsync(a, mount, "carried.txt");
        var abandoned = await DeclareAsync(a, mount, "abandoned.txt");
        var unleased = await DeclareAsync(a, mount, "unleased.txt");
        await factory.ExecuteAsync($"DELETE FROM Leases WHERE NodeId = '{unleased.Node.Id}'");
        DateTimeOffset ExpiryOf(UploadSessionId id) => factory.WithDb(db => db.UploadSessions.Single(s => s.Id == id.Value).ExpiresAt);
        var before = ExpiryOf(carried.Session);

        factory.Clock.Advance(TimeSpan.FromHours(1));
        await a.RenewAsync();
        await SendMountPackAsync(a, mount, carried.Content);
        await SendMountPackAsync(a, mount, unleased.Content);

        Assert.True(ExpiryOf(carried.Session) > before, "the carried upload was not extended");
        Assert.Equal(before, ExpiryOf(abandoned.Session));
        Assert.Equal(before, ExpiryOf(unleased.Session));
        var lease = factory.WithDb(db => db.Leases.Single(l => l.NodeId == carried.Node.Id.Value).ExpiresAt);
        Assert.Equal(ExpiryOf(carried.Session), lease);
    }

    // ---- 13: a null batch item ----

    [Fact]
    public async Task A_null_item_is_refused_with_a_bad_request_in_every_batch_that_takes_items()
    {
        var (a, _, mount) = await StartAsync();
        foreach (var route in new[] { Routes.MountIntentsBatch(mount.Id), Routes.MountNodesBatch(mount.Id) })
        {
            using var response = await a.Client.SendAsync(
                HttpMethod.Post, route, content: new StringContent("{\"items\":[null]}", System.Text.Encoding.UTF8, DriveMediaTypes.Json));
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Equal(ErrorCodes.InvalidRequest, (await ApiClient.ReadAsync<ApiProblem>(response)).Code);
        }
    }

    // ---- 11: blobs a failed pack left behind ----

    [Fact]
    public async Task The_sweep_removes_old_blobs_no_row_refers_to_and_leaves_referenced_and_young_ones()
    {
        var (a, _, mount) = await StartAsync();
        var kept = await a.CreateNodeAsync(mount, mount.RootNodeId, "kept.txt");
        var upload = await a.UploadAsync(kept, TestUser.RandomBytes(800));
        var keptHash = upload.Chunks[0].Hash;

        var store = new Drive.Api.Storage.BlobChunkStore(Drive.Api.Storage.BlobChunkStore.CreateContainer(
            factory.BlobConnectionString, new Drive.Api.Infrastructure.StorageOptions { Container = factory.ContainerName }));
        var orphan = TestUser.RandomBytes(300);
        var orphanHash = ContentHash.Compute(orphan);
        await store.PutAsync(mount.Id.Value, orphanHash, orphan, CancellationToken.None);

        // Just written: could be a pack still on its way to inserting its rows.
        var young = await factory.SweepAsync();
        Assert.Equal(0, young.OrphanBlobsRemoved);
        Assert.True(await factory.BlobExistsAsync(mount.Id, orphanHash));

        await factory.AdvanceAsync(TimeSpan.FromHours(50), a);
        var late = await factory.SweepAsync();

        Assert.Equal(1, late.OrphanBlobsRemoved);
        Assert.False(await factory.BlobExistsAsync(mount.Id, orphanHash));
        Assert.True(await factory.BlobExistsAsync(mount.Id, keptHash));
    }

    [Fact]
    public void Declare_replay_reads_the_manifest_only_of_sessions_that_could_match_an_item()
    {
        var mount = Guid.NewGuid();
        var device = Guid.NewGuid();
        var node = NodeId.New();
        var chunk = new ChunkRef(ContentHash.Compute([1]), 1);
        var item = new BatchIntentItem(UploadSessionId.New(), node, null, 0, chunk.Hash, 1, [chunk]);
        var prepared = new[] { new Drive.Api.Endpoints.BatchEndpoints.PreparedIntent(item, [chunk], null, null, null, null) };

        Drive.Api.Data.UploadSession Stored(Action<Drive.Api.Data.UploadSession>? change = null)
        {
            var session = new Drive.Api.Data.UploadSession { Id = item.UploadSessionId.Value, NodeId = node.Value, MountId = mount, DeviceId = device, ChunkCount = 1 };
            change?.Invoke(session);
            return session;
        }

        Assert.Single(Drive.Api.Endpoints.BatchEndpoints.ReplayCandidates([Stored()], prepared, mount, device));
        Assert.Empty(Drive.Api.Endpoints.BatchEndpoints.ReplayCandidates([Stored(s => s.ChunkCount = 5_000)], prepared, mount, device));
        Assert.Empty(Drive.Api.Endpoints.BatchEndpoints.ReplayCandidates([Stored(s => s.NodeId = Guid.NewGuid())], prepared, mount, device));
        Assert.Empty(Drive.Api.Endpoints.BatchEndpoints.ReplayCandidates([Stored(s => s.DeviceId = Guid.NewGuid())], prepared, mount, device));
        Assert.Empty(Drive.Api.Endpoints.BatchEndpoints.ReplayCandidates([Stored(s => s.MountId = Guid.NewGuid())], prepared, mount, device));
        Assert.Empty(Drive.Api.Endpoints.BatchEndpoints.ReplayCandidates([Stored(s => s.Id = Guid.NewGuid())], prepared, mount, device));
    }

    // ---- 12: key rotation does not fork a refresh family ----

    [Fact]
    public async Task A_replay_inside_the_grace_after_a_signing_key_rotation_gets_the_same_successor_not_a_sibling()
    {
        var user = await TestUser.CreateAsync(factory);
        var first = user.Tokens.RefreshToken;
        var before = new ApiClient(factory.CreateClient());
        var second = await before.PostAsync<TokenResponse>(Routes.Refresh, new RefreshRequest(first));

        // The deployment moves to a new signing key, keeping the old one as the previous key.
        const string NewKey = "rotated-signing-key-for-tests-0123456789abcdef0123";
        using var rotated = factory.WithWebHostBuilder(host => host
            .UseSetting("Drive:Auth:SigningKey", NewKey)
            .UseSetting("Drive:Auth:PreviousSigningKey", ApiFactory.CurrentKey));
        var after = new ApiClient(rotated.CreateClient());

        var retry = await after.PostAsync<TokenResponse>(Routes.Refresh, new RefreshRequest(first));

        Assert.Equal(second.RefreshToken, retry.RefreshToken);
        Assert.Equal(1, factory.WithDb(db => db.RefreshTokens.Count(t => t.UserId == user.UserId.Value && t.DeviceId == user.DeviceId.Value && t.UsedAt == null && t.RevokedAt == null)));
    }

    [Fact]
    public async Task A_rotated_token_whose_chain_is_gone_inside_the_grace_mints_nothing()
    {
        var user = await TestUser.CreateAsync(factory);
        var first = user.Tokens.RefreshToken;
        var client = new ApiClient(factory.CreateClient());
        await client.PostAsync<TokenResponse>(Routes.Refresh, new RefreshRequest(first));
        var live = factory.WithDb(db => db.RefreshTokens.Count(t => t.UserId == user.UserId.Value && t.RevokedAt == null));

        // The successor can no longer be reproduced (here it expired); a new one must not be issued beside it.
        await factory.ExecuteAsync($"UPDATE RefreshTokens SET ExpiresAt = '{factory.Clock.GetUtcNow().AddMinutes(-1).UtcDateTime:yyyy-MM-ddTHH:mm:ss}' WHERE UserId = '{user.UserId.Value}' AND UsedAt IS NULL");
        await client.ExpectAsync(HttpMethod.Post, Routes.Refresh, 401, ErrorCodes.Unauthorized, new RefreshRequest(first));

        Assert.Equal(live, factory.WithDb(db => db.RefreshTokens.Count(t => t.UserId == user.UserId.Value && t.RevokedAt == null)));
    }

    [Fact]
    public async Task The_old_unchecked_delete_route_is_gone_and_the_checked_route_is_the_only_way_to_delete()
    {
        var (a, _, mount) = await StartAsync();
        var file = await a.CreateNodeAsync(mount, mount.RootNodeId, "f.txt");

        using var old = await a.Client.SendAsync(HttpMethod.Delete, Routes.Node(file.Id));

        Assert.Equal(HttpStatusCode.MethodNotAllowed, old.StatusCode);
        Assert.True(await Exists(a, file));
        using var checkedDelete = await Delete(a, file, new DeleteNodeRequest(false, ExpectedVersion: 0));
        Assert.Equal(HttpStatusCode.NoContent, checkedDelete.StatusCode);
        Assert.False(await Exists(a, file));
    }

    // ---- names that differ only by trailing spaces ----

    [Fact]
    public async Task Names_that_differ_only_by_a_trailing_space_are_two_names_on_every_route_and_never_a_server_error()
    {
        var (a, _, mount) = await StartAsync();
        var root = mount.RootNodeId;

        // The single route: two distinct files, and each name still conflicts with itself and with its case twin.
        var plain = await a.CreateNodeAsync(mount, root, "file");
        var spaced = await a.CreateNodeAsync(mount, root, "file ");
        Assert.Equal("file ", spaced.Name);
        await a.Client.ExpectAsync(HttpMethod.Post, Routes.MountNodes(mount.Id), 409, ErrorCodes.NameConflict, new CreateNodeRequest(NodeId.New(), root, "FILE ", NodeKind.File));
        await a.Client.ExpectAsync(HttpMethod.Post, Routes.MountNodes(mount.Id), 409, ErrorCodes.NameConflict, new CreateNodeRequest(NodeId.New(), root, "File", NodeKind.File));

        // Rename and move are held to the same rule.
        var other = await a.CreateNodeAsync(mount, root, "other");
        await a.Client.ExpectAsync(HttpMethod.Patch, Routes.Node(other.Id), 409, ErrorCodes.NameConflict, new UpdateNodeRequest("file ", null));
        var renamed = await a.Client.SendAsync<NodeInfo>(HttpMethod.Patch, Routes.Node(other.Id), new UpdateNodeRequest("file  ", null));
        Assert.Equal("file  ", renamed.Name);

        // One batch holding such a pair used to roll everything back with a 500; a collision inside it is that item's own answer.
        var batch = await a.Client.PostAsync<BatchCreateNodesResponse>(Routes.MountNodesBatch(mount.Id), new BatchCreateNodesRequest(
        [
            new CreateNodeRequest(NodeId.New(), root, "b", NodeKind.File),
            new CreateNodeRequest(NodeId.New(), root, "b ", NodeKind.File),
            new CreateNodeRequest(NodeId.New(), root, "B ", NodeKind.File),
            new CreateNodeRequest(NodeId.New(), root, "file ", NodeKind.File),
            new CreateNodeRequest(NodeId.New(), root, "file.", NodeKind.File),
            new CreateNodeRequest(NodeId.New(), root, "file\u00A0", NodeKind.File),
        ]));
        Assert.Equal([null, null, ErrorCodes.NameConflict, ErrorCodes.NameConflict, null, null], batch.Items.Select(i => i.ErrorCode));

        // Declaring uploads that create files takes the same path.
        var content = TestUser.RandomBytes(300);
        var chunk = new ChunkRef(ContentHash.Compute(content), content.Length);
        BatchIntentItem Create(string name) => new(UploadSessionId.New(), NodeId.New(), new NewFile(root, name), 0, chunk.Hash, content.Length, [chunk]);
        var declared = await a.Client.PostAsync<BatchDeclareIntentsResponse>(
            Routes.MountIntentsBatch(mount.Id), new BatchDeclareIntentsRequest([Create("c"), Create("c "), Create("file ")]));
        Assert.Equal([null, null, ErrorCodes.NameConflict], declared.Items.Select(i => i.ErrorCode));
        Assert.True(await Exists(a, plain));
    }
}
