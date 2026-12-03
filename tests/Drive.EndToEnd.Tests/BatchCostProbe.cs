using System.Diagnostics;
using Drive.Api.Tests.Infrastructure;
using Drive.Contracts;
using Drive.Contracts.Nodes;
using Drive.Contracts.Sync;
using Drive.EndToEnd.Tests.Harness;
using Microsoft.EntityFrameworkCore;
using Xunit.Abstractions;

namespace Drive.EndToEnd.Tests;

/// <summary>
/// Measures what one batch call costs the real API and SQL Server: time, SQL statements, and how both grow with the
/// number of items in the batch and with the number of nodes the mount already holds. It is a probe, not a pass/fail
/// check, so it only runs when DRIVE_E2E_PROBE=1.
/// </summary>
[Collection(E2ECollection.Name)]
public sealed class BatchCostProbe(E2EHost host, ITestOutputHelper output)
{
    private static long Statements(E2EHost host) =>
        host.Api.WithDb(db => db.Database.SqlQueryRaw<long>("SELECT ISNULL(SUM(execution_count), 0) AS Value FROM sys.dm_exec_query_stats").AsEnumerable().First());

    [Fact]
    public async Task Cost_of_batches_by_size_and_by_mount_size()
    {
        if (Environment.GetEnvironmentVariable("DRIVE_E2E_PROBE") != "1")
        {
            return;
        }

        var alice = await TestUser.CreateAsync(host.Api, "probe");
        var mount = await alice.CreateMountAsync("probe");
        await using var machine = new Machine(host, alice, "client");
        await machine.StartAsync();
        var api = machine.Client;
        var folder = NodeId.New();
        await api.CreateNodesAsync(mount.Id, new BatchCreateNodesRequest([new CreateNodeRequest(folder, mount.RootNodeId, "p", NodeKind.Folder)]), default);

        async Task<(double Declare, double Pack, double Commit, long DeclareSql, long CommitSql)> OneBatchAsync(int n, int tag)
        {
            var files = Enumerable.Range(0, n).Select(i =>
            {
                var content = Machine.Random(700);
                var chunk = new ChunkRef(ContentHash.Compute(content), content.Length);
                return (Item: new BatchIntentItem(UploadSessionId.New(), NodeId.New(), new NewFile(folder, $"b{tag}-{i}.txt"), 0, chunk.Hash, content.Length, [chunk]),
                    Chunk: chunk, Content: content);
            }).ToList();

            var s0 = Statements(host);
            var t = Stopwatch.StartNew();
            var declared = await api.DeclareIntentsAsync(mount.Id, new BatchDeclareIntentsRequest(files.Select(f => f.Item).ToList()), default);
            var declare = t.Elapsed.TotalSeconds;
            var s1 = Statements(host);
            Assert.All(declared.Items, i => Assert.Null(i.ErrorCode));

            t.Restart();
            var writer = new ChunkPackWriter();
            var sentPacks = 0;
            foreach (var f in files)
            {
                if (!writer.TryAdd(f.Chunk.Hash, f.Content))
                {
                    await using var full = new MemoryStream(await writer.ToArrayAsync());
                    await api.UploadMountChunksAsync(mount.Id, full, default);
                    sentPacks++;
                    writer = new ChunkPackWriter();
                    Assert.True(writer.TryAdd(f.Chunk.Hash, f.Content));
                }
            }

            await using var rest = new MemoryStream(await writer.ToArrayAsync());
            await api.UploadMountChunksAsync(mount.Id, rest, default);
            var pack = t.Elapsed.TotalSeconds;

            t.Restart();
            var s2 = Statements(host);
            var committed = await api.CommitUploadsAsync(mount.Id, new BatchCommitRequest(files.Select(f => f.Item.UploadSessionId).ToList()), default);
            var commit = t.Elapsed.TotalSeconds;
            var s3 = Statements(host);
            Assert.All(committed.Items, i => Assert.Null(i.ErrorCode));
            return (declare, pack, commit, s1 - s0, s3 - s2);
        }

        var tag = 0;
        foreach (var n in new[] { 25, 50, 100, 200, 400 })
        {
            var r = await OneBatchAsync(n, tag++);
            output.WriteLine($"n={n,4}  declare {r.Declare,6:0.00}s ({r.DeclareSql} sql, {r.Declare * 1000 / n:0.0} ms/item)   pack {r.Pack,5:0.00}s   commit {r.Commit,6:0.00}s ({r.CommitSql} sql, {r.Commit * 1000 / n:0.0} ms/item)");
        }

        // The same batch size against a mount that has grown.
        for (var round = 0; round < 4; round++)
        {
            await OneBatchAsync(500 > 400 ? 400 : 400, tag++);
        }

        var nodes = host.Api.WithDb(db => db.Nodes.Count(n => n.MountId == mount.Id.Value));
        var last = await OneBatchAsync(100, tag++);
        output.WriteLine($"with {nodes} nodes in the mount, n= 100  declare {last.Declare:0.00}s ({last.DeclareSql} sql)   commit {last.Commit:0.00}s ({last.CommitSql} sql)");
    }
}
