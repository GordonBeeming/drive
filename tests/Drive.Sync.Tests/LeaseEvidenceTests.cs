using Drive.Contracts;
using Drive.Contracts.Nodes;
using Drive.Contracts.Sync;
using Drive.Sync.Chunking;
using Drive.Sync.Tests.Fakes;

namespace Drive.Sync.Tests;

/// <summary>What the feed said about a file's lease must survive a renewal and an upload that completes after it.</summary>
public sealed class LeaseEvidenceTests
{
    private static ChunkRef[] ToRefs(FileChunks chunks) =>
        chunks.Chunks.Select(c => new ChunkRef(c.Hash, c.Length)).ToArray();

    private static long Cursor(TestDevice device) => device.Daemon.GetStatus(null, null).Mounts[0].Cursor;

    [Fact]
    public async Task Losing_a_lease_after_a_metadata_change_does_not_copy_unchanged_bytes()
    {
        var server = new FakeDriveServer();
        var mount = server.CreateMount("touch");
        const string path = "report.txt";
        await server.SeedFileAsync(mount.Id, path, TestDevice.Random(2000, seed: 11));
        await using var device = await TestDevice.StartAsync(server, "a", adapterTweak: options =>
        {
            options.UseWatcher = false;
            options.ScanInterval = TimeSpan.FromHours(1);
        });
        await device.AttachAsync(mount);
        await device.Daemon.PullAsync(null, device.PathOf(path), true, CancellationToken.None);
        File.SetLastWriteTimeUtc(device.PathOf(path), DateTime.UtcNow.AddMinutes(-1));
        var node = server.Find(mount.Id, path) ?? throw new InvalidOperationException("Missing server node.");
        await server.CreateClient(DeviceId.New()).RequestLeaseAsync(node.Id, CancellationToken.None);
        await device.EventuallyStateAsync(path, "placeholder");
        Assert.Empty(Directory.GetFiles(device.Root, "report (conflict*"));
        Assert.DoesNotContain(server.AllPaths(mount.Id), p => p.Contains("conflict", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_renewal_that_takes_the_lease_back_does_not_make_an_edit_made_meanwhile_a_version()
    {
        var server = new FakeDriveServer { LeaseLength = TimeSpan.FromDays(1) };
        var mount = server.CreateMount("renew");

        // Every hot file is due for renewal, and a save is looked at only after five seconds of quiet.
        await using var a = await TestDevice.StartAsync(server, "a", tweak: o =>
        {
            o.LeaseRenewBefore = TimeSpan.FromDays(3650);
            o.QuietPeriod = TimeSpan.FromSeconds(5);
        });
        await a.AttachAsync(mount);
        var original = TestDevice.Random(3000, seed: 1);
        a.Write("r.txt", original);
        await TestDevice.EventuallyAsync(() => server.Find(mount.Id, "r.txt")?.Version?.Number == 1 && a.StateOf("r.txt") == "hot", "the first upload", 60);
        var node = server.Find(mount.Id, "r.txt") ?? throw new InvalidOperationException();

        // a's feed is held, so it hears nothing of what follows; another device takes the lease and commits nothing.
        server.Hook = async (who, call, ct) =>
        {
            if (who == a.Id && call == "GetChangesAsync")
            {
                await Task.Delay(Timeout.Infinite, ct);
            }
        };
        var other = server.CreateClient(DeviceId.New());
        await other.RequestLeaseAsync(node.Id, CancellationToken.None);
        var edit = TestDevice.Random(3500, seed: 2);
        File.WriteAllBytes(a.PathOf("r.txt"), edit);

        await a.Daemon.EngineFor(mount.Id.ToString()).RenewLeasesAsync(CancellationToken.None);
        server.Hook = null;

        // The renewal itself judged the copy: it is not kept as the file's content under the new grant.
        Assert.NotEqual("hot", a.StateOf("r.txt"));

        string? copy = null;
        await TestDevice.EventuallyAsync(
            () => (copy = Directory.GetFiles(a.Root, "r (conflict a *).txt").Select(Path.GetFileName).FirstOrDefault()) is not null
                && server.Find(mount.Id, copy!)?.Version?.Number == 1,
            "the edit to go up as a conflict copy", 60);
        Assert.Equal(edit, server.ReadFile(mount.Id, copy!));
        Assert.Equal(original, server.ReadFile(mount.Id, "r.txt"));
        Assert.Equal(1, server.Find(mount.Id, "r.txt")?.Version?.Number);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_takeover_the_feed_reports_while_a_commit_answer_is_on_its_way_is_not_undone_by_the_answer(bool otherCommits)
    {
        var server = new FakeDriveServer { LeaseLength = TimeSpan.FromDays(1) };
        var mount = server.CreateMount("commit");
        await using var a = await TestDevice.StartAsync(server, "a");
        await a.AttachAsync(mount);
        a.Write("c.txt", TestDevice.Random(3000, seed: 3));
        await TestDevice.EventuallyAsync(() => server.Find(mount.Id, "c.txt")?.Version?.Number == 1 && a.StateOf("c.txt") == "hot", "the first upload", 60);
        var node = server.Find(mount.Id, "c.txt") ?? throw new InvalidOperationException();
        var other = server.CreateClient(DeviceId.New());
        var theirs = TestDevice.Random(4500, seed: 9);
        var held = 0;

        // a's second commit is applied, and its answer waits until the other device has taken the file (and, in one
        // case, committed a newer version) and a's feed has delivered all of it.
        server.AfterHook = async (who, call, ct) =>
        {
            if (who != a.Id || Interlocked.Exchange(ref held, 1) != 0)
            {
                return;
            }

            await other.RequestLeaseAsync(node.Id, ct);
            if (otherCommits)
            {
                var chunks = await new FastCdcChunker().ChunkAsync(new MemoryStream(theirs), ct);
                var session = UploadSessionId.New();
                await other.DeclareIntentAsync(node.Id, new DeclareIntentRequest(session, 2, chunks.Hash, chunks.Size, ToRefs(chunks)), ct);
                using var pack = new MemoryStream();
                var writer = new ChunkPackWriter();
                foreach (var c in chunks.Chunks)
                {
                    writer.TryAdd(c.Hash, theirs.AsMemory((int)c.Offset, c.Length));
                }

                await writer.WriteToAsync(pack, ct);
                pack.Position = 0;
                await other.UploadChunksAsync(session, pack, ct);
                await other.CommitUploadAsync(session, ct);
            }

            var head = server.HeadSeq(mount.Id);
            await TestDevice.EventuallyAsync(() => Cursor(a) >= head, "a's feed to deliver the other device's changes");
        };
        a.Write("c.txt", TestDevice.Random(3200, seed: 4));

        await TestDevice.EventuallyAsync(() => Volatile.Read(ref held) == 1 && a.StateOf("c.txt") == "placeholder", "a to give up its copy", 60);
        Assert.Equal(otherCommits ? 3 : 2, server.Find(mount.Id, "c.txt")?.Version?.Number);
        Assert.Equal(otherCommits ? 3 : 2, a.Daemon.GetStatus(null, a.PathOf("c.txt")).Path?.Version);
        Assert.Equal(0, a.LengthOf("c.txt"));
        Assert.Equal(other.Device, server.LeaseHolder(mount.Id, "c.txt"));
        Assert.Empty(Directory.GetFiles(a.Root, "c (conflict*"));
    }

    [Fact]
    public async Task A_device_back_after_its_lease_was_swept_does_not_take_the_file_from_the_device_now_editing_it()
    {
        var server = new FakeDriveServer { LeaseLength = TimeSpan.FromDays(1) };
        var mount = server.CreateMount("weekend");
        var friday = TestDevice.Random(2000, seed: 11);
        await server.SeedFileAsync(mount.Id, "report.txt", friday);

        // Friday: a pulls the file, then is shut for the weekend and the sweep takes its lapsed lease.
        var a = await TestDevice.StartAsync(server, "a");
        await using var _ = a;
        await a.AttachAsync(mount);
        await a.Daemon.PullAsync(null, a.PathOf("report.txt"), true, CancellationToken.None);
        await a.StopDaemonAsync();
        server.ExpireLease(mount.Id, "report.txt", a.Id);

        // Monday: b opens the file, takes the lease and edits it; nothing is committed while a starts.
        await using var b = await TestDevice.StartAsync(server, "b", tweak: o => o.QuietPeriod = TimeSpan.FromSeconds(8));
        await b.AttachAsync(mount);
        await b.Daemon.PullAsync(null, b.PathOf("report.txt"), true, CancellationToken.None);
        Assert.Equal(b.Id, server.LeaseHolder(mount.Id, "report.txt"));
        var monday = TestDevice.Random(2500, seed: 12);
        File.WriteAllBytes(b.PathOf("report.txt"), monday);

        await a.StartDaemonAsync();
        await a.Daemon.WaitUntilReadyAsync(CancellationToken.None);
        await a.Daemon.EngineFor(mount.Id.ToString()).RenewLeasesAsync(CancellationToken.None);

        // a gives its copy up; b keeps the lease and its edit becomes the next version, not a conflict copy.
        await a.EventuallyStateAsync("report.txt", "placeholder");
        Assert.Equal(b.Id, server.LeaseHolder(mount.Id, "report.txt"));
        await TestDevice.EventuallyAsync(() => server.Find(mount.Id, "report.txt")?.Version?.Number == 2, "b's edit as version 2", 60);
        Assert.Equal(monday, server.ReadFile(mount.Id, "report.txt"));
        Assert.Empty(Directory.GetFiles(b.Root, "report (conflict*"));
        Assert.DoesNotContain(server.AllPaths(mount.Id), p => p.Contains("conflict", StringComparison.Ordinal));
    }
}
