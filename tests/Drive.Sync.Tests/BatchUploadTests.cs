using System.Diagnostics;
using Drive.Contracts;
using Drive.Contracts.Mounts;
using Drive.Sync.Tests.Fakes;

namespace Drive.Sync.Tests;

public sealed class BatchUploadTests
{
    private static long VersionOf(FakeDriveServer server, MountInfo mount, string path) => server.Find(mount.Id, path)?.Version?.Number ?? 0;

    [Fact]
    public async Task Two_thousand_small_files_upload_in_a_bounded_number_of_requests()
    {
        var server = new FakeDriveServer();
        var mount = server.CreateMount("import");

        // What is measured is the cost of the files once the work is known. Nothing is sent until the scan has queued
        // every folder and file (folder creations are due at once, so a slow scan would otherwise send them in as many
        // batches as it found them), and the files' quiet period ends together when the device's clock moves on.
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var device = await TestDevice.StartAsync(server, "a", tweak: o => o.QuietPeriod = TimeSpan.FromHours(1));
        device.Daemon.EngineSteps = (step, ct) => step == "transfers:claim" ? hold.Task.WaitAsync(ct) : Task.CompletedTask;
        const int files = 2000;
        const int folders = 21;
        for (var i = 0; i < files; i++)
        {
            device.Write($"small/d{i % 20}/f{i}.txt", TestDevice.Random(1024, seed: i));
        }

        await device.AttachAsync(mount);
        await TestDevice.EventuallyAsync(
            () => device.Daemon.GetStatus(null, null).Mounts[0].QueueDepth == folders + files, "every folder and file to be queued", seconds: 120);
        device.Clock.Advance(TimeSpan.FromHours(2));
        hold.SetResult();

        await TestDevice.EventuallyAsync(
            () => server.AllPaths(mount.Id).Count(p => p.EndsWith(".txt", StringComparison.Ordinal)) == files
                && server.Commits == files,
            "all 2000 files to be committed",
            seconds: 120);
        Assert.Equal(TestDevice.Random(1024, seed: 1234), server.ReadFile(mount.Id, "small/d14/f1234.txt"));

        // Folders, then declares (which create the files and take the leases), then chunk packs, then commits.
        Assert.Equal(0, server.CallCount("CreateNodeAsync"));
        Assert.Equal(0, server.CallCount("RequestLeaseAsync"));
        Assert.Equal(0, server.CallCount("DeclareIntentAsync"));
        Assert.Equal(0, server.CallCount("UploadChunksAsync"));
        Assert.Equal(0, server.CallCount("CommitUploadAsync"));
        var declares = server.CallCount("DeclareIntentsAsync");
        var commits = server.CallCount("CommitUploadsAsync");
        var packs = server.CallCount("UploadMountChunksAsync");
        Assert.InRange(declares, 4, 40);
        Assert.InRange(commits, 4, 40);
        Assert.InRange(packs, 1, 24);

        // Folder creations go with whichever batch is claimed first, and each claimed batch that runs before they are
        // recorded may send them again; at the smallest batch size a batch sends them in this many calls.
        var batches = (folders + files + DriveLimits.BatchNodesMax - 1) / DriveLimits.BatchNodesMax;
        var callsPerBatch = (folders + Drive.Sync.Engine.MountEngine.BatchCapFloor - 1) / Drive.Sync.Engine.MountEngine.BatchCapFloor;
        var creates = server.CallCount("CreateNodesAsync");
        Assert.True(creates >= 1 && creates <= batches * callsPerBatch, $"{creates} create calls");
        Assert.True(server.TotalRequests < 200, $"{server.TotalRequests} requests for {files} files");
        Assert.True(server.LargestChunkRequestBytes <= DriveLimits.RequestMaxBytes);
    }

    [Fact]
    public async Task One_edited_file_still_uploads_promptly_in_three_requests()
    {
        var server = new FakeDriveServer();
        var mount = server.CreateMount("work");
        await using var device = await TestDevice.StartAsync(server, "a");
        await device.AttachAsync(mount);
        var content = TestDevice.Random(200_000);
        var clock = Stopwatch.StartNew();

        device.Write("one.bin", content);

        await TestDevice.EventuallyAsync(() => VersionOf(server, mount, "one.bin") == 1, "the upload", seconds: 10);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(5), $"took {clock.Elapsed}");
        Assert.Equal(1, server.CallCount("DeclareIntentsAsync"));
        Assert.Equal(1, server.CallCount("UploadMountChunksAsync"));
        Assert.Equal(1, server.CallCount("CommitUploadsAsync"));
        Assert.Equal(0, server.CallCount("RequestLeaseAsync"));
    }

    [Fact]
    public async Task Identical_files_ready_together_send_their_shared_chunks_once()
    {
        var server = new FakeDriveServer();
        var mount = server.CreateMount("dupes");
        // The copies are ready together when all twenty are queued before the first is due. The scan that queues them can
        // take longer than any quiet period on a busy machine, so the quiet period ends only when the device's clock is
        // moved on, after the last one is queued.
        await using var device = await TestDevice.StartAsync(server, "a", tweak: o => o.QuietPeriod = TimeSpan.FromHours(1));
        var content = TestDevice.Random(3 * 1024 * 1024);
        for (var i = 0; i < 20; i++)
        {
            device.Write($"copy{i}.bin", content);
        }

        await device.AttachAsync(mount);
        await TestDevice.EventuallyAsync(() => device.Daemon.GetStatus(null, null).Mounts[0].QueueDepth == 20, "all twenty copies to be queued");
        Assert.Equal(0, server.Commits);
        device.Clock.Advance(TimeSpan.FromHours(2));

        await TestDevice.EventuallyAsync(() => server.Commits == 20, "all twenty copies to be committed", seconds: 60);
        Assert.Equal(content.Length, server.ChunkBytesReceived);
        Assert.Equal(content, server.ReadFile(mount.Id, "copy19.bin"));
    }

    [Fact]
    public async Task One_file_that_waits_and_one_that_conflicts_do_not_hold_up_the_others_in_their_batch()
    {
        var server = new FakeDriveServer();
        var mount = server.CreateMount("mixed");
        await using var a = await TestDevice.StartAsync(server, "a", tweak: o => o.QuietPeriod = TimeSpan.FromMilliseconds(500));
        await a.AttachAsync(mount);
        string[] names = ["f1.txt", "f2.txt", "f3.txt", "f4.txt", "f5.txt", "f6.txt"];
        foreach (var name in names)
        {
            a.Write(name, TestDevice.Random(5000, seed: name.GetHashCode(StringComparison.Ordinal)));
        }

        await TestDevice.EventuallyAsync(() => names.All(n => VersionOf(server, mount, n) == 1 && a.StateOf(n) == "hot"), "all six uploaded and clean");
        var other = server.CreateClient(DeviceId.New());
        var f3 = server.Find(mount.Id, "f3.txt") ?? throw new InvalidOperationException();
        await other.RequestLeaseAsync(f3.Id, CancellationToken.None);
        var held = TestDevice.Random(64);
        var chunks = await new Drive.Sync.Chunking.FastCdcChunker().ChunkAsync(new MemoryStream(held), CancellationToken.None);
        var session = UploadSessionId.New();
        await other.DeclareIntentAsync(
            f3.Id,
            new Drive.Contracts.Sync.DeclareIntentRequest(
                session, 1, chunks.Hash, chunks.Size, chunks.Chunks.Select(c => new Drive.Contracts.Nodes.ChunkRef(c.Hash, c.Length)).ToList()),
            CancellationToken.None);
        await TestDevice.EventuallyAsync(() => a.StateOf("f3.txt") == "placeholder", "a to give f3 up");

        var raced = false;
        server.Hook = async (_, call, _) =>
        {
            if (call == "DeclareIntentsAsync" && !raced)
            {
                raced = true;
                await server.SeedFileAsync(mount.Id, "f5.txt", TestDevice.Random(777, seed: 5));
            }
        };
        var edits = names.ToDictionary(n => n, n => TestDevice.Random(6000, seed: n.GetHashCode(StringComparison.Ordinal) + 1));
        foreach (var name in names)
        {
            a.Write(name, edits[name]);
        }

        foreach (var name in new[] { "f1.txt", "f2.txt", "f4.txt", "f6.txt" })
        {
            await TestDevice.EventuallyAsync(() => VersionOf(server, mount, name) == 2, $"{name} to commit");
            Assert.Equal(edits[name], server.ReadFile(mount.Id, name));
        }

        await TestDevice.EventuallyAsync(
            () => Directory.GetFiles(a.Root, "f5 (conflict a *).txt").Length == 1, "the conflict copy of f5");
        await TestDevice.EventuallyAsync(() => server.AllPaths(mount.Id).Any(p => p.StartsWith("f5 (conflict a", StringComparison.Ordinal)), "the copy on the server");
        Assert.Equal(TestDevice.Random(777, seed: 5), server.ReadFile(mount.Id, "f5.txt"));

        // f3 had already gone back to a placeholder when a wrote into it: bytes written without the content (or the
        // lease) are not an edit of the version the other device holds, so they are kept as a conflict copy.
        await TestDevice.EventuallyAsync(
            () => server.AllPaths(mount.Id).Any(p => p.StartsWith("f3 (conflict a", StringComparison.Ordinal)), "f3's bytes kept as a new file");
        var copy = server.AllPaths(mount.Id).Single(p => p.StartsWith("f3 (conflict a", StringComparison.Ordinal));
        Assert.Equal(edits["f3.txt"], server.ReadFile(mount.Id, copy));
        Assert.Equal(1, VersionOf(server, mount, "f3.txt"));

        await other.AbortUploadAsync(session, CancellationToken.None);
        Assert.Equal(1, VersionOf(server, mount, "f3.txt"));
    }

    [Fact]
    public async Task A_crash_between_declaring_a_batch_and_sending_its_chunks_resumes_the_same_sessions()
    {
        var server = new FakeDriveServer();
        var mount = server.CreateMount("crash");
        await using var device = await TestDevice.StartAsync(server, "a", tweak: o => o.QuietPeriod = TimeSpan.FromMilliseconds(400));
        await device.AttachAsync(mount);
        var reached = 0;
        server.Hook = async (_, call, ct) =>
        {
            if (call == "UploadMountChunksAsync")
            {
                Interlocked.Increment(ref reached);
                await Task.Delay(Timeout.Infinite, ct);
            }
        };
        long total = 0;
        for (var i = 0; i < 30; i++)
        {
            var data = TestDevice.Random(40_000 + i, seed: 100 + i);
            total += data.Length;
            device.Write($"b/f{i}.bin", data);
        }

        await TestDevice.EventuallyAsync(() => Volatile.Read(ref reached) > 0 && server.IntentsDeclared > 0, "a batch to be declared");
        await device.StopDaemonAsync();
        var declaredBefore = server.IntentsDeclared;
        Assert.Equal(0, server.ChunkBytesReceived);
        Assert.Equal(declaredBefore, server.OpenSessions());
        server.Hook = null;
        await device.StartDaemonAsync();
        await device.Daemon.WaitUntilReadyAsync(CancellationToken.None);

        await TestDevice.EventuallyAsync(() => server.Commits == 30, "every file to commit after the restart", seconds: 60);
        Assert.Equal(30, server.IntentsDeclared);
        Assert.Equal(total, server.ChunkBytesReceived);
        Assert.Equal(TestDevice.Random(40_000 + 7, seed: 107), server.ReadFile(mount.Id, "b/f7.bin"));
    }

    [Fact]
    public async Task A_crash_between_sending_the_chunks_and_committing_a_batch_sends_nothing_twice()
    {
        var server = new FakeDriveServer();
        var mount = server.CreateMount("crash2");
        await using var device = await TestDevice.StartAsync(server, "a", tweak: o => o.QuietPeriod = TimeSpan.FromMilliseconds(400));
        await device.AttachAsync(mount);
        var reached = 0;
        server.Hook = async (_, call, ct) =>
        {
            if (call == "CommitUploadsAsync")
            {
                Interlocked.Increment(ref reached);
                await Task.Delay(Timeout.Infinite, ct);
            }
        };
        long total = 0;
        for (var i = 0; i < 30; i++)
        {
            var data = TestDevice.Random(30_000 + i, seed: 200 + i);
            total += data.Length;
            device.Write($"c/f{i}.bin", data);
        }

        await TestDevice.EventuallyAsync(() => Volatile.Read(ref reached) > 0, "a batch to reach its commit");
        await device.StopDaemonAsync();
        server.Hook = null;
        await device.StartDaemonAsync();
        await device.Daemon.WaitUntilReadyAsync(CancellationToken.None);

        await TestDevice.EventuallyAsync(() => server.Commits == 30, "every file to commit after the restart", seconds: 60);
        Assert.Equal(total, server.ChunkBytesReceived);
        Assert.Equal(30, server.IntentsDeclared);
        Assert.Equal(1, VersionOf(server, mount, "c/f9.bin"));
    }

    [Fact]
    public async Task A_commit_that_reports_missing_chunks_gets_them_sent_and_commits_again()
    {
        var server = new FakeDriveServer();
        var mount = server.CreateMount("missing");
        await using var device = await TestDevice.StartAsync(server, "a");
        await device.AttachAsync(mount);
        var content = TestDevice.Random(2_000_000, seed: 3);
        server.DropChunksBeforeNextCommit = true;

        device.Write("m.bin", content);

        await TestDevice.EventuallyAsync(() => VersionOf(server, mount, "m.bin") == 1, "the file to commit after the resend", seconds: 20);
        Assert.Equal(content, server.ReadFile(mount.Id, "m.bin"));
        Assert.Equal(1, server.Commits);
        Assert.True(server.CallCount("CommitUploadsAsync") >= 2);
    }
}
