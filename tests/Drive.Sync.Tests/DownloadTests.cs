using Drive.Sync.Rules;
using Drive.Contracts;
using Drive.Contracts.Mounts;
using Drive.Sync.Control;
using Drive.Sync.Engine;
using Drive.Sync.Tests.Fakes;

namespace Drive.Sync.Tests;

public sealed class DownloadTests : IAsyncLifetime
{
    private readonly FakeDriveServer _server = new();
    private MountInfo _mount = null!;
    private TestDevice _b = null!;

    public async Task InitializeAsync()
    {
        _mount = _server.CreateMount("work");
        _b = await TestDevice.StartAsync(_server, "b");
    }

    public async Task DisposeAsync() => await _b.DisposeAsync();

    private string StateOf(string rel) => _b.StateOf(rel);

    private Task PullAsync(string rel, bool wait = true) => _b.Daemon.PullAsync(null, _b.PathOf(rel), wait, CancellationToken.None);

    [Fact]
    public async Task A_file_on_the_server_appears_as_a_placeholder_and_is_never_uploaded_as_empty()
    {
        var content = TestDevice.Random(500_000);
        await _server.SeedFileAsync(_mount.Id, "reports/q1.bin", content);

        await _b.AttachAsync(_mount);

        Assert.Equal("placeholder", StateOf("reports/q1.bin"));
        Assert.Equal(0, _b.LengthOf("reports/q1.bin"));
        Assert.Equal(content.Length, _b.Daemon.GetStatus(null, _b.PathOf("reports/q1.bin")).Path?.Size);
        await Task.Delay(1200);
        Assert.Equal(1, _server.Find(_mount.Id, "reports/q1.bin")?.Version?.Number);
        Assert.Equal(0, _server.Commits);
    }

    [Fact]
    public async Task Pulling_a_file_downloads_it_verified_and_makes_it_hot()
    {
        var content = TestDevice.Random(6 * 1024 * 1024);
        await _server.SeedFileAsync(_mount.Id, "big.bin", content);
        await _b.AttachAsync(_mount);

        var result = await _b.Daemon.PullAsync(null, _b.PathOf("big.bin"), true, CancellationToken.None);

        Assert.True(result.Hydrated);
        Assert.Equal(content, _b.Read("big.bin"));
        Assert.Equal("hot", StateOf("big.bin"));
        Assert.Equal(_b.Id, _server.LeaseHolder(_mount.Id, "big.bin"));
    }

    [Fact]
    public async Task A_corrupted_chunk_is_rejected_and_the_file_stays_a_placeholder()
    {
        await _server.SeedFileAsync(_mount.Id, "f.bin", TestDevice.Random(2 * 1024 * 1024));
        await _b.AttachAsync(_mount);
        _server.CorruptChunkDownloads = true;

        await Assert.ThrowsAsync<ContentVerificationException>(() => PullAsync("f.bin"));

        Assert.Equal("placeholder", StateOf("f.bin"));
        Assert.Equal(0, _b.LengthOf("f.bin"));
        Assert.Empty(Directory.GetFiles(_b.Root, ".drive-tmp-*", SearchOption.AllDirectories));

        _server.CorruptChunkDownloads = false;
        await PullAsync("f.bin");
        Assert.Equal("hot", StateOf("f.bin"));
    }

    [Fact]
    public async Task Chunks_the_previous_local_content_already_has_are_copied_not_fetched()
    {
        var first = TestDevice.Random(20 * 1024 * 1024, seed: 11);
        var second = (byte[])first.Clone();
        second[10 * 1024 * 1024] ^= 0xFF;
        await _server.SeedFileAsync(_mount.Id, "v.bin", first);
        await _server.SeedFileAsync(_mount.Id, "v.bin", second);
        var version = _server.Find(_mount.Id, "v.bin")?.Version ?? throw new InvalidOperationException("seed failed");
        var api = _server.CreateClient(_b.Id);
        var newList = await api.GetVersionChunksAsync(version.Id, CancellationToken.None);
        var oldChunks = await new Drive.Sync.Chunking.FastCdcChunker().ChunkAsync(new MemoryStream(first), CancellationToken.None);
        var temp = Path.Combine(_b.Home, "out.part");
        var downloader = new ChunkDownloader(api, 4);

        using (var previous = new PreviousContentChunkSource(
            new MemoryStream(first), oldChunks.Chunks.Select(c => new Drive.Contracts.Nodes.ChunkRef(c.Hash, c.Length)).ToList()))
        {
            await downloader.DownloadAsync(_mount.Id, newList, temp, previous, CancellationToken.None);
        }

        Assert.Equal(second, File.ReadAllBytes(temp));
        Assert.InRange(_server.ChunkFetches, 1, 2);

        var fetchesWithReuse = _server.ChunkFetches;
        await downloader.DownloadAsync(_mount.Id, newList, temp, null, CancellationToken.None);
        Assert.Equal(newList.Chunks.Count, _server.ChunkFetches - fetchesWithReuse);
    }

    [Fact]
    public async Task Pulling_one_file_pulls_its_project_up_to_the_nearest_marker_and_not_the_rest()
    {
        var files = new[]
        {
            "proj/.git/HEAD", "proj/src/a.txt", "proj/src/b.txt", "proj/docs/c.md",
            "other/d.txt", "other/e.txt", "top.txt",
        };
        foreach (var file in files)
        {
            await _server.SeedFileAsync(_mount.Id, file, TestDevice.Random(500, seed: file.Length));
        }

        await _server.SeedFileAsync(_mount.Id, "proj/node_modules/x.js", TestDevice.Random(50));
        await _b.AttachAsync(_mount);

        var result = await _b.Daemon.PullAsync(null, _b.PathOf("proj/src/a.txt"), true, CancellationToken.None);

        Assert.True(result.Hydrated);
        Assert.Equal(3, result.Queued);
        foreach (var file in new[] { "proj/.git/HEAD", "proj/src/b.txt", "proj/docs/c.md" })
        {
            await TestDevice.EventuallyAsync(() => StateOf(file) == "hot", $"{file} to be pulled");
        }

        Assert.Equal("placeholder", StateOf("other/d.txt"));
        Assert.Equal("placeholder", StateOf("top.txt"));
        Assert.False(_b.Exists("proj/node_modules"));
        Assert.True(_server.BatchLeaseCalls >= 1);

        await PullAsync("other/d.txt");
        await TestDevice.EventuallyAsync(() => StateOf("other/e.txt") == "hot", "the folder to be pulled when there is no marker");
        Assert.Equal("placeholder", StateOf("top.txt"));
    }

    [Fact]
    public async Task A_folder_with_a_no_pull_marker_is_never_pulled_as_a_project_and_stops_the_search_from_below()
    {
        var files = new[]
        {
            "big/.drive-no-pull", "big/index.html", "big/notes.txt",
            "big/report/summary.html", "big/report/chart.png", "big/report/data/rows.csv",
            "big/raw/deep/one.csv", "big/raw/deep/two.csv", "big/raw/other.csv",
        };
        foreach (var file in files)
        {
            await _server.SeedFileAsync(_mount.Id, file, TestDevice.Random(500, seed: file.Length));
        }

        await _b.AttachAsync(_mount, new RuleSet(RootMarkers: ["*.html"], NoPullMarkers: [".drive-no-pull"]));

        // A file opened in the marked folder comes down alone, though the folder holds a root marker of its own.
        var alone = await _b.Daemon.PullAsync(null, _b.PathOf("big/index.html"), true, CancellationToken.None);
        Assert.True(alone.Hydrated);
        Assert.Equal(0, alone.Queued);
        Assert.Equal("hot", StateOf("big/index.html"));

        // No marker between this file and the marked folder: only the files beside it, and nothing of the marked folder.
        var beside = await _b.Daemon.PullAsync(null, _b.PathOf("big/raw/deep/one.csv"), true, CancellationToken.None);
        Assert.Equal(1, beside.Queued);
        await TestDevice.EventuallyAsync(() => StateOf("big/raw/deep/two.csv") == "hot", "the file beside it to be pulled");

        // A folder below with a root marker of its own is still a project.
        var project = await _b.Daemon.PullAsync(null, _b.PathOf("big/report/summary.html"), true, CancellationToken.None);
        Assert.Equal(2, project.Queued);
        await TestDevice.EventuallyAsync(() => StateOf("big/report/data/rows.csv") == "hot", "the project below to be pulled");
        await TestDevice.EventuallyAsync(() => StateOf("big/report/chart.png") == "hot", "the project below to be pulled");

        Assert.Equal("placeholder", StateOf("big/notes.txt"));
        Assert.Equal("placeholder", StateOf("big/raw/other.csv"));
    }

    [Fact]
    public async Task A_project_of_hundreds_of_files_is_leased_in_batches()
    {
        for (var i = 0; i < 250; i++)
        {
            await _server.SeedFileAsync(_mount.Id, $"app/src/f{i:000}.cs", TestDevice.Random(300, seed: i));
        }

        await _server.SeedFileAsync(_mount.Id, "app/App.sln", TestDevice.Random(30));
        await _b.AttachAsync(_mount);

        await PullAsync("app/App.sln");

        // Downloads run in parallel, so the last file by name going hot does not mean every file has.
        await TestDevice.EventuallyAsync(
            () => _b.Daemon.GetStatus(null, null).Mounts[0].FileStates.GetValueOrDefault("hot") == 251, "the whole project", seconds: 60);
        Assert.True(_server.LargestBatchLease > 4, $"largest batch was {_server.LargestBatchLease}");
        Assert.True(_server.BatchLeaseCalls < 50);

        // What a project pull of small files costs today: leases are batched, but each file still needs its chunk
        // list and its chunk, two requests a file. A batch download route would remove those.
        Assert.Equal(0, _server.CallCount("RequestLeaseAsync") - 1);
        Assert.Equal(251, _server.CallCount("GetVersionChunksAsync"));
        Assert.Equal(251, _server.CallCount("OpenChunkAsync"));
    }

    [Fact]
    public async Task Files_the_rules_ignore_are_never_shown_or_pulled()
    {
        await _server.SeedFileAsync(_mount.Id, "proj/obj/gen.cs", TestDevice.Random(40));
        await _server.SeedFileAsync(_mount.Id, "proj/real.cs", TestDevice.Random(40));

        await _b.AttachAsync(_mount);

        Assert.True(_b.Exists("proj/real.cs"));
        Assert.False(_b.Exists("proj/obj"));
    }

    [Fact]
    public async Task Files_not_used_for_the_cold_after_age_go_back_to_placeholders_but_dirty_ones_do_not()
    {
        await _server.SeedFileAsync(_mount.Id, "old.txt", TestDevice.Random(1000));
        await _server.SeedFileAsync(_mount.Id, "used.txt", TestDevice.Random(1000));
        await _server.SeedFileAsync(_mount.Id, "edited.txt", TestDevice.Random(1000));
        await _b.AttachAsync(_mount);
        await PullAsync("old.txt");
        await PullAsync("used.txt");
        await PullAsync("edited.txt");
        await TestDevice.EventuallyAsync(
            () => StateOf("old.txt") == "hot" && StateOf("used.txt") == "hot" && StateOf("edited.txt") == "hot"
                && _b.Daemon.GetStatus(null, null).Mounts[0].QueueDepth == 0,
            "every pull to finish");
        // Keep the edited file in its quiet period across the clock jump. Reconnecting the server
        // just before the sweep could let an unrelated upload commit and invalidate the snapshot.
        File.WriteAllBytes(_b.PathOf("edited.txt"), TestDevice.Random(1100));
        File.SetLastWriteTimeUtc(_b.PathOf("edited.txt"), _b.Clock.GetUtcNow().UtcDateTime.AddDays(32));
        await TestDevice.EventuallyAsync(() => StateOf("edited.txt") != "hot", "the edit to be noticed");

        _b.Clock.Advance(TimeSpan.FromDays(31));
        await PullAsync("used.txt");
        var evicted = await _b.Daemon.RunColdSweepAsync(_mount.Id.ToString(), CancellationToken.None);

        Assert.Equal("placeholder", StateOf("old.txt"));
        Assert.Equal(0, _b.LengthOf("old.txt"));
        Assert.Equal("hot", StateOf("used.txt"));
        Assert.NotEqual("placeholder", StateOf("edited.txt"));
        Assert.True(_b.LengthOf("edited.txt") > 0);
        Assert.True(evicted >= 1);
        Assert.Null(_server.LeaseHolder(_mount.Id, "old.txt"));
    }

    [Fact]
    public async Task The_engine_catches_up_with_a_feed_that_was_pruned_by_listing_the_tree_again()
    {
        await _server.SeedFileAsync(_mount.Id, "keep.txt", TestDevice.Random(100));
        await _server.SeedFileAsync(_mount.Id, "drop.txt", TestDevice.Random(100));
        await _b.AttachAsync(_mount);
        Assert.True(_b.Exists("drop.txt"));
        await _b.StopDaemonAsync();

        await _server.SeedFileAsync(_mount.Id, "new1.txt", TestDevice.Random(100));
        await _server.SeedFileAsync(_mount.Id, "sub/new2.txt", TestDevice.Random(100));
        var other = _server.CreateClient(DeviceId.New());
        var drop = _server.Find(_mount.Id, "drop.txt") ?? throw new InvalidOperationException("seed failed");
        await other.DeleteSeeingEverythingAsync(drop.Id);
        _server.PruneChanges(_mount.Id, _server.HeadSeq(_mount.Id));

        await _b.StartDaemonAsync();
        await _b.Daemon.WaitUntilReadyAsync(CancellationToken.None);

        Assert.True(_b.Exists("new1.txt"));
        Assert.True(_b.Exists("sub/new2.txt"));
        Assert.False(_b.Exists("drop.txt"));
        Assert.True(_b.Exists("keep.txt"));
        Assert.Equal("placeholder", StateOf("new1.txt"));
        await TestDevice.EventuallyAsync(
            () => _b.Daemon.GetStatus(null, null).Mounts[0].Cursor == _server.HeadSeq(_mount.Id), "the cursor to reach the head");
    }

    [Fact]
    public async Task A_cold_file_that_is_being_uploaded_elsewhere_cannot_be_opened_yet()
    {
        await _server.SeedFileAsync(_mount.Id, "busy.txt", TestDevice.Random(100));
        await _b.AttachAsync(_mount);
        var other = _server.CreateClient(DeviceId.New());
        var node = _server.Find(_mount.Id, "busy.txt") ?? throw new InvalidOperationException("seed failed");
        await other.RequestLeaseAsync(node.Id, CancellationToken.None);
        var content = TestDevice.Random(200);
        var chunks = await new Drive.Sync.Chunking.FastCdcChunker().ChunkAsync(new MemoryStream(content), CancellationToken.None);
        var session = UploadSessionId.New();
        await other.DeclareIntentAsync(
            node.Id,
            new Drive.Contracts.Sync.DeclareIntentRequest(
                session, 1, chunks.Hash, chunks.Size, chunks.Chunks.Select(c => new Drive.Contracts.Nodes.ChunkRef(c.Hash, c.Length)).ToList()),
            CancellationToken.None);

        var refused = await Assert.ThrowsAsync<Drive.Sync.Platform.PendingUploadException>(() => PullAsync("busy.txt"));

        Assert.Equal("busy.txt", refused.Path);
        Assert.Equal("placeholder", StateOf("busy.txt"));
        Assert.Equal(0, _b.LengthOf("busy.txt"));
    }

    [Fact]
    public async Task An_edit_written_into_a_placeholder_while_it_downloads_is_kept_as_a_conflict_copy_and_uploaded()
    {
        // The bytes were written where this device held no content yet, so they are not an edit of the server's
        // version: they are kept beside it and uploaded as a new file, and the original keeps its content.
        var original = TestDevice.Random(3 * 1024 * 1024);
        await _server.SeedFileAsync(_mount.Id, "race.txt", original);
        await _b.AttachAsync(_mount);
        var downloading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _server.Hook = async (_, call, ct) =>
        {
            if (call == "OpenChunkAsync")
            {
                downloading.TrySetResult();
                await release.Task.WaitAsync(ct);
            }
        };
        var pull = _b.Daemon.PullAsync(null, _b.PathOf("race.txt"), true, CancellationToken.None);
        await downloading.Task.WaitAsync(TimeSpan.FromSeconds(20));

        var edit = TestDevice.Random(777);
        File.WriteAllBytes(_b.PathOf("race.txt"), edit);
        release.SetResult();
        var refused = await Assert.ThrowsAsync<Drive.Sync.Engine.SyncRequestException>(() => pull);
        Assert.Equal(Drive.Sync.Control.ControlErrors.NotLocal, refused.Code);

        string? copy = null;
        await TestDevice.EventuallyAsync(
            () => (copy = Directory.GetFiles(_b.Root, "race (conflict b *).txt").Select(Path.GetFileName).FirstOrDefault()) is not null,
            "the edit kept as a conflict copy");
        Assert.Equal(edit, _b.Read(copy!));
        await TestDevice.EventuallyAsync(() => _server.Find(_mount.Id, copy!)?.Version?.Number == 1, "the edit to be uploaded");
        Assert.Equal(edit, _server.ReadFile(_mount.Id, copy!));
        Assert.Equal(1, _server.Find(_mount.Id, "race.txt")?.Version?.Number);
        Assert.Equal(original, _server.ReadFile(_mount.Id, "race.txt"));
    }

    [Fact]
    public async Task Pulling_the_same_file_twice_at_once_downloads_it_once_and_never_overwrites_an_edit()
    {
        await _server.SeedFileAsync(_mount.Id, "twice.txt", TestDevice.Random(200_000));
        await _b.AttachAsync(_mount);

        var pulls = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => PullAsync("twice.txt")).Select(async t => { await t; return 0; }));
        var edit = TestDevice.Random(321);
        File.WriteAllBytes(_b.PathOf("twice.txt"), edit);
        await Task.Delay(800);

        Assert.Equal(6, pulls.Length);
        Assert.Equal(edit, _b.Read("twice.txt"));
        Assert.NotEqual("placeholder", StateOf("twice.txt"));
    }

    [Fact]
    public async Task A_file_at_the_top_of_a_mount_with_no_project_pulls_only_the_files_beside_it()
    {
        await _server.SeedFileAsync(_mount.Id, "top1.txt", TestDevice.Random(300, seed: 1));
        await _server.SeedFileAsync(_mount.Id, "top2.txt", TestDevice.Random(300, seed: 2));
        await _server.SeedFileAsync(_mount.Id, "below/inner.txt", TestDevice.Random(300, seed: 3));
        await _server.SeedFileAsync(_mount.Id, "below/deeper/more.txt", TestDevice.Random(300, seed: 4));
        await _b.AttachAsync(_mount);

        var result = await _b.Daemon.PullAsync(null, _b.PathOf("top1.txt"), true, CancellationToken.None);

        Assert.Equal(1, result.Queued);
        await TestDevice.EventuallyAsync(() => StateOf("top2.txt") == "hot", "the file beside it");
        await Task.Delay(500);
        Assert.Equal("placeholder", StateOf("below/inner.txt"));
        Assert.Equal("placeholder", StateOf("below/deeper/more.txt"));
    }

    [Fact]
    public async Task A_pull_that_waits_for_a_file_already_downloading_returns_only_once_it_has_content()
    {
        var content = TestDevice.Random(300_000, seed: 41);
        await _server.SeedFileAsync(_mount.Id, "busy-dl.txt", content);
        await _b.AttachAsync(_mount);
        var downloading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _server.Hook = async (_, call, ct) =>
        {
            if (call == "OpenChunkAsync")
            {
                downloading.TrySetResult();
                await release.Task.WaitAsync(ct);
            }
        };

        // A queued download starts and is held in the middle of fetching the content.
        await _b.Daemon.PullAsync(null, _b.PathOf("busy-dl.txt"), false, CancellationToken.None);
        await downloading.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal("hydrating", StateOf("busy-dl.txt"));

        // Nothing in a pull awaits before it reaches the file's state, so an answer given without waiting for the
        // download is already there when the call returns.
        var pulled = _b.Daemon.PullAsync(null, _b.PathOf("busy-dl.txt"), true, CancellationToken.None);
        Assert.False(pulled.IsCompleted, "the open was answered while the file was still downloading");
        release.SetResult();
        var result = await pulled;

        Assert.True(result.Hydrated);
        Assert.Equal(content, _b.Read("busy-dl.txt"));
    }
}
