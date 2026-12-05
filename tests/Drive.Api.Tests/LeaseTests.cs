using System.Net;
using Drive.Api.Tests.Infrastructure;
using Drive.Contracts;
using Drive.Contracts.Errors;
using Drive.Contracts.Mounts;
using Drive.Contracts.Nodes;
using Drive.Contracts.Sync;

namespace Drive.Api.Tests;

public sealed class LeaseTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    private sealed record Setup(TestUser A, TestUser B, MountInfo Mount, NodeInfo File);

    /// <summary>A owns the mount; B is a writer on it. The file has a first version and starts with no lease.</summary>
    private async Task<Setup> StartAsync(MountRole bRole = MountRole.Writer)
    {
        var a = await TestUser.CreateAsync(factory);
        var b = await TestUser.CreateAsync(factory);
        var mount = await a.CreateMountAsync();
        await a.ShareAsync(mount, b, bRole);
        var file = await a.CreateFileAsync(mount, mount.RootNodeId, "f.txt");
        return new Setup(a, b, mount, file);
    }

    private static async Task<UploadSessionId> DeclareAsync(TestUser who, NodeInfo file, byte[] content)
    {
        var id = UploadSessionId.New();
        var parts = TestUser.Split(content, 1024);
        var current = await who.Client.GetAsync<NodeInfo>(Routes.Node(file.Id));
        await who.Client.PostAsync<DeclareIntentResponse>(
            Routes.NodeIntent(file.Id),
            new DeclareIntentRequest(id, current.Version?.Number ?? 0, ContentHash.Compute(content), content.Length, parts.Select(p => p.Ref).ToList()));
        return id;
    }

    [Fact]
    public async Task A_free_file_is_leased_and_asking_again_is_idempotent()
    {
        var s = await StartAsync();

        var first = await s.A.LeaseAsync(s.File.Id);
        Assert.Equal(s.A.DeviceId, first.DeviceId);
        Assert.Equal(LeaseState.Held, first.State);
        Assert.Equal(1, first.Version?.Number);
        Assert.Null(first.PreviousHolder);
        Assert.Equal(factory.Clock.GetUtcNow().AddHours(24), first.ExpiresAt);

        var again = await s.A.LeaseAsync(s.File.Id);
        Assert.Equal(first.DeviceId, again.DeviceId);
        Assert.Null(again.PreviousHolder);
        Assert.DoesNotContain((await s.A.ChangesAsync(s.Mount.Id, 0)).Changes, c => c.Kind == ChangeKind.LeaseRevoked);
    }

    [Fact]
    public async Task The_lease_reports_the_current_version()
    {
        var s = await StartAsync();
        var upload = await s.A.UploadAsync(s.File, TestUser.RandomBytes(3000));

        var lease = await s.B.LeaseAsync(s.File.Id);
        Assert.Equal(upload.Commit.Version.Id, lease.Version!.Id);
    }

    [Fact]
    public async Task Only_files_can_be_leased()
    {
        var s = await StartAsync();
        await s.A.Client.ExpectAsync(HttpMethod.Put, Routes.NodeLease(s.Mount.RootNodeId), 400, ErrorCodes.InvalidRequest);
    }

    [Fact]
    public async Task Taking_a_lease_from_another_device_tells_the_old_holder_through_its_feed()
    {
        var s = await StartAsync();
        await s.A.LeaseAsync(s.File.Id);
        var head = (await s.A.ChangesAsync(s.Mount.Id, 0)).HeadSeq;

        var taken = await s.B.LeaseAsync(s.File.Id);
        Assert.Equal(s.B.DeviceId, taken.DeviceId);
        Assert.Equal(s.A.DeviceId, taken.PreviousHolder);

        var feed = await s.A.ChangesAsync(s.Mount.Id, head);
        var revoked = Assert.Single(feed.Changes);
        Assert.Equal(ChangeKind.LeaseRevoked, revoked.Kind);
        Assert.Equal(s.File.Id, revoked.NodeId);
        Assert.Equal(s.A.DeviceId, revoked.TargetDeviceId);
        Assert.Equal(s.B.DeviceId, revoked.OriginDeviceId);

        // And A can no longer upload without asking again.
        await s.A.Client.ExpectAsync(
            HttpMethod.Post, Routes.NodeIntent(s.File.Id), 409, ErrorCodes.LeaseNotHeld,
            new DeclareIntentRequest(UploadSessionId.New(), 0, ContentHash.Compute([1]), 1, [new ChunkRef(ContentHash.Compute([1]), 1)]));
    }

    [Fact]
    public async Task A_declared_intent_blocks_other_devices_until_the_commit()
    {
        var s = await StartAsync();
        await s.A.LeaseAsync(s.File.Id);
        var content = TestUser.RandomBytes(2500);
        var session = await DeclareAsync(s.A, s.File, content);

        var refusal = await s.B.Client.ExpectAsync(HttpMethod.Put, Routes.NodeLease(s.File.Id), 409, ErrorCodes.PendingUpload);
        Assert.NotNull(refusal.Detail);
        var held = await s.A.Client.GetAsync<UploadStatus>(Routes.Upload(session));
        Assert.Equal(UploadState.Open, held.State);

        await s.A.SendMissingAsync(session, held.MissingChunks, TestUser.Split(content, 1024));
        await s.A.Client.SendAsync<CommitUploadResponse>(HttpMethod.Post, Routes.UploadCommit(session));

        var taken = await s.B.LeaseAsync(s.File.Id);
        Assert.Equal(s.A.DeviceId, taken.PreviousHolder);
        Assert.Equal(2, taken.Version!.Number);
    }

    [Fact]
    public async Task The_same_device_keeps_its_lease_while_it_has_an_intent_open()
    {
        var s = await StartAsync();
        await s.A.LeaseAsync(s.File.Id);
        await DeclareAsync(s.A, s.File, TestUser.RandomBytes(100));

        var again = await s.A.LeaseAsync(s.File.Id);
        Assert.Equal(LeaseState.Declared, again.State);
    }

    [Fact]
    public async Task An_intent_that_makes_no_progress_expires_and_frees_the_file()
    {
        var s = await StartAsync();
        await s.A.LeaseAsync(s.File.Id);
        var session = await DeclareAsync(s.A, s.File, TestUser.RandomBytes(100));

        await factory.AdvanceAsync(TimeSpan.FromHours(DriveLimits.IntentExpiryHours) + TimeSpan.FromMinutes(1), s.A, s.B);

        var taken = await s.B.LeaseAsync(s.File.Id);
        Assert.Equal(s.A.DeviceId, taken.PreviousHolder);
        await s.A.Client.ExpectAsync(HttpMethod.Post, Routes.UploadCommit(session), 410, ErrorCodes.UploadExpired);
        var status = await s.A.Client.GetAsync<UploadStatus>(Routes.Upload(session));
        Assert.Equal(UploadState.Expired, status.State);
    }

    [Fact]
    public async Task A_lapsed_lease_can_be_taken_and_the_old_holder_is_still_told()
    {
        var s = await StartAsync();
        await s.A.LeaseAsync(s.File.Id);
        var head = (await s.A.ChangesAsync(s.Mount.Id, 0)).HeadSeq;

        await factory.AdvanceAsync(TimeSpan.FromHours(25), s.A, s.B);

        await s.B.LeaseAsync(s.File.Id);
        var feed = await s.A.ChangesAsync(s.Mount.Id, head);
        Assert.Equal(s.A.DeviceId, Assert.Single(feed.Changes).TargetDeviceId);
    }

    [Fact]
    public async Task Releasing_is_idempotent_and_only_the_holder_can_do_it()
    {
        var s = await StartAsync();
        await s.A.LeaseAsync(s.File.Id);

        await s.B.Client.NoContentAsync(HttpMethod.Delete, Routes.NodeLease(s.File.Id));
        var stillA = await s.A.LeaseAsync(s.File.Id);
        Assert.Null(stillA.PreviousHolder);

        await s.A.Client.NoContentAsync(HttpMethod.Delete, Routes.NodeLease(s.File.Id));
        await s.A.Client.NoContentAsync(HttpMethod.Delete, Routes.NodeLease(s.File.Id));

        var head = (await s.A.ChangesAsync(s.Mount.Id, 0)).HeadSeq;
        var free = await s.B.LeaseAsync(s.File.Id);
        Assert.Null(free.PreviousHolder);
        Assert.Equal(head, (await s.A.ChangesAsync(s.Mount.Id, 0)).HeadSeq);
    }

    [Fact]
    public async Task Releasing_the_lease_aborts_an_open_intent()
    {
        var s = await StartAsync();
        await s.A.LeaseAsync(s.File.Id);
        var session = await DeclareAsync(s.A, s.File, TestUser.RandomBytes(100));

        await s.A.Client.NoContentAsync(HttpMethod.Delete, Routes.NodeLease(s.File.Id));

        Assert.Equal(UploadState.Aborted, (await s.A.Client.GetAsync<UploadStatus>(Routes.Upload(session))).State);
        await s.B.LeaseAsync(s.File.Id);
    }

    [Fact]
    public async Task An_owner_unlock_clears_lease_and_intent_and_tells_the_holder()
    {
        var s = await StartAsync();
        await s.B.LeaseAsync(s.File.Id);
        var session = await DeclareAsync(s.B, s.File, TestUser.RandomBytes(100));
        var head = (await s.A.ChangesAsync(s.Mount.Id, 0)).HeadSeq;

        await s.A.Client.NoContentAsync(HttpMethod.Post, Routes.NodeUnlock(s.File.Id));

        var feed = await s.B.ChangesAsync(s.Mount.Id, head);
        var revoked = Assert.Single(feed.Changes);
        Assert.Equal(ChangeKind.LeaseRevoked, revoked.Kind);
        Assert.Equal(s.B.DeviceId, revoked.TargetDeviceId);
        Assert.Equal(UploadState.Aborted, (await s.B.Client.GetAsync<UploadStatus>(Routes.Upload(session))).State);
        await s.B.Client.ExpectAsync(HttpMethod.Post, Routes.UploadCommit(session), 410, ErrorCodes.UploadExpired);

        var lease = await s.A.LeaseAsync(s.File.Id);
        Assert.Null(lease.PreviousHolder);
    }

    [Fact]
    public async Task Unlock_is_owner_only_and_repeating_it_is_harmless()
    {
        var s = await StartAsync();
        await s.A.LeaseAsync(s.File.Id);

        await s.B.Client.ExpectAsync(HttpMethod.Post, Routes.NodeUnlock(s.File.Id), 403, ErrorCodes.InsufficientRole);
        await s.A.Client.NoContentAsync(HttpMethod.Post, Routes.NodeUnlock(s.File.Id));
        var head = (await s.A.ChangesAsync(s.Mount.Id, 0)).HeadSeq;
        await s.A.Client.NoContentAsync(HttpMethod.Post, Routes.NodeUnlock(s.File.Id));
        Assert.Equal(head, (await s.A.ChangesAsync(s.Mount.Id, 0)).HeadSeq);
    }

    [Fact]
    public async Task A_reader_cannot_take_a_lease()
    {
        var s = await StartAsync(MountRole.Reader);
        await s.B.Client.ExpectAsync(HttpMethod.Put, Routes.NodeLease(s.File.Id), 403, ErrorCodes.InsufficientRole);
    }

    [Fact]
    public async Task A_batch_answers_per_node_in_request_order()
    {
        var s = await StartAsync();
        var free = await s.A.CreateFileAsync(s.Mount, s.Mount.RootNodeId, "free");
        var pending = await s.A.CreateFileAsync(s.Mount, s.Mount.RootNodeId, "pending");
        var folder = await s.A.CreateNodeAsync(s.Mount, s.Mount.RootNodeId, "dir", NodeKind.Folder);
        await s.A.LeaseAsync(pending.Id);
        await DeclareAsync(s.A, pending, TestUser.RandomBytes(10));
        var missing = NodeId.New();

        var response = await s.B.Client.PostAsync<BatchLeaseResponse>(
            Routes.MountLeasesBatch(s.Mount.Id),
            new BatchLeaseRequest([free.Id, pending.Id, folder.Id, missing, free.Id]));

        Assert.Equal([free.Id, pending.Id, folder.Id, missing, free.Id], response.Items.Select(i => i.NodeId));
        Assert.Equal(s.B.DeviceId, response.Items[0].Lease!.DeviceId);
        Assert.Equal(ErrorCodes.PendingUpload, response.Items[1].ErrorCode);
        Assert.Equal(ErrorCodes.InvalidRequest, response.Items[2].ErrorCode);
        Assert.Equal(ErrorCodes.NotFound, response.Items[3].ErrorCode);
        Assert.Equal(s.B.DeviceId, response.Items[4].Lease!.DeviceId);
    }

    [Fact]
    public async Task A_batch_is_bounded()
    {
        var s = await StartAsync();
        var tooMany = Enumerable.Range(0, DriveLimits.LeaseBatchMax + 1).Select(_ => NodeId.New()).ToList();
        var problem = await s.A.Client.ExpectAsync(HttpMethod.Post, Routes.MountLeasesBatch(s.Mount.Id), 400, ErrorCodes.LimitExceeded, new BatchLeaseRequest(tooMany));
        Assert.Equal(DriveLimits.LeaseBatchMax, problem.Limit);

        var atLimit = Enumerable.Range(0, DriveLimits.LeaseBatchMax).Select(_ => NodeId.New()).ToList();
        var response = await s.A.Client.PostAsync<BatchLeaseResponse>(Routes.MountLeasesBatch(s.Mount.Id), new BatchLeaseRequest(atLimit));
        Assert.Equal(DriveLimits.LeaseBatchMax, response.Items.Count);

        var empty = await s.A.Client.PostAsync<BatchLeaseResponse>(Routes.MountLeasesBatch(s.Mount.Id), new BatchLeaseRequest([]));
        Assert.Empty(empty.Items);
    }

    [Fact]
    public async Task A_batch_takes_leases_in_one_pass_and_revokes_each_old_holder()
    {
        var s = await StartAsync();
        var files = new List<NodeInfo>();
        for (var i = 0; i < 5; i++)
        {
            files.Add(await s.A.CreateFileAsync(s.Mount, s.Mount.RootNodeId, $"f{i}"));
            await s.A.LeaseAsync(files[i].Id);
        }

        var head = (await s.A.ChangesAsync(s.Mount.Id, 0)).HeadSeq;
        var response = await s.B.Client.PostAsync<BatchLeaseResponse>(
            Routes.MountLeasesBatch(s.Mount.Id), new BatchLeaseRequest(files.Select(f => f.Id).ToList()));

        Assert.All(response.Items, i => Assert.Equal(s.A.DeviceId, i.Lease!.PreviousHolder));
        var feed = await s.A.ChangesAsync(s.Mount.Id, head);
        Assert.Equal(5, feed.Changes.Count(c => c.Kind == ChangeKind.LeaseRevoked && c.TargetDeviceId == s.A.DeviceId));
    }

    [Fact]
    public async Task Two_devices_racing_for_a_free_file_leave_exactly_one_holder()
    {
        var s = await StartAsync();

        var results = await Task.WhenAll(
            Enumerable.Range(0, 6).Select(i => (i % 2 == 0 ? s.A : s.B).Client.SendAsync(HttpMethod.Put, Routes.NodeLease(s.File.Id))));

        Assert.All(results, r => Assert.Equal(HttpStatusCode.OK, r.StatusCode));
        var holders = factory.WithDb(db => db.Leases.Where(l => l.NodeId == s.File.Id.Value).Select(l => l.DeviceId).ToList());
        Assert.Single(holders);
    }
}
