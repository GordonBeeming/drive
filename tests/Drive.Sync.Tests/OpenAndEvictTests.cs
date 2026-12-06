using Drive.Contracts;
using Drive.Contracts.Mounts;
using Drive.Contracts.Nodes;
using Drive.Contracts.Sync;
using Drive.Sync.Chunking;
using Drive.Sync.Tests.Fakes;

namespace Drive.Sync.Tests;

/// <summary>What an open waits for, and what leaving a file cold may and may not take with it.</summary>
public sealed class OpenAndEvictTests
{
    private static ChunkRef[] ToRefs(FileChunks chunks) =>
        chunks.Chunks.Select(c => new ChunkRef(c.Hash, c.Length)).ToArray();

    /// <summary>
    /// Setting a file's access time by hand moves its change time, which a real read does not: the copy is recorded clean
    /// again, as the engine would after hashing it, so the test sees only what a read changes.
    /// </summary>
    /// <summary>
    /// Access times are taken as usable, and the adapter neither watches nor scans: setting a time by hand would otherwise
    /// be reported as a change and looked at while the test is still putting the files in place.
    /// </summary>
    private static void NoLooksOfItsOwn(Drive.Sync.Folder.FolderAdapterOptions options)
    {
        options.AccessTimes = true;
        options.UseWatcher = false;
        options.ScanInterval = TimeSpan.FromHours(1);
    }

    private static async Task StillCleanAsync(TestDevice device, string rel, byte[] content)
    {
        var adapter = device.Adapters?.Latest ?? throw new InvalidOperationException("No adapter.");
        var state = await adapter.GetStateAsync(rel, CancellationToken.None);
        Assert.True(await adapter.MarkCleanAsync(rel, ContentHash.Compute(content), state.Generation, CancellationToken.None));
    }

    [Fact]
    public async Task Opening_a_hot_file_with_a_good_lease_asks_the_server_nothing()
    {
        var server = new FakeDriveServer { LeaseLength = TimeSpan.FromDays(1) };
        var mount = server.CreateMount("open");
        await using var device = await TestDevice.StartAsync(server, "a");
        await device.AttachAsync(mount);
        var content = TestDevice.Random(3000, seed: 1);
        device.Write("hot.txt", content);
        await TestDevice.EventuallyAsync(() => server.Find(mount.Id, "hot.txt")?.Version?.Number == 1 && device.StateOf("hot.txt") == "hot", "the upload");
        var before = server.CallCount("RequestLeaseAsync") + server.CallCount("RequestLeasesAsync") + server.CallCount("GetNodeAsync");

        var result = await device.Daemon.PullAsync(null, device.PathOf("hot.txt"), true, CancellationToken.None);

        Assert.True(result.Hydrated);
        Assert.True(
            before == server.CallCount("RequestLeaseAsync") + server.CallCount("RequestLeasesAsync") + server.CallCount("GetNodeAsync"),
            string.Join(", ", server.Calls.Where(c => c.Key.Contains("Lease", StringComparison.Ordinal) || c.Key == "GetNodeAsync").Select(c => $"{c.Key}={c.Value}")));
        Assert.Equal(content, device.Read("hot.txt"));
    }

    [Fact]
    public async Task Opening_a_hot_file_while_another_device_has_declared_an_upload_uses_the_local_copy()
    {
        var server = new FakeDriveServer();
        var mount = server.CreateMount("open");

        // The lease is always treated as due, so every open asks, which is the case where an answer can be a refusal.
        await using var device = await TestDevice.StartAsync(server, "a", tweak: o => o.LeaseRenewBefore = TimeSpan.FromDays(3650));
        await device.AttachAsync(mount);
        var content = TestDevice.Random(3000, seed: 1);
        device.Write("hot.txt", content);
        await TestDevice.EventuallyAsync(() => server.Find(mount.Id, "hot.txt")?.Version?.Number == 1 && device.StateOf("hot.txt") == "hot", "the upload");
        var node = server.Find(mount.Id, "hot.txt") ?? throw new InvalidOperationException();
        var other = server.CreateClient(DeviceId.New());

        // This device's feed is held, so it has not heard of what follows. The first poke wakes the poll in flight; the
        // next one is the call that is held.
        var feedGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var feedHeld = 0;
        server.Hook = async (who, call, ct) =>
        {
            if (who == device.Id && call == "GetChangesAsync")
            {
                Interlocked.Increment(ref feedHeld);
                await feedGate.Task.WaitAsync(ct);
            }
        };
        await other.CreateNodeAsync(mount.Id, new CreateNodeRequest(NodeId.New(), mount.RootNodeId, "poke.txt", NodeKind.File), CancellationToken.None);
        await TestDevice.EventuallyAsync(() => Volatile.Read(ref feedHeld) > 0, "the device's feed to be held");
        var theirs = await new FastCdcChunker().ChunkAsync(new MemoryStream(TestDevice.Random(4000, seed: 9)), CancellationToken.None);
        await other.RequestLeaseAsync(node.Id, CancellationToken.None);
        await other.DeclareIntentAsync(
            node.Id, new DeclareIntentRequest(UploadSessionId.New(), 1, theirs.Hash, theirs.Size, ToRefs(theirs)), CancellationToken.None);

        // This device has not heard of any of it yet (the feed is behind): the open must not fail.
        var result = await device.Daemon.PullAsync(null, device.PathOf("hot.txt"), true, CancellationToken.None);

        Assert.True(result.Hydrated);
        Assert.Equal(content, device.Read("hot.txt"));
        feedGate.SetResult();
    }

    [Fact]
    public async Task An_open_during_a_bulk_download_does_not_wait_for_any_of_it()
    {
        var server = new FakeDriveServer();
        var mount = server.CreateMount("open");
        foreach (var d in new[] { "d1", "d2", "d3" })
        {
            await server.SeedFileAsync(mount.Id, $"{d}/f.bin", TestDevice.Random(2000, seed: d[1]));
        }

        await using var device = await TestDevice.StartAsync(server, "b", tweak: o => o.TransferConcurrency = 2);
        await device.AttachAsync(mount);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var held = 0;
        server.Hook = async (_, call, ct) =>
        {
            // The first two downloads reach the server and stay there: both transfer slots are taken.
            if (call == "GetVersionChunksAsync" && Interlocked.Increment(ref held) <= 2)
            {
                await release.Task.WaitAsync(ct);
            }
        };
        await device.Daemon.PullAsync(null, device.PathOf("d1/f.bin"), false, CancellationToken.None);
        await device.Daemon.PullAsync(null, device.PathOf("d2/f.bin"), false, CancellationToken.None);
        await TestDevice.EventuallyAsync(() => Volatile.Read(ref held) >= 2, "both slots to be taken by held downloads");

        var open = device.Daemon.PullAsync(null, device.PathOf("d3/f.bin"), true, CancellationToken.None);

        await open.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(TestDevice.Random(2000, seed: '3'), device.Read("d3/f.bin"));
        Assert.NotEqual("hot", device.StateOf("d1/f.bin"));
        release.SetResult();
    }

    [Fact]
    public async Task A_file_read_since_the_cutoff_is_not_taken_for_cold_whatever_the_engine_last_recorded()
    {
        var server = new FakeDriveServer();
        var mount = server.CreateMount("cold");
        await server.SeedFileAsync(mount.Id, "read.txt", TestDevice.Random(1000, seed: 1));
        await server.SeedFileAsync(mount.Id, "idle.txt", TestDevice.Random(1000, seed: 2));
        await using var device = await TestDevice.StartAsync(server, "b", adapterTweak: NoLooksOfItsOwn);
        await device.AttachAsync(mount);
        await device.Daemon.PullAsync(null, device.PathOf("read.txt"), true, CancellationToken.None);
        await device.Daemon.PullAsync(null, device.PathOf("idle.txt"), true, CancellationToken.None);
        // Pulling one queues a download of its sibling too; a file with a transfer still queued is never evicted.
        await TestDevice.EventuallyAsync(
            () => device.StateOf("read.txt") == "hot" && device.StateOf("idle.txt") == "hot"
                && device.Daemon.GetStatus(null, null).Mounts[0].QueueDepth == 0,
            "both pulled and the queue empty");
        device.Clock.Advance(TimeSpan.FromDays(31));

        // read.txt was read through the file system (the engine never saw it); idle.txt was not touched since the pull.
        File.SetLastAccessTimeUtc(device.PathOf("read.txt"), device.Clock.GetUtcNow().UtcDateTime);
        File.SetLastAccessTimeUtc(device.PathOf("idle.txt"), device.Clock.GetUtcNow().UtcDateTime - TimeSpan.FromDays(40));
        await StillCleanAsync(device, "read.txt", TestDevice.Random(1000, seed: 1));
        await StillCleanAsync(device, "idle.txt", TestDevice.Random(1000, seed: 2));
        await device.Daemon.RunColdSweepAsync(mount.Id.ToString(), CancellationToken.None);

        Assert.Equal("hot", device.StateOf("read.txt"));
        Assert.Equal("placeholder", device.StateOf("idle.txt"));
    }

    [Fact]
    public async Task An_adapter_that_cannot_say_when_files_were_used_has_none_evicted_for_age()
    {
        var server = new FakeDriveServer();
        var mount = server.CreateMount("cold");
        await server.SeedFileAsync(mount.Id, "idle.txt", TestDevice.Random(1000, seed: 2));
        await using var device = await TestDevice.StartAsync(server, "b", adapterTweak: NoLooksOfItsOwn);
        await device.AttachAsync(mount);
        await device.Daemon.PullAsync(null, device.PathOf("idle.txt"), true, CancellationToken.None);
        device.Clock.Advance(TimeSpan.FromDays(31));
        File.SetLastAccessTimeUtc(device.PathOf("idle.txt"), device.Clock.GetUtcNow().UtcDateTime - TimeSpan.FromDays(40));
        await StillCleanAsync(device, "idle.txt", TestDevice.Random(1000, seed: 2));
        var adapter = device.Adapters?.Latest ?? throw new InvalidOperationException("No adapter.");

        adapter.ReportsAccessOverride = false;
        var withoutAccess = await device.Daemon.RunColdSweepAsync(mount.Id.ToString(), CancellationToken.None);
        Assert.Equal(0, withoutAccess);
        Assert.Equal("hot", device.StateOf("idle.txt"));

        // The same file is evicted once the adapter can vouch that it has not been used.
        adapter.ReportsAccessOverride = null;
        Assert.Equal(1, await device.Daemon.RunColdSweepAsync(mount.Id.ToString(), CancellationToken.None));
        Assert.Equal("placeholder", device.StateOf("idle.txt"));
    }

    [Fact]
    public async Task Evicting_does_not_release_a_lease_an_open_took_while_the_eviction_finished()
    {
        var server = new FakeDriveServer { LeaseLength = TimeSpan.FromDays(1) };
        var mount = server.CreateMount("evict");
        await server.SeedFileAsync(mount.Id, "e.txt", TestDevice.Random(1000, seed: 3));
        await using var device = await TestDevice.StartAsync(server, "b");
        await device.AttachAsync(mount);
        await device.Daemon.PullAsync(null, device.PathOf("e.txt"), true, CancellationToken.None);
        Assert.Equal(device.Id, server.LeaseHolder(mount.Id, "e.txt"));
        var engine = device.Daemon.EngineFor(mount.Id.ToString());

        // The copy has gone and the tree is free again, but the eviction has not let go of the lease yet: an open now
        // downloads the file again under the lease it holds.
        engine.Steps = async (step, ct) =>
        {
            if (step == "evict:released-tree")
            {
                engine.Steps = null;
                await device.Daemon.PullAsync(null, device.PathOf("e.txt"), true, ct);
            }
        };
        await device.Daemon.EvictAsync(null, device.PathOf("e.txt"), CancellationToken.None);

        Assert.Equal("hot", device.StateOf("e.txt"));
        Assert.Equal(device.Id, server.LeaseHolder(mount.Id, "e.txt"));
    }

    [Fact]
    public async Task Evicting_does_not_release_a_lease_a_queued_download_was_granted_before_it_started()
    {
        var server = new FakeDriveServer { LeaseLength = TimeSpan.FromDays(1) };
        var mount = server.CreateMount("evict");
        await server.SeedFileAsync(mount.Id, "q.txt", TestDevice.Random(1000, seed: 4));
        await using var device = await TestDevice.StartAsync(server, "b");
        await device.AttachAsync(mount);
        await device.Daemon.PullAsync(null, device.PathOf("q.txt"), true, CancellationToken.None);
        var engine = device.Daemon.EngineFor(mount.Id.ToString());
        var leased = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        // A download queued after the copy went is granted the lease in a batch and then held before it starts, so the
        // file is still a placeholder when the eviction decides whether to release.
        engine.Steps = async (step, ct) =>
        {
            if (step == "evict:released-tree")
            {
                await device.Daemon.PullAsync(null, device.PathOf("q.txt"), false, ct);
                await leased.Task.WaitAsync(ct);
            }
            else if (step == "download:leased")
            {
                leased.TrySetResult();
                await resume.Task.WaitAsync(ct);
            }
        };
        await device.Daemon.EvictAsync(null, device.PathOf("q.txt"), CancellationToken.None);
        resume.SetResult();
        await device.EventuallyStateAsync("q.txt", "hot");

        Assert.Equal(device.Id, server.LeaseHolder(mount.Id, "q.txt"));
    }

    [Fact]
    public async Task A_file_opened_while_an_earlier_queued_download_of_it_waits_can_be_evicted_and_stays_evicted()
    {
        var server = new FakeDriveServer { LeaseLength = TimeSpan.FromDays(1) };
        var mount = server.CreateMount("evict");
        await server.SeedFileAsync(mount.Id, "w.txt", TestDevice.Random(1000, seed: 5));
        await using var device = await TestDevice.StartAsync(server, "b");
        await device.AttachAsync(mount);
        var engine = device.Daemon.EngineFor(mount.Id.ToString());
        var leased = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        // A pull of the project queued the file while it was a placeholder; that download has its lease and is held
        // before it starts, as one waiting for a download slot is.
        engine.Steps = async (step, ct) =>
        {
            if (step == "download:leased")
            {
                leased.TrySetResult();
                await resume.Task.WaitAsync(ct);
            }
            else if (step == "download:finished")
            {
                finished.TrySetResult();
            }
        };
        await device.Daemon.PullAsync(null, device.PathOf("w.txt"), false, CancellationToken.None);
        await leased.Task.WaitAsync(TimeSpan.FromSeconds(30));

        // The user opens the file, which downloads it at once, and then evicts it.
        await device.Daemon.PullAsync(null, device.PathOf("w.txt"), true, CancellationToken.None);
        Assert.Equal("hot", device.StateOf("w.txt"));
        var result = await device.Daemon.EvictAsync(null, device.PathOf("w.txt"), CancellationToken.None);

        Assert.Equal(1, result.Evicted);
        Assert.Equal("placeholder", device.StateOf("w.txt"));

        // The download that was waiting was for a copy the open already made; it does not bring the evicted file back,
        // and does not fetch the content only to throw it away.
        var fetches = server.CallCount("GetVersionChunksAsync");
        resume.SetResult();
        await finished.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal("placeholder", device.StateOf("w.txt"));
        Assert.Equal(fetches, server.CallCount("GetVersionChunksAsync"));
        Assert.NotEqual(device.Id, server.LeaseHolder(mount.Id, "w.txt"));
    }

    [Fact]
    public async Task A_lease_granted_in_a_batch_for_a_download_an_eviction_removed_is_given_back()
    {
        var server = new FakeDriveServer { LeaseLength = TimeSpan.FromDays(1) };
        var mount = server.CreateMount("evict");
        await server.SeedFileAsync(mount.Id, "b.txt", TestDevice.Random(1000, seed: 7));
        await using var device = await TestDevice.StartAsync(server, "b");
        await device.AttachAsync(mount);
        var engine = device.Daemon.EngineFor(mount.Id.ToString());
        var claimed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var prefetch = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var held = 0;

        // A project pull queues the file. Its download is claimed, and the batch lease request for it is held back.
        engine.Steps = async (step, ct) =>
        {
            if (step == "transfers:claimed" && Interlocked.Exchange(ref held, 1) == 0)
            {
                claimed.TrySetResult();
                await prefetch.Task.WaitAsync(ct);
            }
            else if (step == "evict:released-tree")
            {
                // The copy has gone and the download with it; the batch grant for that download lands now, before the
                // eviction decides whether to give the lease back.
                prefetch.TrySetResult();
                await finished.Task.WaitAsync(ct);
            }
            else if (step == "download:finished")
            {
                finished.TrySetResult();
            }
        };
        await device.Daemon.PullAsync(null, device.PathOf("b.txt"), false, CancellationToken.None);
        await claimed.Task.WaitAsync(TimeSpan.FromSeconds(30));

        await device.Daemon.PullAsync(null, device.PathOf("b.txt"), true, CancellationToken.None);
        Assert.Equal("hot", device.StateOf("b.txt"));
        var result = await device.Daemon.EvictAsync(null, device.PathOf("b.txt"), CancellationToken.None);

        Assert.Equal(1, result.Evicted);
        Assert.True(finished.Task.IsCompleted);
        Assert.Equal("placeholder", device.StateOf("b.txt"));
        Assert.NotEqual(device.Id, server.LeaseHolder(mount.Id, "b.txt"));
    }

    [Fact]
    public async Task Opening_a_hot_file_that_was_deleted_meanwhile_is_not_answered_as_local()
    {
        var server = new FakeDriveServer();
        var mount = server.CreateMount("open");
        await server.SeedFileAsync(mount.Id, "gone.txt", TestDevice.Random(1000, seed: 8));
        await using var device = await TestDevice.StartAsync(server, "b", tweak: o => o.QuietPeriod = TimeSpan.FromSeconds(5));
        await device.AttachAsync(mount);
        await device.Daemon.PullAsync(null, device.PathOf("gone.txt"), true, CancellationToken.None);
        Assert.Equal("hot", device.StateOf("gone.txt"));

        File.Delete(device.PathOf("gone.txt"));
        var refused = await Assert.ThrowsAsync<Drive.Sync.Engine.SyncRequestException>(
            () => device.Daemon.PullAsync(null, device.PathOf("gone.txt"), true, CancellationToken.None));

        Assert.Equal(Drive.Sync.Control.ControlErrors.PathNotFound, refused.Code);
        await TestDevice.EventuallyAsync(() => server.Find(mount.Id, "gone.txt") is null, "the deletion to reach the server");
    }
}
