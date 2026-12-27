using Drive.Contracts;
using Drive.Sync.Engine;
using Drive.Sync.State;
using Drive.Sync.Tests.Fakes;
using Microsoft.Data.Sqlite;

namespace Drive.Sync.Tests;

public sealed class RemoteNewerRecoveryTests
{
    [Fact]
    public async Task Resuming_a_conflict_uses_the_server_head_even_if_an_older_version_was_saved()
    {
        const string path = "interrupted.txt";
        var server = new FakeDriveServer();
        var mount = server.CreateMount("work");
        await server.SeedFileAsync(mount.Id, path, "first"u8.ToArray());
        var first = server.Find(mount.Id, path)?.Version ?? throw new InvalidOperationException("Missing initial version.");
        await server.SeedFileAsync(mount.Id, path, "second"u8.ToArray());
        var node = server.Find(mount.Id, path) ?? throw new InvalidOperationException("Missing server node.");
        await using var device = await TestDevice.StartAsync(server, "a");
        await device.AttachAsync(mount);
        await device.StopDaemonAsync();
        using (var store = StateStore.Open(Path.Combine(device.StateDirectory, "state.db")))
        {
            Assert.Equal(2, store.GetNode(mount.Id, node.Id)?.VersionNumber);
            store.SetRemoteNewer(mount.Id, node.Id, first);
            store.SetState(mount.Id, node.Id, NodeState.Conflict, "interrupted copy.txt");
        }

        await device.StartDaemonAsync();
        await TestDevice.EventuallyAsync(() => device.StateOf(path) == "placeholder", "conflict recovery");
        Assert.Equal(2, device.Daemon.StoreForTests.GetNode(mount.Id, node.Id)?.VersionNumber);
        Assert.Null(device.Daemon.StoreForTests.GetRemoteNewer(mount.Id, node.Id));
    }

    [Fact]
    public async Task An_already_recorded_remote_version_does_not_turn_a_normal_edit_into_a_conflict()
    {
        const string path = "lease.txt";
        var server = new FakeDriveServer();
        var mount = server.CreateMount("work");
        await using var device = await TestDevice.StartAsync(server, "a");
        await device.AttachAsync(mount);
        var store = device.Daemon.StoreForTests;
        device.Write(path, TestDevice.Random(300, seed: 4));
        await TestDevice.EventuallyAsync(
            () => device.StateOf(path) == "hot" && device.Daemon.GetStatus(null, null).Mounts[0].QueueDepth == 0,
            "the first upload to finish");

        var node = server.Find(mount.Id, path) ?? throw new InvalidOperationException("The commit is missing.");
        var version = node.Version ?? throw new InvalidOperationException("The version is missing.");
        store.SetRemoteNewer(mount.Id, node.Id, version);
        var edit = TestDevice.Random(500, seed: 5);
        device.Write(path, edit);

        await TestDevice.EventuallyAsync(
            () => server.Find(mount.Id, path)?.Version?.Number == 2 && device.StateOf(path) == "hot"
                && device.Daemon.GetStatus(null, null).Mounts[0].QueueDepth == 0,
            "the edit to upload as the original file's next version",
            context: () => device.Dump(server, mount.Id));
        Assert.Equal(edit, server.ReadFile(mount.Id, path));
        Assert.Null(store.GetRemoteNewer(mount.Id, node.Id));
        Assert.Empty(Directory.GetFiles(device.Root, "lease (conflict a *).txt"));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task Lease_loss_during_commit_is_replayed_after_disk_full(bool newerVersion, bool editDuringWait)
    {
        const string path = "lease.txt";
        var server = new FakeDriveServer();
        var mount = server.CreateMount("work");
        await using var device = await TestDevice.StartAsync(server, "a");
        await device.AttachAsync(mount);
        var store = device.Daemon.StoreForTests;
        var other = DeviceId.New();
        var committed = TestDevice.Random(300, seed: 1);
        var newer = TestDevice.Random(400, seed: 2);
        var edit = TestDevice.Random(500, seed: 3);
        var diskFull = 1;
        var failedEvictions = 0;
        var handledCommit = 0;

        device.BeforeAdapterCall = (method, candidate, _) =>
        {
            if (method == "EvictAsync" && candidate == path && Volatile.Read(ref diskFull) == 1)
            {
                Interlocked.Increment(ref failedEvictions);
                throw new SqliteException("database or disk is full", 13);
            }

            return Task.CompletedTask;
        };
        store.BeforeWrite = sql =>
        {
            if (Volatile.Read(ref failedEvictions) > 0 && Volatile.Read(ref diskFull) == 1
                && sql.StartsWith("UPDATE transfers SET state = 0 WHERE id", StringComparison.Ordinal))
            {
                throw new SqliteException("database or disk is full", 13);
            }
        };
        server.AfterHook = async (deviceId, call, ct) =>
        {
            if (deviceId != device.Id || call != nameof(FakeDriveApi.CommitUploadsAsync)
                || Interlocked.Exchange(ref handledCommit, 1) != 0)
            {
                return;
            }

            if (newerVersion)
            {
                await server.SeedFileAsync(mount.Id, path, newer, other);
            }
            else
            {
                var node = server.Find(mount.Id, path) ?? throw new InvalidOperationException("The commit is missing.");
                await server.CreateClient(other).RequestLeaseAsync(node.Id, ct);
            }

            var head = server.HeadSeq(mount.Id);
            await TestDevice.EventuallyAsync(
                () => device.Daemon.GetStatus(null, null).Mounts[0].Cursor >= head,
                "the feed to record the lease loss while the commit response is in flight");
        };

        device.Write(path, committed);
        await TestDevice.EventuallyAsync(
            () => Volatile.Read(ref failedEvictions) > 0 && device.Daemon.GetStatus(null, null).Mounts[0].State == "disk-full",
            "disk pressure while settling the committed upload");
        var node = server.Find(mount.Id, path) ?? throw new InvalidOperationException("The commit is missing.");
        Assert.Equal(MountEngine.LeaseLostMarker, store.GetNode(mount.Id, node.Id)?.Aux);
        Assert.Equal(newerVersion, store.GetRemoteNewer(mount.Id, node.Id) is not null);
        Assert.Equal(committed, device.Read(path));

        if (editDuringWait)
        {
            device.Write(path, edit);
            await TestDevice.EventuallyAsync(() => device.StateOf(path) == "dirty", "the edit to be recorded while the disk is full");
            Assert.Equal(MountEngine.LeaseLostMarker, store.GetNode(mount.Id, node.Id)?.Aux);
        }

        Volatile.Write(ref diskFull, 0);

        await TestDevice.EventuallyAsync(
            () => device.StateOf(path) == "placeholder"
                && device.Daemon.GetStatus(null, null).Mounts[0] is { State: "ready", QueueDepth: 0 },
            "the original path and queue to settle without a restart",
            context: () => device.Dump(server, mount.Id));
        Assert.Null(store.GetRemoteNewer(mount.Id, node.Id));
        Assert.Null(store.GetNode(mount.Id, node.Id)?.Aux);
        Assert.Equal(newerVersion ? 2 : 1, device.Daemon.GetStatus(null, device.PathOf(path)).Path?.Version);
        Assert.Equal(newerVersion ? newer : committed, server.ReadFile(mount.Id, path));

        var conflicts = Directory.GetFiles(device.Root, "lease (conflict a *).txt");
        if (editDuringWait)
        {
            var conflict = Path.GetFileName(Assert.Single(conflicts));
            Assert.Equal(edit, server.ReadFile(mount.Id, conflict));
        }
        else
        {
            Assert.Empty(conflicts);
        }
    }
}
