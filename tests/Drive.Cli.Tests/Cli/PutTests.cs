using Drive.Cli.Tests.Support;
using Drive.Contracts;
using Drive.Contracts.Errors;
using Drive.Sync.Chunking;

namespace Drive.Cli.Tests.Cli;

public sealed class PutTests
{
    private static async Task<string> WriteFileAsync(TempDirectory dir, string name, int size, int seed = 1)
    {
        var bytes = new byte[size];
        new Random(seed).NextBytes(bytes);
        var path = dir.Combine(name);
        await File.WriteAllBytesAsync(path, bytes);
        return path;
    }

    [Fact]
    public async Task Put_creates_the_node_takes_the_lease_uploads_everything_and_releases()
    {
        using var cli = new CliHarness();
        using var dir = new TempDirectory();
        var mount = cli.Api.AddMount("work");
        var file = await WriteFileAsync(dir, "big.bin", 3_000_000);

        var code = await cli.RunAsync("put", file, "work:/big.bin");

        Assert.Equal(0, code);
        var node = Assert.Single(cli.Api.Nodes.Values, n => n.Name == "big.bin");
        Assert.Equal(3_000_000, node.Version?.Size);
        Assert.Equal(1, node.Version?.Number);
        Assert.Empty(cli.Api.HeldLeases);
        string[] steps = ["CreateNodeAsync:big.bin", "RequestLeaseAsync", "DeclareIntentAsync", "UploadChunksAsync", "CommitUploadAsync", "ReleaseLeaseAsync"];
        Assert.Equal(steps, cli.Api.Calls.Where(c => steps.Contains(c)).Distinct());
        Assert.Contains("sent 2.9 MiB of 2.9 MiB (100%)", cli.Console.StdOut);
        Assert.Contains(mount.Name, cli.Console.StdOut);
    }

    [Fact]
    public async Task Putting_a_file_again_with_the_same_content_sends_nothing_and_takes_no_lease()
    {
        using var cli = new CliHarness();
        using var dir = new TempDirectory();
        cli.Api.AddMount("work");
        var file = await WriteFileAsync(dir, "a.bin", 500_000);
        await cli.RunAsync("put", file, "work:/a.bin");
        cli.Api.Calls.Clear();

        Assert.Equal(0, await cli.RunAsync("put", file, "work:/a.bin"));

        Assert.DoesNotContain("RequestLeaseAsync", cli.Api.Calls);
        Assert.DoesNotContain("UploadChunksAsync", cli.Api.Calls);
        Assert.Contains("nothing sent", cli.Console.StdOut);
    }

    [Fact]
    public async Task A_changed_file_uploads_only_the_chunks_the_server_lacks()
    {
        using var cli = new CliHarness();
        using var dir = new TempDirectory();
        cli.Api.AddMount("work");
        var original = await WriteFileAsync(dir, "v1.bin", 8_000_000);
        await cli.RunAsync("put", original, "work:/data.bin");
        var firstCount = cli.Api.UploadedPayloadSizes.Count;

        // Same bytes with the last few overwritten: the early chunks keep their hashes.
        var bytes = await File.ReadAllBytesAsync(original);
        new Random(99).NextBytes(bytes.AsSpan(bytes.Length - 100));
        var edited = dir.Combine("v2.bin");
        await File.WriteAllBytesAsync(edited, bytes);
        cli.Api.UploadedPayloadSizes.Clear();
        cli.Api.Calls.Clear();

        Assert.Equal(0, await cli.RunAsync("put", edited, "work:/data.bin"));

        var sent = cli.Api.UploadedPayloadSizes.Values.Sum(v => (long)v);
        Assert.InRange(sent, 1, 4_200_000);
        Assert.True(cli.Api.UploadedPayloadSizes.Count < firstCount);
        Assert.Equal(2, cli.Api.Nodes.Values.Single(n => n.Name == "data.bin").Version?.Number);
        Assert.DoesNotContain("CreateNodeAsync:data.bin", cli.Api.Calls);
    }

    [Fact]
    public async Task Small_chunks_share_a_request_up_to_the_pack_limit()
    {
        using var cli = new CliHarness();
        using var dir = new TempDirectory();
        cli.Api.AddMount("work");
        var file = await WriteFileAsync(dir, "twenty.bin", 20_000_000);

        Assert.Equal(0, await cli.RunAsync("put", file, "work:/twenty.bin"));

        Assert.True(cli.Api.PackCounts.Count >= 3, "20 MB needs more than one 8 MB request.");
        Assert.True(cli.Api.PackCounts.Count < cli.Api.StoredChunks.Count, "Chunks are packed, not sent one per request.");
    }

    [Fact]
    public async Task An_empty_file_uploads_with_no_chunks()
    {
        using var cli = new CliHarness();
        using var dir = new TempDirectory();
        cli.Api.AddMount("work");
        var file = dir.Combine("empty");
        await File.WriteAllBytesAsync(file, []);

        Assert.Equal(0, await cli.RunAsync("put", file, "work:/empty"));

        Assert.DoesNotContain("UploadChunksAsync", cli.Api.Calls);
        Assert.Equal(0, cli.Api.Nodes.Values.Single(n => n.Name == "empty").Version?.Size);
    }

    [Fact]
    public async Task A_failed_commit_aborts_the_upload_and_still_releases_the_lease()
    {
        using var cli = new CliHarness();
        using var dir = new TempDirectory();
        cli.Api.AddMount("work");
        cli.Api.FailCommit = true;
        var file = await WriteFileAsync(dir, "a.bin", 100_000);

        var code = await cli.RunAsync("put", file, "work:/a.bin");

        Assert.Equal(ExitCodes.Failure, code);
        Assert.Contains(ErrorCodes.VersionConflict, cli.Console.StdErr);
        Assert.Single(cli.Api.Aborted);
        Assert.Empty(cli.Api.HeldLeases);
    }

    [Fact]
    public async Task Put_refuses_a_missing_local_file_a_folder_target_and_a_missing_parent()
    {
        using var cli = new CliHarness();
        using var dir = new TempDirectory();
        var mount = cli.Api.AddMount("work");
        cli.Api.AddFolder(mount, cli.Api.Root(mount), "docs");
        var file = await WriteFileAsync(dir, "a.bin", 10);

        Assert.Equal(ExitCodes.Failure, await cli.RunAsync("put", dir.Combine("nope"), "work:/a.bin"));
        Assert.Equal(ExitCodes.Failure, await cli.RunAsync("put", file, "work:/docs"));
        Assert.Equal(ExitCodes.Failure, await cli.RunAsync("put", file, "work:/missing/a.bin"));
        Assert.Equal(ExitCodes.Usage, await cli.RunAsync("put", file, "work"));
        Assert.DoesNotContain("RequestLeaseAsync", cli.Api.Calls);
    }

    [Fact]
    public async Task Put_json_reports_bytes_sent_against_size()
    {
        using var cli = new CliHarness();
        using var dir = new TempDirectory();
        cli.Api.AddMount("work");
        var file = await WriteFileAsync(dir, "a.bin", 1000);

        Assert.Equal(0, await cli.RunAsync("put", file, "work:/a.bin", "--json"));

        Assert.Contains("\"size\": 1000", cli.Console.StdOut);
        Assert.Contains("\"bytesSent\": 1000", cli.Console.StdOut);
    }

    [Fact]
    public async Task The_chunker_used_by_put_is_the_engines()
    {
        var bytes = new byte[2_500_000];
        new Random(5).NextBytes(bytes);
        var chunks = await new FastCdcChunker().ChunkAsync(new MemoryStream(bytes), CancellationToken.None);

        Assert.Equal(ContentHash.Compute(bytes), chunks.Hash);
    }

    [Fact]
    public async Task Cat_round_trips_a_file_to_stdout_byte_for_byte()
    {
        using var cli = new CliHarness();
        using var dir = new TempDirectory();
        cli.Api.AddMount("work");
        var file = await WriteFileAsync(dir, "a.bin", 5_000_000, seed: 7);
        await cli.RunAsync("put", file, "work:/a.bin");

        Assert.Equal(0, await cli.RunAsync("cat", "work:/a.bin"));

        Assert.Equal(await File.ReadAllBytesAsync(file), cli.Console.RawOut.ToArray());
        Assert.Empty(Directory.GetFiles(Path.Combine(cli.Paths.StateDirectory, "tmp")));
    }

    [Fact]
    public async Task Cat_with_output_writes_the_file_and_replaces_an_existing_one()
    {
        using var cli = new CliHarness();
        using var dir = new TempDirectory();
        cli.Api.AddMount("work");
        var file = await WriteFileAsync(dir, "a.bin", 700_000, seed: 3);
        await cli.RunAsync("put", file, "work:/a.bin");
        var target = dir.Combine("out", "copy.bin");
        Directory.CreateDirectory(dir.Combine("out"));
        await File.WriteAllTextAsync(target, "old");

        Assert.Equal(0, await cli.RunAsync("cat", "work:/a.bin", "-o", target));

        Assert.Equal(await File.ReadAllBytesAsync(file), await File.ReadAllBytesAsync(target));
        Assert.Single(Directory.GetFiles(dir.Combine("out")));
        Assert.Empty(cli.Console.RawOut.ToArray());
    }

    [Fact]
    public async Task Cat_rejects_a_corrupted_chunk_and_leaves_no_output_or_temp_file()
    {
        using var cli = new CliHarness();
        using var dir = new TempDirectory();
        cli.Api.AddMount("work");
        var file = await WriteFileAsync(dir, "a.bin", 300_000);
        await cli.RunAsync("put", file, "work:/a.bin");
        cli.Api.CorruptChunk = (_, bytes) =>
        {
            var bad = bytes.ToArray();
            bad[0] ^= 0xFF;
            return bad;
        };
        var target = dir.Combine("copy.bin");

        var code = await cli.RunAsync("cat", "work:/a.bin", "-o", target);

        Assert.Equal(ExitCodes.Failure, code);
        Assert.Contains("failed verification", cli.Console.StdErr);
        Assert.False(File.Exists(target));
        Assert.DoesNotContain(Directory.GetFiles(dir.Root), f => Path.GetFileName(f).StartsWith(".drive-cat-", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Cat_refuses_a_folder_a_missing_path_and_a_file_without_content()
    {
        using var cli = new CliHarness();
        var mount = cli.Api.AddMount("work");
        cli.Api.AddFolder(mount, cli.Api.Root(mount), "docs");
        await cli.Api.CreateNodeAsync(mount.Id, new Drive.Contracts.Nodes.CreateNodeRequest(NodeId.New(), mount.RootNodeId, "empty-new", Drive.Contracts.Nodes.NodeKind.File), CancellationToken.None);

        Assert.Equal(ExitCodes.Failure, await cli.RunAsync("cat", "work:/docs"));
        Assert.Equal(ExitCodes.Failure, await cli.RunAsync("cat", "work:/nope"));
        Assert.Equal(ExitCodes.Failure, await cli.RunAsync("cat", "work:/empty-new"));
        Assert.Empty(cli.Console.RawOut.ToArray());
    }
}
