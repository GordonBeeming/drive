using Drive.Api.Tests.Infrastructure;
using Drive.Contracts;
using Drive.Contracts.Errors;
using Drive.Contracts.Mounts;
using Drive.Contracts.Nodes;
using Drive.Contracts.Sync;

namespace Drive.Api.Tests;

/// <summary>
/// A file with no committed version has its content only on the device that made it. Whatever state that device's lease
/// is in, no other device is granted the lease, so none is handed an empty file where content is on its way.
/// </summary>
public sealed class VersionlessLeaseTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    private sealed record Setup(TestUser A, TestUser B, MountInfo Mount, NodeInfo File, byte[] Content);

    /// <summary>A owns the mount and has made a file it has not uploaded yet; B is a writer on the mount.</summary>
    private async Task<Setup> StartAsync()
    {
        var a = await TestUser.CreateAsync(factory);
        var b = await TestUser.CreateAsync(factory);
        var mount = await a.CreateMountAsync();
        await a.ShareAsync(mount, b, MountRole.Writer);
        var file = await a.CreateNodeAsync(mount, mount.RootNodeId, "new.txt");
        return new Setup(a, b, mount, file, TestUser.RandomBytes(3000));
    }

    private static async Task<UploadSessionId> DeclareAsync(TestUser who, NodeInfo file, byte[] content)
    {
        var id = UploadSessionId.New();
        var parts = TestUser.Split(content, 1024);
        await who.Client.PostAsync<DeclareIntentResponse>(
            Routes.NodeIntent(file.Id),
            new DeclareIntentRequest(id, 0, ContentHash.Compute(content), content.Length, parts.Select(p => p.Ref).ToList()));
        return id;
    }

    /// <summary>Every route that can hand B the lease refuses it as a pending upload, and none of them moves it.</summary>
    private static async Task AssertRefusedEverywhereAsync(Setup s)
    {
        var refused = await s.B.Client.ExpectAsync(HttpMethod.Put, Routes.NodeLease(s.File.Id), 409, ErrorCodes.PendingUpload);
        Assert.NotNull(refused.Detail);

        var batch = await s.B.Client.PostAsync<BatchLeaseResponse>(Routes.MountLeasesBatch(s.Mount.Id), new BatchLeaseRequest([s.File.Id]));
        Assert.Equal(ErrorCodes.PendingUpload, Assert.Single(batch.Items).ErrorCode);

        var content = TestUser.RandomBytes(500);
        var declare = await s.B.Client.PostAsync<BatchDeclareIntentsResponse>(
            Routes.MountIntentsBatch(s.Mount.Id),
            new BatchDeclareIntentsRequest(
            [
                new BatchIntentItem(
                    UploadSessionId.New(), s.File.Id, null, 0, ContentHash.Compute(content), content.Length,
                    TestUser.Split(content, 1024).Select(p => p.Ref).ToList()),
            ]));
        Assert.Equal(ErrorCodes.PendingUpload, Assert.Single(declare.Items).ErrorCode);
    }

    [Fact]
    public async Task After_the_makers_session_is_aborted_another_device_is_refused_and_the_maker_is_granted()
    {
        var s = await StartAsync();
        await s.A.LeaseAsync(s.File.Id);
        var session = await DeclareAsync(s.A, s.File, s.Content);

        // The file changed on A while it uploaded: the session goes, and A holds the lease again without an intent.
        await s.A.Client.NoContentAsync(HttpMethod.Delete, Routes.Upload(session));
        var lease = factory.WithDb(db => db.Leases.Single(l => l.NodeId == s.File.Id.Value));
        Assert.Equal(LeaseState.Held, lease.State);
        Assert.Equal(s.A.DeviceId.Value, lease.DeviceId);

        await AssertRefusedEverywhereAsync(s);
        Assert.Equal(s.A.DeviceId.Value, factory.WithDb(db => db.Leases.Single(l => l.NodeId == s.File.Id.Value).DeviceId));

        var again = await s.A.LeaseAsync(s.File.Id);
        Assert.Equal(s.A.DeviceId, again.DeviceId);
        Assert.Null(again.PreviousHolder);
        var upload = await s.A.UploadAsync(s.File, s.Content, lease: false);
        Assert.Equal(1, upload.Commit.Version.Number);

        // With a version there is content to give, and the lease passes as for any file.
        var taken = await s.B.LeaseAsync(s.File.Id);
        Assert.Equal(1, taken.Version?.Number);
        Assert.Equal(s.A.DeviceId, taken.PreviousHolder);
    }

    [Fact]
    public async Task After_the_makers_intent_expires_and_the_sweep_drops_its_lease_another_device_is_refused_and_the_maker_is_granted()
    {
        var s = await StartAsync();
        await s.A.LeaseAsync(s.File.Id);
        await DeclareAsync(s.A, s.File, s.Content);

        await factory.AdvanceAsync(TimeSpan.FromHours(DriveLimits.IntentExpiryHours) + TimeSpan.FromMinutes(1), s.A, s.B);
        await factory.SweepAsync();
        Assert.Equal(0, factory.WithDb(db => db.Leases.Count(l => l.NodeId == s.File.Id.Value)));

        await AssertRefusedEverywhereAsync(s);
        Assert.Equal(0, factory.WithDb(db => db.Leases.Count(l => l.NodeId == s.File.Id.Value)));

        var back = await s.A.LeaseAsync(s.File.Id);
        Assert.Equal(s.A.DeviceId, back.DeviceId);
        Assert.Null(back.Version);
        var upload = await s.A.UploadAsync(s.File, s.Content, lease: false);
        Assert.Equal(1, upload.Commit.Version.Number);
    }

    [Fact]
    public async Task An_owners_unlock_still_gives_nobody_else_an_empty_file_and_deleting_it_frees_the_name()
    {
        var s = await StartAsync();
        await s.A.LeaseAsync(s.File.Id);
        await DeclareAsync(s.A, s.File, s.Content);

        await s.A.Client.NoContentAsync(HttpMethod.Post, Routes.NodeUnlock(s.File.Id));
        await AssertRefusedEverywhereAsync(s);

        // The way out when the maker never comes back: any writer can delete the file it saw with no version.
        await s.B.Client.NoContentAsync(HttpMethod.Post, Routes.NodeDelete(s.File.Id), new DeleteNodeRequest(false, ExpectedVersion: 0));
        var again = await s.B.CreateNodeAsync(s.Mount, s.Mount.RootNodeId, "new.txt");
        var mine = await s.B.LeaseAsync(again.Id);
        Assert.Equal(s.B.DeviceId, mine.DeviceId);
    }

    [Fact]
    public async Task A_node_whose_maker_was_never_recorded_stays_with_the_device_that_holds_its_lease()
    {
        var s = await StartAsync();
        await s.A.LeaseAsync(s.File.Id);
        await factory.ExecuteAsync($"UPDATE Nodes SET CreatedByDeviceId = NULL WHERE Id = '{s.File.Id.Value}'");

        await AssertRefusedEverywhereAsync(s);
        Assert.Equal(s.A.DeviceId, (await s.A.LeaseAsync(s.File.Id)).DeviceId);
    }

    [Fact]
    public async Task A_lease_another_device_was_given_before_makers_were_recorded_is_not_granted_again_and_the_maker_takes_it()
    {
        // The file was upgraded with its maker recorded, but under the old rules another device had been given its lease.
        var s = await StartAsync();
        await s.A.LeaseAsync(s.File.Id);
        await factory.ExecuteAsync($"UPDATE Leases SET DeviceId = '{s.B.DeviceId.Value}' WHERE NodeId = '{s.File.Id.Value}'");
        Assert.Equal(s.A.DeviceId.Value, factory.WithDb(db => db.Nodes.Single(n => n.Id == s.File.Id.Value).CreatedByDeviceId));

        await AssertRefusedEverywhereAsync(s);
        var content = TestUser.RandomBytes(500);
        await s.B.Client.ExpectAsync(
            HttpMethod.Post, Routes.NodeIntent(s.File.Id), 409, ErrorCodes.PendingUpload,
            new DeclareIntentRequest(UploadSessionId.New(), 0, ContentHash.Compute(content), content.Length, TestUser.Split(content, 1024).Select(p => p.Ref).ToList()));
        Assert.Equal(s.B.DeviceId.Value, factory.WithDb(db => db.Leases.Single(l => l.NodeId == s.File.Id.Value).DeviceId));

        // The maker takes it back and uploads; B is told it lost the lease, and its renewal is refused from then on.
        var taken = await s.A.LeaseAsync(s.File.Id);
        Assert.Equal(s.A.DeviceId, taken.DeviceId);
        Assert.Equal(s.B.DeviceId, taken.PreviousHolder);
        var renewal = await s.B.Client.PostAsync<RenewLeaseItem>(Routes.NodeLeaseRenew(s.File.Id), new RenewLeaseRequest(taken.Generation - 1));
        Assert.Equal(ErrorCodes.LeaseTaken, renewal.ErrorCode);
        Assert.Equal(1, (await s.A.UploadAsync(s.File, s.Content, lease: false)).Commit.Version.Number);
    }

    [Fact]
    public async Task A_maker_never_recorded_whose_lease_has_gone_takes_the_file_back_by_declaring_its_upload()
    {
        // Made by an API revision that does not record makers, after the backfill ran; the maker's upload then stalled
        // and the sweep removed its lease.
        var s = await StartAsync();
        await s.A.LeaseAsync(s.File.Id);
        await DeclareAsync(s.A, s.File, s.Content);
        await factory.ExecuteAsync($"UPDATE Nodes SET CreatedByDeviceId = NULL WHERE Id = '{s.File.Id.Value}'");
        await factory.AdvanceAsync(TimeSpan.FromHours(DriveLimits.IntentExpiryHours) + TimeSpan.FromMinutes(1), s.A, s.B);
        await factory.SweepAsync();
        Assert.Equal(0, factory.WithDb(db => db.Leases.Count(l => l.NodeId == s.File.Id.Value)));

        // Asking to read is refused to anyone: there is nothing to read yet.
        await s.B.Client.ExpectAsync(HttpMethod.Put, Routes.NodeLease(s.File.Id), 409, ErrorCodes.PendingUpload);
        await s.A.Client.ExpectAsync(HttpMethod.Put, Routes.NodeLease(s.File.Id), 409, ErrorCodes.PendingUpload);

        // The maker's retry declares its upload, which brings the content: it is granted and recorded as the maker.
        var parts = TestUser.Split(s.Content, 1024);
        var retry = await s.A.Client.PostAsync<BatchDeclareIntentsResponse>(
            Routes.MountIntentsBatch(s.Mount.Id),
            new BatchDeclareIntentsRequest(
            [
                new BatchIntentItem(
                    UploadSessionId.New(), s.File.Id, null, 0, ContentHash.Compute(s.Content), s.Content.Length, parts.Select(p => p.Ref).ToList()),
            ]));
        var granted = Assert.Single(retry.Items);
        Assert.Null(granted.ErrorCode);
        Assert.Equal(s.A.DeviceId, granted.Lease?.DeviceId);
        Assert.Equal(s.A.DeviceId.Value, factory.WithDb(db => db.Nodes.Single(n => n.Id == s.File.Id.Value).CreatedByDeviceId));

        // From then on the file is the maker's like any other made since makers were recorded.
        await AssertRefusedEverywhereAsync(s);
    }
}
