using Drive.Contracts;
using Drive.EndToEnd.Tests.Harness;
using Xunit.Abstractions;

namespace Drive.EndToEnd.Tests;

/// <summary>What crosses the wire: only the chunks that changed, and few requests for many small files.</summary>
[Collection(E2ECollection.Name)]
[Trait("Category", "Slow")]
public sealed class DeltaAndBatchTests(E2EHost host, ITestOutputHelper output)
{
    private const int Mib = 1024 * 1024;

    [Fact]
    public async Task Changing_a_few_bytes_of_a_100_MB_file_uploads_a_small_fraction_and_an_identical_file_uploads_nothing()
    {
        await using var s = await Scenario.StartAsync(host);
        var content = Machine.Random(100 * Mib);

        s.A.Write("big.bin", content);
        await Waiting.UntilAsync(async () => await s.VersionOfAsync("big.bin") == 1, "version 1 on the server", 240, s.A.Context);
        var first = s.A.Handler.Bytes(r => r.IsChunkUpload);
        output.WriteLine($"first upload sent {first:N0} bytes in {s.A.Handler.Count(r => r.IsChunkUpload)} requests");
        Assert.InRange(first, 100L * Mib, 101L * Mib);

        // Sixteen bytes in the middle change. Content-defined chunking confines that to the chunk(s) around it.
        for (var i = 0; i < 16; i++)
        {
            content[50 * Mib + i] ^= 0xFF;
        }

        s.A.Write("big.bin", content);
        await Waiting.UntilAsync(async () => await s.VersionOfAsync("big.bin") == 2, "version 2 on the server", 240, s.A.Context);
        var delta = s.A.Handler.Bytes(r => r.IsChunkUpload) - first;
        output.WriteLine($"second upload sent {delta:N0} bytes");

        // A chunk is at most 4 MiB, so an edit that straddles a boundary costs two: well under 10% of the file.
        Assert.InRange(delta, 1, 10 * Mib);

        var before = s.A.Handler.Count(r => r.IsChunkUpload);
        var bytesBefore = s.A.Handler.Bytes(r => r.IsChunkUpload);
        s.A.Write("copy.bin", content);
        await Waiting.UntilAsync(async () => await s.VersionOfAsync("copy.bin") == 1, "the copy on the server", 240, s.A.Context);

        Assert.Equal(before, s.A.Handler.Count(r => r.IsChunkUpload));
        Assert.Equal(bytesBefore, s.A.Handler.Bytes(r => r.IsChunkUpload));
        Assert.Equal(await s.ServerContentAsync("big.bin"), await s.ServerContentAsync("copy.bin"));
    }

    private const int Files = 2000;

    private async Task<(Scenario Scenario, int Leases, int Intents, int ChunkPuts, int Commits, int Total)> CreateManyAsync()
    {
        var s = await Scenario.StartAsync(host, tweak: o => o.TransferConcurrency = 16);
        for (var i = 0; i < Files; i++)
        {
            s.A.Write($"small/d{i % 20}/f{i}.txt", Machine.Random(1024));
        }

        var mount = s.Mount.Id.Value;
        int OnServer() => host.Api.WithDb(db => db.Nodes.Count(n => n.MountId == mount && n.Kind == Drive.Contracts.Nodes.NodeKind.File && n.CurrentVersionNumber == 1));
        var clock = System.Diagnostics.Stopwatch.StartNew();
        await Waiting.UntilAsync(() => OnServer() == Files, "all files on the server", 300, () => $"{OnServer()} of {Files} committed. {s.A.Context()}");
        output.WriteLine($"on the server after {clock.Elapsed.TotalSeconds:0}s");
        await Waiting.UntilAsync(
            () => s.B.Status().FileStates.GetValueOrDefault("placeholder") == Files,
            "2000 placeholders on b",
            300,
            () => s.B.Context() + " " + string.Join(", ", s.B.Status().FileStates.ToArray()));
        output.WriteLine($"placeholders on b after {clock.Elapsed.TotalSeconds:0}s");

        var h = s.A.Handler;
        var counts = (s, h.Count(r => r.IsLease), h.Count(r => r.IsIntent), h.Count(r => r.IsChunkUpload), h.Count(r => r.IsCommit), h.Count(r => !r.IsFeed));
        foreach (var group in h.Records.Where(r => !r.IsFeed).GroupBy(r => r.Method + " " + System.Text.RegularExpressions.Regex.Replace(r.Path, "[0-9a-f]{8}-[0-9a-f-]{27}|[0-9a-f]{64}", "{id}")))
        {
            var times = group.Select(r => r.Seconds).Order().ToList();
            output.WriteLine($"  {group.Key}: {times.Count} calls, median {times[times.Count / 2]:0.00}s, max {times[^1]:0.00}s, total {times.Sum():0.0}s, statuses {string.Join(",", group.Select(r => r.Status).Distinct())}");
        }

        output.WriteLine($"{Files} files: {counts.Item2} lease calls, {counts.Item3} intents, {counts.Item4} chunk uploads, {counts.Item5} commits, {counts.Item6} non-feed requests");
        return counts;
    }

    [Fact]
    public async Task Two_thousand_small_files_arrive_as_placeholders_in_a_bounded_number_of_requests()
    {
        var (s, leases, intents, chunkPuts, commits, total) = await CreateManyAsync();
        await using var scenario = s;

        // Intents and commits travel in batches now, so they are counted in calls; every file is still its own upload
        // session (CreateManyAsync checks on the server that all 2,000 committed).
        var batchIntents = s.A.Handler.Count(r => r.IsIntentBatch);
        var batchCommits = s.A.Handler.Count(r => r.IsCommitBatch);
        Assert.True(intents + batchIntents <= Files / 10, $"{intents + batchIntents} intent calls for {Files} files");
        Assert.True(commits + batchCommits <= Files / 10, $"{commits + batchCommits} commit calls for {Files} files");
        Assert.True(chunkPuts <= Files, $"{chunkPuts} chunk uploads for {Files} files");
        Assert.True(total <= Files * 6, $"{total} requests for {Files} files (about {total / (double)Files:0.0} each)");
        Assert.True(leases <= Files * 2, $"{leases} lease calls for {Files} files");
        Assert.Equal(Files, s.B.Status().FileStates.GetValueOrDefault("placeholder"));
        Assert.Equal(0, s.B.Handler.Count(r => r.IsChunkDownload));
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task Two_thousand_small_files_upload_in_far_fewer_requests_than_files()
    {
        var (s, leases, _, chunkPuts, _, total) = await CreateManyAsync();
        await using var scenario = s;

        Assert.True(leases <= Files / 10, $"{leases} lease calls for {Files} files");
        Assert.True(chunkPuts <= Files / 10, $"{chunkPuts} chunk uploads for {Files} files");
        Assert.True(total <= Files / 2, $"{total} requests for {Files} files");
    }
}
