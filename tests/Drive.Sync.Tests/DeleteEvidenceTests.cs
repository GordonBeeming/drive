using Drive.Contracts;
using Drive.Contracts.Nodes;
using Drive.Contracts.Sync;
using Drive.Sync.Chunking;
using Drive.Sync.Tests.Fakes;

namespace Drive.Sync.Tests;

/// <summary>A local delete reaches the server only for what this device saw.</summary>
public sealed class DeleteEvidenceTests
{
    private static ChunkRef[] ToRefs(FileChunks chunks) =>
        chunks.Chunks.Select(c => new ChunkRef(c.Hash, c.Length)).ToArray();

    /// <summary>Holds the device's feed, so it hears nothing of what another device does, until the delete has been sent.</summary>
    private static async Task HoldFeedUntilDeleteSentAsync(FakeDriveServer server, TestDevice device, TaskCompletionSource deleteSent)
    {
        var held = 0;
        server.Hook = async (who, call, ct) =>
        {
            if (who == device.Id && call == "DeleteNodeAsync")
            {
                deleteSent.TrySetResult();
            }
            else if (who == device.Id && call == "GetChangesAsync")
            {
                Interlocked.Increment(ref held);
                await deleteSent.Task.WaitAsync(ct);
            }
        };

        // A poll already in flight would still hear of the next change; only once one is held is the feed behind.
        await TestDevice.EventuallyAsync(() => Volatile.Read(ref held) > 0, "the device's feed to be held");
    }

    private static long VersionOn(TestDevice device, string rel)
    {
        try
        {
            return device.Daemon.GetStatus(null, device.PathOf(rel)).Path?.Version ?? 0;
        }
        catch (Drive.Sync.Engine.SyncRequestException)
        {
            return 0;
        }
    }

    [Fact]
    public async Task Deleting_a_folder_never_deletes_a_file_another_device_added_that_this_device_never_saw()
    {
        var server = new FakeDriveServer();
        var mount = server.CreateMount("evidence");
        await server.SeedFileAsync(mount.Id, "d/seen.txt", TestDevice.Random(300, seed: 1));
        await server.SeedFileAsync(mount.Id, "keep.txt", TestDevice.Random(300, seed: 2));
        await using var a = await TestDevice.StartAsync(server, "a");
        await a.AttachAsync(mount);
        Assert.Equal("placeholder", a.StateOf("d/seen.txt"));
        var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await HoldFeedUntilDeleteSentAsync(server, a, sent);
        await server.SeedFileAsync(mount.Id, "d/unseen.txt", TestDevice.Random(300, seed: 3));

        Directory.Delete(a.PathOf("d"), recursive: true);

        await sent.Task.WaitAsync(TimeSpan.FromSeconds(30));
        server.Hook = null;
        await a.EventuallyStateAsync("d/unseen.txt", "placeholder");
        Assert.NotNull(server.Find(mount.Id, "d/unseen.txt"));
        Assert.NotNull(server.Find(mount.Id, "d/seen.txt"));
        Assert.NotNull(server.Find(mount.Id, "keep.txt"));
    }

    [Fact]
    public async Task Deleting_a_file_never_deletes_a_version_this_device_never_saw()
    {
        var server = new FakeDriveServer();
        var mount = server.CreateMount("evidence");
        await server.SeedFileAsync(mount.Id, "f.txt", TestDevice.Random(300, seed: 4));
        await server.SeedFileAsync(mount.Id, "keep.txt", TestDevice.Random(300, seed: 5));
        await using var a = await TestDevice.StartAsync(server, "a");
        await a.AttachAsync(mount);
        var node = server.Find(mount.Id, "f.txt") ?? throw new InvalidOperationException();
        var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await HoldFeedUntilDeleteSentAsync(server, a, sent);

        // Another device commits version 2 while this one's feed is behind.
        var other = server.CreateClient(DeviceId.New());
        var theirs = TestDevice.Random(400, seed: 6);
        var chunks = await new FastCdcChunker().ChunkAsync(new MemoryStream(theirs), CancellationToken.None);
        var session = UploadSessionId.New();
        await other.RequestLeaseAsync(node.Id, CancellationToken.None);
        await other.DeclareIntentAsync(node.Id, new DeclareIntentRequest(session, 1, chunks.Hash, chunks.Size, ToRefs(chunks)), CancellationToken.None);
        using (var pack = new MemoryStream())
        {
            var writer = new ChunkPackWriter();
            foreach (var c in chunks.Chunks)
            {
                writer.TryAdd(c.Hash, theirs.AsMemory((int)c.Offset, c.Length));
            }

            await writer.WriteToAsync(pack, CancellationToken.None);
            pack.Position = 0;
            await other.UploadChunksAsync(session, pack, CancellationToken.None);
        }

        await other.CommitUploadAsync(session, CancellationToken.None);

        File.Delete(a.PathOf("f.txt"));

        await sent.Task.WaitAsync(TimeSpan.FromSeconds(30));
        server.Hook = null;
        await TestDevice.EventuallyAsync(
            () => VersionOn(a, "f.txt") == 2, "the newer version to come back as a placeholder");
        Assert.Equal(2, server.Find(mount.Id, "f.txt")?.Version?.Number);
        Assert.Equal(theirs, server.ReadFile(mount.Id, "f.txt"));
    }
}
