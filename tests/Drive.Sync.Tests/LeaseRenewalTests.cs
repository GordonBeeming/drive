using Drive.Contracts;
using Drive.Contracts.Mounts;
using Drive.Sync.Tests.Fakes;

namespace Drive.Sync.Tests;

public sealed class LeaseRenewalTests
{
    private static Task<TestDevice> StartAsync(FakeDriveServer server, string name = "a") =>
        TestDevice.StartAsync(server, name, tweak: o =>
        {
            o.LeaseRenewInterval = TimeSpan.FromMilliseconds(300);
            o.LeaseRenewBefore = TimeSpan.FromSeconds(2);
        });

    [Fact]
    public async Task A_file_that_stays_hot_keeps_its_lease_through_the_servers_sweeps()
    {
        var server = new FakeDriveServer { LeaseLength = TimeSpan.FromSeconds(3) };
        var mount = server.CreateMount("renew");
        await server.SeedFileAsync(mount.Id, "keep.txt", TestDevice.Random(900, seed: 1));
        await using var device = await StartAsync(server);
        await device.AttachAsync(mount);
        await device.Daemon.PullAsync(null, device.PathOf("keep.txt"), true, CancellationToken.None);
        await TestDevice.EventuallyAsync(() => device.StateOf("keep.txt") == "hot", "the file to be pulled");

        var until = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < until)
        {
            server.SweepLapsedLeases(mount.Id);
            await Task.Delay(150);
        }

        Assert.Equal("hot", device.StateOf("keep.txt"));
        Assert.Equal(device.Id, server.LeaseHolder(mount.Id, "keep.txt"));
        Assert.Equal(900, device.LengthOf("keep.txt"));
    }

    [Fact]
    public async Task A_device_that_was_off_while_its_lease_lapsed_takes_the_lease_again_and_stays_hot()
    {
        var server = new FakeDriveServer { LeaseLength = TimeSpan.FromSeconds(2) };
        var mount = server.CreateMount("offline");
        await server.SeedFileAsync(mount.Id, "keep.txt", TestDevice.Random(900, seed: 1));
        await using var device = await StartAsync(server);
        await device.AttachAsync(mount);
        await device.Daemon.PullAsync(null, device.PathOf("keep.txt"), true, CancellationToken.None);
        await TestDevice.EventuallyAsync(() => device.StateOf("keep.txt") == "hot", "the file to be pulled");
        await device.StopDaemonAsync();
        await Task.Delay(2500);
        Assert.Equal(1, server.SweepLapsedLeases(mount.Id));
        Assert.Null(server.LeaseHolder(mount.Id, "keep.txt"));

        await device.StartDaemonAsync();
        await device.Daemon.WaitUntilReadyAsync(CancellationToken.None);

        await TestDevice.EventuallyAsync(
            () => server.LeaseHolder(mount.Id, "keep.txt") == device.Id, "the lease to be taken again",
            context: () => device.Dump(server, mount.Id));
        Assert.Equal("hot", device.StateOf("keep.txt"));
        Assert.Equal(900, device.LengthOf("keep.txt"));
    }

    [Fact]
    public async Task A_lapsed_copy_is_given_up_when_another_device_committed_a_newer_version_meanwhile()
    {
        var server = new FakeDriveServer { LeaseLength = TimeSpan.FromSeconds(2) };
        var mount = server.CreateMount("stale");
        await server.SeedFileAsync(mount.Id, "moved-on.txt", TestDevice.Random(900, seed: 1));
        await using var device = await StartAsync(server);
        await device.AttachAsync(mount);
        await device.Daemon.PullAsync(null, device.PathOf("moved-on.txt"), true, CancellationToken.None);
        await TestDevice.EventuallyAsync(() => device.StateOf("moved-on.txt") == "hot", "the file to be pulled");
        await device.StopDaemonAsync();
        await Task.Delay(2500);
        server.SweepLapsedLeases(mount.Id);
        await server.SeedFileAsync(mount.Id, "moved-on.txt", TestDevice.Random(1200, seed: 2));

        await device.StartDaemonAsync();
        await device.Daemon.WaitUntilReadyAsync(CancellationToken.None);

        await device.EventuallyStateAsync("moved-on.txt", "placeholder");
        Assert.Equal(0, device.LengthOf("moved-on.txt"));
    }

    [Fact]
    public async Task Renewal_asks_for_many_leases_in_few_calls()
    {
        var server = new FakeDriveServer { LeaseLength = TimeSpan.FromSeconds(3) };
        var mount = server.CreateMount("many");
        await server.SeedFileAsync(mount.Id, "proj/App.sln", TestDevice.Random(100, seed: 0));
        for (var i = 0; i < 150; i++)
        {
            await server.SeedFileAsync(mount.Id, $"proj/f{i}.txt", TestDevice.Random(200, seed: i));
        }

        await using var device = await StartAsync(server);
        await device.AttachAsync(mount);
        await device.Daemon.PullAsync(null, device.PathOf("proj/App.sln"), true, CancellationToken.None);
        await TestDevice.EventuallyAsync(() => device.Daemon.GetStatus(null, null).Mounts[0].FileStates["hot"] == 151, "the project to be pulled", seconds: 60);
        var before = server.BatchLeaseCalls;

        await Task.Delay(6000);
        server.SweepLapsedLeases(mount.Id);

        Assert.Equal(151, device.Daemon.GetStatus(null, null).Mounts[0].FileStates["hot"]);
        Assert.InRange(server.BatchLeaseCalls - before, 1, 40);
    }

    [Fact]
    public async Task A_notice_for_an_older_grant_does_not_evict_a_file_whose_lease_was_granted_again()
    {
        var server = new FakeDriveServer();
        var mount = server.CreateMount("generations");
        await server.SeedFileAsync(mount.Id, "keep.txt", TestDevice.Random(900, seed: 1));
        await using var device = await StartAsync(server);
        await device.AttachAsync(mount);
        await device.Daemon.PullAsync(null, device.PathOf("keep.txt"), true, CancellationToken.None);
        await TestDevice.EventuallyAsync(() => device.StateOf("keep.txt") == "hot", "the file to be pulled");
        var node = server.Find(mount.Id, "keep.txt") ?? throw new InvalidOperationException();
        var other = server.CreateClient(DeviceId.New());

        // Grant 2 goes to another device (this one is told and gives the copy up); grant 3 comes back to this one.
        await other.RequestLeaseAsync(node.Id, CancellationToken.None);
        await TestDevice.EventuallyAsync(() => device.StateOf("keep.txt") == "placeholder", "the copy to be given up");
        await device.Daemon.PullAsync(null, device.PathOf("keep.txt"), true, CancellationToken.None);
        await TestDevice.EventuallyAsync(() => device.StateOf("keep.txt") == "hot" && server.LeaseHolder(mount.Id, "keep.txt") == device.Id, "the file to be pulled again");

        server.AnnounceRevocation(mount.Id, "keep.txt", device.Id, generation: 2);
        await TestDevice.EventuallyAsync(() => device.Daemon.GetStatus(null, null).Mounts[0].Cursor >= server.HeadSeq(mount.Id), "the notice to be read");
        Assert.Equal("hot", device.StateOf("keep.txt"));
        Assert.Equal(900, device.LengthOf("keep.txt"));

        server.AnnounceRevocation(mount.Id, "keep.txt", device.Id, generation: 3);
        await TestDevice.EventuallyAsync(() => device.StateOf("keep.txt") == "placeholder", "the notice for the current grant to take effect");
    }
}
