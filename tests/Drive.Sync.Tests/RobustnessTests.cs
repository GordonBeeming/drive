using Drive.Contracts;
using Drive.Contracts.Mounts;
using Drive.Contracts.Sync;
using Drive.Sync.Tests.Fakes;

namespace Drive.Sync.Tests;

public sealed class RobustnessTests
{
    private static long VersionOf(FakeDriveServer server, MountInfo mount, string path) => server.Find(mount.Id, path)?.Version?.Number ?? 0;

    [Fact]
    public async Task A_feed_page_that_skips_changes_is_refused_and_the_tree_is_listed_again()
    {
        var server = new FakeDriveServer();
        var mount = server.CreateMount("gap");
        await server.SeedFileAsync(mount.Id, "gone.txt", TestDevice.Random(200, seed: 9));
        await using var b = await TestDevice.StartAsync(server, "b");
        await b.AttachAsync(mount);
        Assert.True(b.Exists("gone.txt"));
        await b.StopDaemonAsync();

        // The skipped change is the delete: nothing later in the page would reveal that it was missed.
        await server.CreateClient(DeviceId.New()).DeleteNodeAsync(
            server.Find(mount.Id, "gone.txt")?.Id ?? throw new InvalidOperationException(), CancellationToken.None);
        await server.SeedFileAsync(mount.Id, "new.txt", TestDevice.Random(200, seed: 1));
        server.DropFirstChangeOfNextPage = true;
        await b.StartDaemonAsync();
        await b.Daemon.WaitUntilReadyAsync(CancellationToken.None);

        await TestDevice.EventuallyAsync(() => b.Exists("new.txt") && !b.Exists("gone.txt"), "b to match the server despite the skipped change");
        await TestDevice.EventuallyAsync(
            () => b.Daemon.GetStatus(null, null).Mounts[0].Cursor == server.HeadSeq(mount.Id), "b's cursor to reach the head");
        Assert.False(server.DropFirstChangeOfNextPage);
    }

    [Fact]
    public async Task A_batch_the_server_calls_too_large_is_halved_and_every_file_still_goes_up()
    {
        var server = new FakeDriveServer { RequestBodyLimit = 9_000 };
        var mount = server.CreateMount("big");
        await using var device = await TestDevice.StartAsync(server, "a", tweak: o => o.QuietPeriod = TimeSpan.FromSeconds(5));
        for (var i = 0; i < 60; i++)
        {
            device.Write($"dir{i % 3}/{new string('n', 60)}{i}.txt", TestDevice.Random(600_000 + i, seed: i));
        }

        // Every upload is registered before any is due, then all fall due at once: one claim holds all sixty, so the
        // first batch is always too large, however long registering them took on a busy machine.
        await device.AttachAsync(mount);
        device.Clock.Advance(TimeSpan.FromSeconds(10));

        await TestDevice.EventuallyAsync(() => server.Commits == 60, "all sixty files to commit", seconds: 90);
        Assert.True(server.RefusedTooLarge > 0, "the server never saw a request that was too large");
        Assert.Empty(device.Daemon.GetStatus(null, null).Mounts[0].Failed);
        Assert.Equal(TestDevice.Random(600_000 + 7, seed: 7), server.ReadFile(mount.Id, $"dir1/{new string('n', 60)}7.txt"));
    }

    [Fact]
    public async Task A_lease_the_sweep_took_back_after_it_lapsed_costs_the_device_neither_a_hot_file_nor_an_edit()
    {
        var server = new FakeDriveServer();
        var mount = server.CreateMount("expiry");
        await using var device = await TestDevice.StartAsync(server, "a", tweak: o => o.QuietPeriod = TimeSpan.FromSeconds(4));
        await device.AttachAsync(mount);
        var edited = TestDevice.Random(900, seed: 2);
        await server.SeedFileAsync(mount.Id, "clean.txt", TestDevice.Random(800, seed: 1));
        await server.SeedFileAsync(mount.Id, "edited.txt", TestDevice.Random(800, seed: 3));
        await TestDevice.EventuallyAsync(() => device.Exists("clean.txt") && device.Exists("edited.txt"), "the placeholders");
        await device.Daemon.PullAsync(null, device.PathOf("clean.txt"), true, CancellationToken.None);
        await device.Daemon.PullAsync(null, device.PathOf("edited.txt"), true, CancellationToken.None);
        await TestDevice.EventuallyAsync(() => device.StateOf("clean.txt") == "hot" && device.StateOf("edited.txt") == "hot", "both pulled");
        File.WriteAllBytes(device.PathOf("edited.txt"), edited);
        await TestDevice.EventuallyAsync(() => device.StateOf("edited.txt") != "hot", "the edit to be noticed");

        server.ExpireLease(mount.Id, "clean.txt", device.Id);
        server.ExpireLease(mount.Id, "edited.txt", device.Id);

        // Nobody else holds either file, so the copy stays, and the edit goes up as the next version.
        await TestDevice.EventuallyAsync(() => server.Find(mount.Id, "edited.txt")?.Version?.Number == 2, "the edit to be uploaded", seconds: 40);
        Assert.Equal(edited, server.ReadFile(mount.Id, "edited.txt"));
        Assert.Equal("hot", device.StateOf("clean.txt"));
        Assert.Equal(800, device.LengthOf("clean.txt"));
        Assert.Empty(Directory.GetFiles(device.Root, "*(conflict*"));
        await TestDevice.EventuallyAsync(
            () => server.LeaseHolder(mount.Id, "clean.txt") == device.Id, "the lease on the clean file to be taken again");
    }

    [Fact]
    public async Task A_device_demoted_to_reader_while_an_upload_is_queued_ends_with_a_failure_not_a_retry_loop()
    {
        var server = new FakeDriveServer();
        var mount = server.CreateMount("demoted");
        await using var device = await TestDevice.StartAsync(server, "a", tweak: o => o.QuietPeriod = TimeSpan.FromMilliseconds(600));
        await device.AttachAsync(mount);

        device.Write("late.txt", TestDevice.Random(900));
        device.Api.Role = MountRole.Reader;

        await TestDevice.EventuallyAsync(
            () => device.Daemon.GetStatus(null, null).Mounts[0].Failed.Any(f => f.Path == "late.txt"), "the refused upload to be listed");
        var calls = server.CallCount("DeclareIntentsAsync");
        await Task.Delay(2000);
        Assert.InRange(server.CallCount("DeclareIntentsAsync") - calls, 0, 2);
        await TestDevice.EventuallyAsync(
            () => device.Daemon.GetStatus(null, null).Mounts[0].Failed.Any(f => f.Path == "late.txt" && f.Reason.Contains("insufficient_role", StringComparison.Ordinal)),
            "the reason to say insufficient_role");
        Assert.Null(server.Find(mount.Id, "late.txt"));
    }

    [Fact]
    public async Task A_restart_after_the_lease_was_found_taken_still_makes_the_conflict_copy_without_declaring_again()
    {
        var server = new FakeDriveServer();
        var mount = server.CreateMount("journal");
        await using var device = await TestDevice.StartAsync(server, "a");
        await device.AttachAsync(mount);
        var original = TestDevice.Random(3000, seed: 1);
        device.Write("held.txt", original);
        await TestDevice.EventuallyAsync(() => VersionOf(server, mount, "held.txt") == 1 && device.StateOf("held.txt") == "hot", "the first upload");
        var node = server.Find(mount.Id, "held.txt") ?? throw new InvalidOperationException();
        var other = server.CreateClient(DeviceId.New());
        var taken = false;
        var aborting = 0;
        server.Hook = async (_, call, ct) =>
        {
            if (call == "DeclareIntentsAsync" && !taken)
            {
                taken = true;
                await other.RequestLeaseAsync(node.Id, ct);
            }

            if (call == "AbortUploadAsync")
            {
                Interlocked.Increment(ref aborting);
                await Task.Delay(Timeout.Infinite, ct);
            }
        };
        var edit = TestDevice.Random(3500, seed: 2);

        File.WriteAllBytes(device.PathOf("held.txt"), edit);
        await TestDevice.EventuallyAsync(() => Volatile.Read(ref aborting) > 0, "the engine to act on the lost lease");
        await device.StopDaemonAsync();
        var declares = server.CallCount("DeclareIntentsAsync");
        server.Hook = null;
        await device.StartDaemonAsync();
        await device.Daemon.WaitUntilReadyAsync(CancellationToken.None);

        var copy = "";
        await TestDevice.EventuallyAsync(
            () =>
            {
                copy = Directory.GetFiles(device.Root, "held (conflict a *).txt").Select(Path.GetFileName).FirstOrDefault() ?? "";
                return copy.Length > 0;
            },
            "the conflict copy after the restart");
        Assert.Equal(edit, device.Read(copy));
        await TestDevice.EventuallyAsync(() => VersionOf(server, mount, copy) == 1, "the copy on the server");
        Assert.Equal(original, server.ReadFile(mount.Id, "held.txt"));
        Assert.Equal(declares + 1, server.CallCount("DeclareIntentsAsync"));
        await device.EventuallyStateAsync("held.txt", "placeholder");
    }
}
