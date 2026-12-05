using System.Diagnostics;
using System.Net;
using Drive.Api.Tests.Infrastructure;
using Drive.Contracts;
using Drive.Contracts.Errors;
using Drive.Contracts.Mounts;
using Drive.Contracts.Nodes;
using Drive.Contracts.Sync;

namespace Drive.Api.Tests;

public sealed class ChangeFeedTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    private async Task<(TestUser User, MountInfo Mount)> StartAsync()
    {
        var user = await TestUser.CreateAsync(factory);
        return (user, await user.CreateMountAsync());
    }

    [Fact]
    public async Task Changes_arrive_in_order_carrying_what_a_client_needs_to_apply_them()
    {
        var (user, mount) = await StartAsync();
        var folder = await user.CreateNodeAsync(mount, mount.RootNodeId, "dir", NodeKind.Folder);
        var file = await user.CreateNodeAsync(mount, folder.Id, "f.txt");
        var upload = await user.UploadAsync(file, TestUser.RandomBytes(2000));
        await user.Client.SendAsync<NodeInfo>(HttpMethod.Patch, Routes.Node(file.Id), new UpdateNodeRequest("g.txt", null));
        await user.Client.DeleteNodeAsync(folder.Id);

        var page = await user.ChangesAsync(mount.Id, 0);

        Assert.Equal([1L, 2, 3, 4, 5], page.Changes.Select(c => c.Seq));
        Assert.Equal(
            [ChangeKind.NodeCreated, ChangeKind.NodeCreated, ChangeKind.VersionCommitted, ChangeKind.NodeUpdated, ChangeKind.NodeDeleted],
            page.Changes.Select(c => c.Kind));
        Assert.All(page.Changes, c => Assert.Equal(user.DeviceId, c.OriginDeviceId));

        Assert.Equal((folder.Id, mount.RootNodeId, "dir", NodeKind.Folder), (page.Changes[0].NodeId!.Value, page.Changes[0].ParentId!.Value, page.Changes[0].Name!, page.Changes[0].NodeKind!.Value));
        Assert.Equal(upload.Commit.Version, page.Changes[2].Version);
        Assert.Equal(("g.txt", folder.Id), (page.Changes[3].Name, page.Changes[3].ParentId!.Value));
        Assert.Equal(5, page.NextSeq);
        Assert.Equal(5, page.HeadSeq);
        Assert.False(page.HasMore);
        Assert.Equal(5, (await user.Client.GetAsync<MountInfo>(Routes.Mount(mount.Id))).HeadSeq);
    }

    [Fact]
    public async Task A_page_is_bounded_and_says_when_there_is_more()
    {
        var (user, mount) = await StartAsync();
        for (var i = 0; i < 5; i++)
        {
            await user.CreateNodeAsync(mount, mount.RootNodeId, $"n{i}");
        }

        var first = await user.ChangesAsync(mount.Id, 0, 2);
        Assert.Equal([1L, 2], first.Changes.Select(c => c.Seq));
        Assert.True(first.HasMore);
        Assert.Equal(2, first.NextSeq);

        var last = await user.ChangesAsync(mount.Id, 4, 2);
        Assert.Equal([5L], last.Changes.Select(c => c.Seq));
        Assert.False(last.HasMore);

        var problem = await user.Client.ExpectAsync(HttpMethod.Get, Routes.MountChanges(mount.Id, 0, 501), 400, ErrorCodes.LimitExceeded);
        Assert.Equal(DriveLimits.PageSize, problem.Limit);
        await user.Client.ExpectAsync(HttpMethod.Get, Routes.MountChanges(mount.Id, -1), 400, ErrorCodes.InvalidRequest);
        await user.Client.ExpectAsync(HttpMethod.Get, Routes.MountChanges(mount.Id, 0, 0), 400, ErrorCodes.InvalidRequest);
    }

    [Fact]
    public async Task Sequence_numbers_have_no_gaps_or_repeats_under_parallel_writers()
    {
        var (owner, mount) = await StartAsync();
        var writers = new List<TestUser> { owner };
        for (var i = 0; i < 3; i++)
        {
            var other = await TestUser.CreateAsync(factory);
            await owner.ShareAsync(mount, other, MountRole.Writer);
            writers.Add(other);
        }

        // Many writers, some of them failing halfway (a name conflict raised after the lock is held),
        // all on one mount at once. Every attempt either commits its change with the next number or
        // leaves no trace.
        const int PerWriter = 15;
        var results = await Task.WhenAll(writers.SelectMany((writer, w) => Enumerable.Range(0, PerWriter).Select(async i =>
        {
            var name = i % 5 == 0 ? "shared-name" : $"w{w}-n{i}";
            using var response = await writer.Client.SendAsync(
                HttpMethod.Post,
                Routes.MountNodes(mount.Id),
                new CreateNodeRequest(NodeId.New(), mount.RootNodeId, name, NodeKind.File));
            return response.StatusCode;
        })));

        var summary = string.Join(", ", results.GroupBy(r => r).Select(g => $"{g.Key}={g.Count()}"));
        Assert.True(results.All(r => r is HttpStatusCode.Created or HttpStatusCode.Conflict), summary);

        // 4 writers x 3 attempts at one name: one wins, the other 11 are refused. Sharing made 3 changes of its own.
        const int Shares = 3;
        var created = results.Count(r => r == HttpStatusCode.Created);
        Assert.Equal(writers.Count * PerWriter - (writers.Count * 3 - 1), created);
        Assert.Equal(writers.Count * 3 - 1, results.Count(r => r == HttpStatusCode.Conflict));
        var total = Shares + created;

        var all = new List<Change>();
        long since = 0;
        while (true)
        {
            var page = await owner.ChangesAsync(mount.Id, since, 50);
            all.AddRange(page.Changes);
            since = page.NextSeq;
            if (!page.HasMore)
            {
                break;
            }
        }

        Assert.Equal(total, all.Count);
        Assert.Equal(Enumerable.Range(1, total).Select(i => (long)i), all.Select(c => c.Seq));
        Assert.Equal(total, (await owner.Client.GetAsync<MountInfo>(Routes.Mount(mount.Id))).HeadSeq);
        Assert.Equal(total, factory.WithDb(db => db.Changes.Count(c => c.MountId == mount.Id.Value)));
    }

    [Fact]
    public async Task Each_mounts_sequence_is_its_own()
    {
        var (user, first) = await StartAsync();
        var second = await user.CreateMountAsync();
        await user.CreateNodeAsync(first, first.RootNodeId, "a");
        await user.CreateNodeAsync(first, first.RootNodeId, "b");
        await user.CreateNodeAsync(second, second.RootNodeId, "a");

        Assert.Equal(2, (await user.ChangesAsync(first.Id, 0)).HeadSeq);
        Assert.Equal([1L], (await user.ChangesAsync(second.Id, 0)).Changes.Select(c => c.Seq));
    }

    [Fact]
    public async Task A_held_request_wakes_when_a_change_lands()
    {
        var (user, mount) = await StartAsync();
        var head = (await user.Client.GetAsync<MountInfo>(Routes.Mount(mount.Id))).HeadSeq;

        var watch = Stopwatch.StartNew();
        var waiting = user.ChangesAsync(mount.Id, head);
        await Task.Delay(500);
        Assert.False(waiting.IsCompleted);
        await user.CreateNodeAsync(mount, mount.RootNodeId, "arrives");

        var page = await waiting;
        Assert.Single(page.Changes);
        Assert.Equal(head + 1, page.Changes[0].Seq);
        // The test host holds a request for 3 s; waking early proves the signal, not the timeout.
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2.5), $"woke after {watch.Elapsed}");
    }

    [Fact]
    public async Task A_held_request_notices_a_change_made_by_another_replica_by_polling()
    {
        var (user, mount) = await StartAsync();
        var head = (await user.Client.GetAsync<MountInfo>(Routes.Mount(mount.Id))).HeadSeq;

        var waiting = user.ChangesAsync(mount.Id, head);
        await Task.Delay(400);

        // A write that bypasses this process's signal, as a second replica's would.
        var node = Guid.NewGuid();
        await factory.ExecuteAsync($"""
            INSERT INTO Nodes (Id, MountId, ParentId, Name, Kind, CurrentVersionNumber, CreatedAt, UpdatedAt)
            VALUES ('{node}', '{mount.Id}', '{mount.RootNodeId}', 'other-replica', 0, 0, SYSDATETIMEOFFSET(), SYSDATETIMEOFFSET());
            INSERT INTO Changes (MountId, Seq, Kind, NodeId, ParentId, Name, NodeKind, OriginDeviceId, At)
            VALUES ('{mount.Id}', {head + 1}, 0, '{node}', '{mount.RootNodeId}', 'other-replica', 0, '{user.DeviceId}', SYSDATETIMEOFFSET());
            UPDATE Mounts SET HeadSeq = {head + 1} WHERE Id = '{mount.Id}';
            """);

        var page = await waiting;
        Assert.Equal("other-replica", Assert.Single(page.Changes).Name);
    }

    [Fact]
    public async Task With_nothing_new_a_request_is_held_then_answered_empty()
    {
        var (user, mount) = await StartAsync();
        await user.CreateNodeAsync(mount, mount.RootNodeId, "a");

        var watch = Stopwatch.StartNew();
        var page = await user.ChangesAsync(mount.Id, 1);

        Assert.True(watch.Elapsed >= TimeSpan.FromSeconds(2.5), $"answered after {watch.Elapsed}");
        Assert.Empty(page.Changes);
        Assert.Equal(1, page.NextSeq);
        Assert.False(page.HasMore);
    }

    [Fact]
    public async Task A_waiting_request_does_not_hold_a_database_connection()
    {
        // The hold caps are lifted for this test, which is about connections, not about how many requests one device may park.
        await using var wide = new ApiFactory(new Dictionary<string, string?>
        {
            ["Drive:RateLimit:LongPollsPerDeviceAndMount"] = "1000",
            ["Drive:RateLimit:LongPollsInFlight"] = "1000",
        });
        await ((IAsyncLifetime)wide).InitializeAsync();
        var user = await TestUser.CreateAsync(wide);
        var mount = await user.CreateMountAsync();
        var head = (await user.Client.GetAsync<MountInfo>(Routes.Mount(mount.Id))).HeadSeq;

        // More waiting requests than the pool has connections (100 by default): if each held one while
        // waiting, ordinary calls made meanwhile would block until the pool timeout.
        var waiters = Enumerable.Range(0, 120).Select(_ => user.ChangesAsync(mount.Id, head)).ToList();
        await Task.Delay(500);

        var watch = Stopwatch.StartNew();
        _ = await user.Client.GetAsync<MountList>(Routes.Mounts);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2), $"a normal call took {watch.Elapsed}");

        await user.CreateNodeAsync(mount, mount.RootNodeId, "wake");
        var pages = await Task.WhenAll(waiters);
        Assert.All(pages, p => Assert.Single(p.Changes));
    }

    [Fact]
    public async Task A_cursor_beyond_the_head_or_before_the_pruned_range_is_too_old()
    {
        var (user, mount) = await StartAsync();
        for (var i = 0; i < 4; i++)
        {
            await user.CreateNodeAsync(mount, mount.RootNodeId, $"n{i}");
        }

        await user.Client.ExpectAsync(HttpMethod.Get, Routes.MountChanges(mount.Id, 99), 410, ErrorCodes.CursorTooOld);

        await factory.AdvanceAsync(TimeSpan.FromDays(31), user);
        var report = await factory.SweepAsync();
        Assert.True(report.ChangesPruned >= 4);

        await user.Client.ExpectAsync(HttpMethod.Get, Routes.MountChanges(mount.Id, 0), 410, ErrorCodes.CursorTooOld);
        await user.Client.ExpectAsync(HttpMethod.Get, Routes.MountChanges(mount.Id, 3), 410, ErrorCodes.CursorTooOld);

        // At the head is fine, and new changes keep their numbers.
        var head = (await user.Client.GetAsync<MountInfo>(Routes.Mount(mount.Id))).HeadSeq;
        Assert.Equal(4, head);
        await user.CreateNodeAsync(mount, mount.RootNodeId, "after");
        Assert.Equal([5L], (await user.ChangesAsync(mount.Id, 4)).Changes.Select(c => c.Seq));
    }

    [Fact]
    public async Task The_sweep_keeps_the_changes_an_active_device_has_not_read()
    {
        var (user, mount) = await StartAsync();
        for (var i = 0; i < 6; i++)
        {
            await user.CreateNodeAsync(mount, mount.RootNodeId, $"n{i}");
        }

        // The device has read through 2 and was last heard from 20 days from now.
        await factory.AdvanceAsync(TimeSpan.FromDays(20), user);
        await user.ChangesAsync(mount.Id, 2, 1);
        var recorded = factory.WithDb(db => db.DeviceCursors.Single(c => c.DeviceId == user.DeviceId.Value && c.MountId == mount.Id.Value).Since);
        Assert.Equal(2, recorded);

        await factory.AdvanceAsync(TimeSpan.FromDays(11), user);
        await factory.SweepAsync();

        var pruned = factory.WithDb(db => db.Mounts.Single(m => m.Id == mount.Id.Value).PrunedThroughSeq);
        Assert.Equal(2, pruned);
        Assert.Equal(4, (await user.ChangesAsync(mount.Id, 2)).Changes.Count);
    }

    [Fact]
    public async Task The_device_cursor_is_recorded_when_it_moves_and_not_rewritten_when_it_does_not()
    {
        var (user, mount) = await StartAsync();
        await user.CreateNodeAsync(mount, mount.RootNodeId, "a");
        await user.CreateNodeAsync(mount, mount.RootNodeId, "b");

        await user.ChangesAsync(mount.Id, 0, 1);
        await user.ChangesAsync(mount.Id, 1, 1);
        Assert.Equal(1, factory.WithDb(db => db.DeviceCursors.Single(c => c.DeviceId == user.DeviceId.Value).Since));
        await user.ChangesAsync(mount.Id, 2);
        Assert.Equal(2, factory.WithDb(db => db.DeviceCursors.Single(c => c.DeviceId == user.DeviceId.Value).Since));
    }
}
