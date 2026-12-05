using Drive.Contracts;
using Drive.Contracts.Nodes;
using Drive.Contracts.Sync;
using Drive.Sync.Chunking;
using Drive.Sync.Platform;
using Drive.Sync.Tests.Fakes;

namespace Drive.Sync.Tests;

/// <summary>What happens when a local deletion, a lease taken elsewhere or adopted bytes meet a download in flight.</summary>
public sealed class LeaseAndDeleteRaceTests
{
    private static ChunkRef[] ToRefs(FileChunks chunks) =>
        chunks.Chunks.Select(c => new ChunkRef(c.Hash, c.Length)).ToArray();

    [Fact]
    public async Task A_placeholder_deleted_while_its_download_runs_is_deleted_on_the_server_not_brought_back()
    {
        var server = new FakeDriveServer();
        var mount = server.CreateMount("race");
        await server.SeedFileAsync(mount.Id, "x.txt", TestDevice.Random(2000, seed: 1));
        await server.SeedFileAsync(mount.Id, "keep.txt", TestDevice.Random(2000, seed: 2));
        await using var device = await TestDevice.StartAsync(server, "b");
        await device.AttachAsync(mount);
        var downloading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        server.Hook = async (_, call, ct) =>
        {
            if (call == "OpenChunkAsync")
            {
                downloading.TrySetResult();
                await release.Task.WaitAsync(ct);
            }
        };
        await device.Daemon.PullAsync(null, device.PathOf("x.txt"), false, CancellationToken.None);
        await downloading.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal("hydrating", device.StateOf("x.txt"));

        // The engine looks at the deleted path while the download still holds the file.
        var looked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var adapter = device.Adapters?.Latest ?? throw new InvalidOperationException("No adapter.");
        adapter.OnState = (path, state) =>
        {
            if (path == "x.txt" && !state.Exists && device.StateOf("x.txt") == "hydrating")
            {
                looked.TrySetResult();
            }
        };
        File.Delete(device.PathOf("x.txt"));
        await adapter.Sink!.ReportAsync(new LocalEvent(LocalEventKind.Deleted, "x.txt"), CancellationToken.None);
        await looked.Task.WaitAsync(TimeSpan.FromSeconds(30));
        release.SetResult();

        await TestDevice.EventuallyAsync(() => server.Find(mount.Id, "x.txt") is null, "the deletion to reach the server");
        Assert.False(device.Exists("x.txt"));
        Assert.NotNull(server.Find(mount.Id, "keep.txt"));
    }

    [Fact]
    public async Task A_download_whose_batch_grant_was_revoked_before_it_started_installs_nothing()
    {
        var server = new FakeDriveServer { LeaseLength = TimeSpan.FromDays(1) };
        var mount = server.CreateMount("race");
        await server.SeedFileAsync(mount.Id, "g.txt", TestDevice.Random(2000, seed: 3));
        await using var device = await TestDevice.StartAsync(server, "b");
        await device.AttachAsync(mount);
        var node = server.Find(mount.Id, "g.txt") ?? throw new InvalidOperationException();
        var other = server.CreateClient(DeviceId.New());
        var engine = device.Daemon.EngineFor(mount.Id.ToString());
        var leased = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        engine.Steps = async (step, ct) =>
        {
            if (step == "download:leased")
            {
                leased.TrySetResult();
                await resume.Task.WaitAsync(ct);
            }
        };

        // The queued download has its grant from the batch request and is held before it starts.
        await device.Daemon.PullAsync(null, device.PathOf("g.txt"), false, CancellationToken.None);
        await leased.Task.WaitAsync(TimeSpan.FromSeconds(30));

        // Another device takes the file, and this device's feed delivers the notice while the file is still a placeholder.
        await other.RequestLeaseAsync(node.Id, CancellationToken.None);
        var head = server.HeadSeq(mount.Id);
        await TestDevice.EventuallyAsync(() => device.Daemon.GetStatus(null, null).Mounts[0].Cursor >= head, "the revocation to be read");
        resume.SetResult();
        await TestDevice.EventuallyAsync(() => device.Daemon.GetStatus(null, null).Mounts[0].QueueDepth == 0, "the download to finish");

        Assert.Equal("placeholder", device.StateOf("g.txt"));
        Assert.Equal(0, device.LengthOf("g.txt"));
        Assert.NotEqual(device.Id, server.LeaseHolder(mount.Id, "g.txt"));
    }

    [Fact]
    public async Task Matching_bytes_adopted_while_another_device_is_uploading_are_given_up_not_kept_hot()
    {
        var server = new FakeDriveServer { LeaseLength = TimeSpan.FromDays(1) };
        var mount = server.CreateMount("adopt");
        var content = TestDevice.Random(3000, seed: 5);
        await server.SeedFileAsync(mount.Id, "same.txt", content);
        var node = server.Find(mount.Id, "same.txt") ?? throw new InvalidOperationException();
        var other = server.CreateClient(DeviceId.New());
        var theirs = await new FastCdcChunker().ChunkAsync(new MemoryStream(TestDevice.Random(4000, seed: 6)), CancellationToken.None);
        await other.RequestLeaseAsync(node.Id, CancellationToken.None);
        await other.DeclareIntentAsync(
            node.Id, new DeclareIntentRequest(UploadSessionId.New(), 1, theirs.Hash, theirs.Size, ToRefs(theirs)), CancellationToken.None);

        // The folder already holds the server's bytes when it is attached: they are adopted instead of downloaded.
        await using var device = await TestDevice.StartAsync(server, "b");
        device.Write("same.txt", content);
        await device.AttachAsync(mount);

        await device.EventuallyStateAsync("same.txt", "placeholder");
        Assert.Equal(other.Device, server.LeaseHolder(mount.Id, "same.txt"));
    }
}
