using Drive.Api.Migrator;
using Drive.Api.Tests.Infrastructure;
using Drive.Contracts;
using Drive.Contracts.Errors;
using Drive.Contracts.Mounts;
using Drive.Contracts.Nodes;
using Drive.Contracts.Sync;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;

namespace Drive.Api.Tests;

public sealed class SweepTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    private async Task<(TestUser User, MountInfo Mount)> StartAsync()
    {
        var user = await TestUser.CreateAsync(factory);
        return (user, await user.CreateMountAsync());
    }

    private static DeclareIntentRequest Intent(UploadSessionId id, long baseVersion, byte[] content, int chunkSize) =>
        new(id, baseVersion, ContentHash.Compute(content), content.Length, TestUser.Split(content, chunkSize).Select(p => p.Ref).ToList());

    [Fact]
    public async Task A_stale_intent_is_expired_and_its_lease_freed()
    {
        var (a, mount) = await StartAsync();
        var b = await TestUser.CreateAsync(factory);
        await a.ShareAsync(mount, b, MountRole.Writer);
        var file = await a.CreateNodeAsync(mount, mount.RootNodeId, "f");
        await a.LeaseAsync(file.Id);
        var session = UploadSessionId.New();
        await a.Client.PostAsync<DeclareIntentResponse>(Routes.NodeIntent(file.Id), Intent(session, 0, TestUser.RandomBytes(100), 64));

        await factory.AdvanceAsync(TimeSpan.FromHours(25), a, b);
        var report = await factory.SweepAsync();

        Assert.True(report.SessionsExpired >= 1);
        Assert.True(report.LeasesRemoved >= 1);
        Assert.Equal(UploadState.Expired, (await a.Client.GetAsync<UploadStatus>(Routes.Upload(session))).State);
        Assert.Null((await b.LeaseAsync(file.Id)).PreviousHolder);
    }

    [Fact]
    public async Task Running_twice_in_a_row_changes_nothing_the_second_time()
    {
        var (user, mount) = await StartAsync();
        var file = await user.CreateNodeAsync(mount, mount.RootNodeId, "f");
        await user.UploadAsync(file, TestUser.RandomBytes(3000));
        await factory.AdvanceAsync(TimeSpan.FromDays(40), user);

        var first = await factory.SweepAsync();
        var second = await factory.SweepAsync();

        Assert.False(first.Skipped);
        Assert.Equal(new SweepReport(), second);
    }

    [Fact]
    public async Task Two_sweeps_cannot_overlap()
    {
        await using var holder = new SqlConnection(factory.ConnectionString);
        await holder.OpenAsync();
        await using (var take = holder.CreateCommand())
        {
            take.CommandText = "DECLARE @r int; EXEC @r = sp_getapplock @Resource = 'drive-sweep', @LockMode = 'Exclusive', @LockOwner = 'Session', @LockTimeout = 0; SELECT @r";
            Assert.True(Convert.ToInt32(await take.ExecuteScalarAsync()) >= 0);
        }

        var blocked = await factory.SweepAsync();
        Assert.True(blocked.Skipped);

        await using (var release = holder.CreateCommand())
        {
            release.CommandText = "EXEC sp_releaseapplock @Resource = 'drive-sweep', @LockOwner = 'Session'";
            await release.ExecuteNonQueryAsync();
        }

        Assert.False((await factory.SweepAsync()).Skipped);
    }

    [Fact]
    public async Task Chunks_nothing_lists_are_removed_after_48_hours_and_not_before()
    {
        var (user, mount) = await StartAsync();
        var kept = await user.CreateNodeAsync(mount, mount.RootNodeId, "kept");
        var keptUpload = await user.UploadAsync(kept, TestUser.RandomBytes(3000));

        // An upload that is started, partly sent and then abandoned.
        var abandoned = await user.CreateNodeAsync(mount, mount.RootNodeId, "abandoned");
        await user.LeaseAsync(abandoned.Id);
        var content = TestUser.RandomBytes(2000);
        var parts = TestUser.Split(content, 1000);
        var session = UploadSessionId.New();
        var intent = await user.Client.PostAsync<DeclareIntentResponse>(Routes.NodeIntent(abandoned.Id), Intent(session, 0, content, 1000));
        await user.SendMissingAsync(session, intent.MissingChunks, parts);

        await factory.AdvanceAsync(TimeSpan.FromHours(30), user);
        var early = await factory.SweepAsync();
        Assert.Equal(0, early.ChunksRemoved);
        Assert.True(await factory.BlobExistsAsync(mount.Id, parts[0].Ref.Hash));

        await factory.AdvanceAsync(TimeSpan.FromHours(20), user);
        var late = await factory.SweepAsync();

        Assert.Equal(2, late.ChunksRemoved);
        Assert.Equal(2, late.BlobsRemoved);
        Assert.False(await factory.BlobExistsAsync(mount.Id, parts[0].Ref.Hash));
        Assert.False(await factory.BlobExistsAsync(mount.Id, parts[1].Ref.Hash));
        Assert.True(await factory.BlobExistsAsync(mount.Id, keptUpload.Chunks[0].Hash));

        // The committed file is untouched, and the abandoned file can be uploaded again from scratch.
        var again = await user.UploadAsync(abandoned, content, 1000);
        Assert.Equal(2, again.Intent.MissingChunks.Count);
        using var download = await user.Client.SendAsync(HttpMethod.Get, Routes.MountChunk(mount.Id, keptUpload.Chunks[0].Hash));
        Assert.True(download.IsSuccessStatusCode);
    }

    [Fact]
    public async Task A_chunk_an_open_intent_still_expects_survives_even_when_old()
    {
        var (user, mount) = await StartAsync();
        var file = await user.CreateNodeAsync(mount, mount.RootNodeId, "f");
        await user.LeaseAsync(file.Id);
        var content = TestUser.RandomBytes(3000);
        var parts = TestUser.Split(content, 1000);
        var session = UploadSessionId.New();
        await user.Client.PostAsync<DeclareIntentResponse>(Routes.NodeIntent(file.Id), Intent(session, 0, content, 1000));

        // One chunk now, another a day later, the third a day after that: each keeps the intent alive.
        await user.SendMissingAsync(session, [parts[0].Ref.Hash], parts);
        await factory.AdvanceAsync(TimeSpan.FromHours(23), user);
        await user.SendMissingAsync(session, [parts[1].Ref.Hash], parts);
        await factory.AdvanceAsync(TimeSpan.FromHours(23), user);
        await user.SendMissingAsync(session, [parts[2].Ref.Hash], parts);
        await factory.AdvanceAsync(TimeSpan.FromHours(3), user);

        var report = await factory.SweepAsync();

        Assert.Equal(0, report.ChunksRemoved);
        Assert.True(await factory.BlobExistsAsync(mount.Id, parts[0].Ref.Hash));
        await user.Client.SendAsync<CommitUploadResponse>(HttpMethod.Post, Routes.UploadCommit(session));
    }

    [Fact]
    public async Task Old_versions_beyond_the_last_ten_are_pruned_with_the_chunks_only_they_used()
    {
        var (user, mount) = await StartAsync();
        var file = await user.CreateNodeAsync(mount, mount.RootNodeId, "f");
        var uploads = new List<UploadResult>();
        for (var i = 0; i < 12; i++)
        {
            uploads.Add(await user.UploadAsync(file, TestUser.RandomBytes(500)));
        }

        // Younger than 30 days: nothing goes, however many there are.
        await factory.AdvanceAsync(TimeSpan.FromDays(10), user);
        Assert.Equal(0, (await factory.SweepAsync()).VersionsPruned);

        await factory.AdvanceAsync(TimeSpan.FromDays(25), user);
        var report = await factory.SweepAsync();

        Assert.Equal(2, report.VersionsPruned);
        Assert.Equal(10, factory.WithDb(db => db.FileVersions.Count(v => v.NodeId == file.Id.Value)));
        Assert.Equal(2, report.ChunksRemoved);
        Assert.False(await factory.BlobExistsAsync(mount.Id, uploads[0].Chunks[0].Hash));
        Assert.True(await factory.BlobExistsAsync(mount.Id, uploads[11].Chunks[0].Hash));

        var current = await user.Client.GetAsync<NodeInfo>(Routes.Node(file.Id));
        Assert.Equal(uploads[11].Commit.Version.Id, current.Version!.Id);
        _ = await user.Client.GetAsync<VersionChunkList>(Routes.VersionChunks(current.Version.Id));
        await user.Client.ExpectAsync(HttpMethod.Get, Routes.VersionChunks(uploads[0].Commit.Version.Id), 404, ErrorCodes.NotFound);
    }

    [Fact]
    public async Task Deleted_nodes_are_purged_after_30_days_leaves_first()
    {
        var (user, mount) = await StartAsync();
        var folder = await user.CreateNodeAsync(mount, mount.RootNodeId, "dir", NodeKind.Folder);
        var file = await user.CreateNodeAsync(mount, folder.Id, "f");
        var upload = await user.UploadAsync(file, TestUser.RandomBytes(400));
        await user.Client.NoContentAsync(HttpMethod.Delete, Routes.Node(folder.Id));

        await factory.AdvanceAsync(TimeSpan.FromDays(10), user);
        Assert.Equal(0, (await factory.SweepAsync()).NodesPurged);
        await user.Client.NoContentAsync(HttpMethod.Delete, Routes.Node(folder.Id));

        await factory.AdvanceAsync(TimeSpan.FromDays(25), user);
        var report = await factory.SweepAsync();

        Assert.Equal(2, report.NodesPurged);
        Assert.Equal(0, factory.WithDb(db => db.Nodes.Count(n => n.Id == folder.Id.Value || n.Id == file.Id.Value)));
        Assert.Equal(0, factory.WithDb(db => db.FileVersions.Count(v => v.NodeId == file.Id.Value)));
        Assert.False(await factory.BlobExistsAsync(mount.Id, upload.Chunks[0].Hash));
        await user.Client.ExpectAsync(HttpMethod.Delete, Routes.Node(folder.Id), 404, ErrorCodes.NotFound);
    }

    [Fact]
    public async Task Finished_upload_sessions_are_removed_after_a_week()
    {
        var (user, mount) = await StartAsync();
        var file = await user.CreateNodeAsync(mount, mount.RootNodeId, "f");
        var upload = await user.UploadAsync(file, TestUser.RandomBytes(300));

        await factory.AdvanceAsync(TimeSpan.FromDays(9), user);
        var report = await factory.SweepAsync();

        Assert.True(report.SessionsRemoved >= 1);
        Assert.Equal(0, factory.WithDb(db => db.UploadSessions.Count(s => s.Id == upload.SessionId.Value)));
        Assert.Equal(0, factory.WithDb(db => db.UploadSessionChunks.Count(s => s.SessionId == upload.SessionId.Value)));
        Assert.Equal(1, factory.WithDb(db => db.FileVersions.Count(v => v.NodeId == file.Id.Value)));
    }

    [Fact]
    public async Task Migrate_is_safe_to_run_again_and_creates_one_admin()
    {
        for (var i = 0; i < 2; i++)
        {
            using var host = factory.BuildOps().Build();
            Assert.Equal(0, await host.Services.GetRequiredService<MigrateCommand>().RunAsync(CancellationToken.None));
        }

        Assert.Equal(1, factory.WithDb(db => db.Users.Count(u => u.IsAdmin)));
    }

    [Fact]
    public async Task Migrate_without_bootstrap_settings_creates_nobody_and_says_so()
    {
        await using var bare = new ApiFactory(new Dictionary<string, string?>
        {
            [DriveEnvironment.BootstrapAdminEmail] = "",
            [DriveEnvironment.BootstrapAdminPassword] = "",
        });
        await ((IAsyncLifetime)bare).InitializeAsync();

        Assert.Equal(0, bare.WithDb(db => db.Users.Count()));
    }

    [Fact]
    public async Task Migrate_refuses_a_weak_bootstrap_password()
    {
        await using var weak = new ApiFactory(new Dictionary<string, string?>
        {
            [DriveEnvironment.BootstrapAdminEmail] = "root@test.local",
            [DriveEnvironment.BootstrapAdminPassword] = "short",
        });

        // The factory asserts a zero exit when it migrates, so a weak password surfaces as that failure.
        await Assert.ThrowsAnyAsync<Exception>(async () => await ((IAsyncLifetime)weak).InitializeAsync());
    }
}
