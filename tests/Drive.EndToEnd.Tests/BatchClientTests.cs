using Drive.Api.Tests.Infrastructure;
using Drive.Contracts;
using Drive.Contracts.Nodes;
using Drive.Contracts.Sync;
using Drive.EndToEnd.Tests.Harness;

namespace Drive.EndToEnd.Tests;

/// <summary>The real <c>DriveApiClient</c> against the real API on the four batch routes.</summary>
[Collection(E2ECollection.Name)]
public sealed class BatchClientTests(E2EHost host)
{
    [Fact]
    public async Task A_hundred_new_files_go_up_in_four_calls_and_a_repeat_is_harmless()
    {
        var alice = await TestUser.CreateAsync(host.Api, "alice");
        var mount = await alice.CreateMountAsync("batch");
        await using var machine = new Machine(host, alice, "client");
        await machine.StartAsync();
        var api = machine.Client;

        var folder = NodeId.New();
        var folders = await api.CreateNodesAsync(
            mount.Id, new BatchCreateNodesRequest([new CreateNodeRequest(folder, mount.RootNodeId, "files", NodeKind.Folder)]), default);
        Assert.Null(folders.Items[0].ErrorCode);

        var files = Enumerable.Range(0, 100).Select(i =>
        {
            var content = Machine.Random(600);
            var chunk = new ChunkRef(ContentHash.Compute(content), content.Length);
            var item = new BatchIntentItem(
                UploadSessionId.New(), NodeId.New(), new NewFile(folder, $"f{i}.txt"), 0, chunk.Hash, content.Length, [chunk]);
            return (Item: item, Chunk: chunk, Content: content);
        }).ToList();

        var declared = await api.DeclareIntentsAsync(mount.Id, new BatchDeclareIntentsRequest(files.Select(f => f.Item).ToList()), default);
        Assert.All(declared.Items, i => Assert.Null(i.ErrorCode));
        Assert.Equal(100, declared.MissingChunks.Count);

        var writer = new ChunkPackWriter();
        foreach (var f in files)
        {
            Assert.True(writer.TryAdd(f.Chunk.Hash, f.Content));
        }

        await using var pack = new MemoryStream(await writer.ToArrayAsync());
        var sent = await api.UploadMountChunksAsync(mount.Id, pack, default);
        Assert.Equal(100, sent.Stored.Count);

        var request = new BatchCommitRequest(files.Select(f => f.Item.UploadSessionId).ToList(), ReleaseLeases: true);
        var committed = await api.CommitUploadsAsync(mount.Id, request, default);
        Assert.All(committed.Items, i => Assert.Null(i.ErrorCode));
        var again = await api.CommitUploadsAsync(mount.Id, request, default);
        Assert.Equal(committed.Items.Select(i => i.Result!.Version.Id), again.Items.Select(i => i.Result!.Version.Id));

        var h = machine.Handler;
        Assert.Equal(0, h.Count(r => r.IsLease));
        Assert.Equal(0, h.Count(r => r.IsIntent));
        Assert.Equal(1, h.Count(r => r.IsChunkUpload || r.Path.EndsWith("/chunks", StringComparison.Ordinal) && r.Method == "PUT"));
        Assert.True(h.Count(r => !r.IsFeed && r.Path.Contains("/mounts/", StringComparison.Ordinal)) <= 7);

        var listed = await api.ListChildrenAsync(folder, null, null, default);
        Assert.Equal(100, listed.Items.Count);
        Assert.All(listed.Items, n => Assert.Equal(1, n.Version!.Number));
        Assert.Equal(0, host.Api.WithDb(db => db.Leases.Count(l => l.MountId == mount.Id.Value)));
    }
}
