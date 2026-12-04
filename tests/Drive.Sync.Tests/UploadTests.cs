using Drive.Contracts;
using Drive.Contracts.Errors;
using Drive.Contracts.Mounts;
using Drive.Sync.Control;
using Drive.Sync.Tests.Fakes;

namespace Drive.Sync.Tests;

public sealed class UploadTests : IAsyncLifetime
{
    private readonly FakeDriveServer _server = new();
    private MountInfo _mount = null!;
    private TestDevice _a = null!;

    public async Task InitializeAsync()
    {
        _mount = _server.CreateMount("work");
        _a = await TestDevice.StartAsync(_server, "a");
        await _a.AttachAsync(_mount);
    }

    public async Task DisposeAsync() => await _a.DisposeAsync();

    private long VersionOf(string path) => _server.Find(_mount.Id, path)?.Version?.Number ?? 0;

    private string StateOf(string rel) => _a.StateOf(rel);

    [Fact]
    public async Task A_new_file_is_uploaded_as_version_one_and_becomes_hot()
    {
        var content = TestDevice.Random(300_000);

        _a.Write("docs/readme.txt", content);

        await TestDevice.EventuallyAsync(() => VersionOf("docs/readme.txt") == 1, "version 1 on the server", context: () => _a.Dump(_server, _mount.Id));
        Assert.Equal(content, _server.ReadFile(_mount.Id, "docs/readme.txt"));
        await TestDevice.EventuallyAsync(() => StateOf("docs/readme.txt") == "hot", "the file to be clean", context: () => _a.Dump(_server, _mount.Id));
        Assert.Equal(1, _server.Commits);
    }

    [Fact]
    public async Task An_empty_file_and_an_empty_folder_are_created()
    {
        _a.Write("empty.txt", []);
        Directory.CreateDirectory(_a.PathOf("lonely"));

        await TestDevice.EventuallyAsync(
            () => VersionOf("empty.txt") == 1 && _server.Find(_mount.Id, "lonely")?.Kind == Drive.Contracts.Nodes.NodeKind.Folder, "the empty file and folder", context: () => _a.Dump(_server, _mount.Id));
        Assert.Empty(_server.ReadFile(_mount.Id, "empty.txt") ?? [1]);
    }

    [Fact]
    public async Task Changing_a_few_bytes_in_the_middle_of_a_100_MB_file_sends_a_small_fraction()
    {
        var content = TestDevice.Random(100 * 1024 * 1024);
        _a.Write("big/data.bin", content);
        await TestDevice.EventuallyAsync(() => VersionOf("big/data.bin") == 1, "the first upload", seconds: 180);
        var firstUpload = _server.ChunkBytesReceived;
        Assert.Equal(content.Length, firstUpload);

        await TestDevice.EventuallyAsync(() => StateOf("big/data.bin") == "hot", "the file to be clean", seconds: 60);
        using (var stream = new FileStream(_a.PathOf("big/data.bin"), FileMode.Open, FileAccess.Write, FileShare.ReadWrite))
        {
            stream.Seek(50 * 1024 * 1024, SeekOrigin.Begin);
            stream.Write("changed in the middle"u8);
        }

        await TestDevice.EventuallyAsync(() => VersionOf("big/data.bin") == 2, "the second version", seconds: 180);
        var delta = _server.ChunkBytesReceived - firstUpload;
        Assert.InRange(delta, 1, 10 * 1024 * 1024);
        Assert.True(delta * 10 < content.Length, $"sent {delta} bytes for a 21 byte edit in a {content.Length} byte file");
        var onServer = _server.ReadFile(_mount.Id, "big/data.bin");
        Assert.NotNull(onServer);
        Assert.True(onServer.AsSpan(50 * 1024 * 1024, 21).SequenceEqual("changed in the middle"u8));
    }

    [Fact]
    public async Task Adding_an_identical_file_uploads_no_chunk_bytes()
    {
        var content = TestDevice.Random(3 * 1024 * 1024);
        _a.Write("one.bin", content);
        await TestDevice.EventuallyAsync(() => VersionOf("one.bin") == 1, "the first file", context: () => _a.Dump(_server, _mount.Id));
        var before = _server.ChunkBytesReceived;

        _a.Write("copy/two.bin", content);

        await TestDevice.EventuallyAsync(() => VersionOf("copy/two.bin") == 1, "the identical file", context: () => _a.Dump(_server, _mount.Id));
        Assert.Equal(before, _server.ChunkBytesReceived);
        Assert.Equal(content, _server.ReadFile(_mount.Id, "copy/two.bin"));
    }

    [Fact]
    public async Task Many_chunks_travel_in_few_requests_each_under_the_request_limit()
    {
        var content = TestDevice.Random(20 * 1024 * 1024);

        _a.Write("packed.bin", content);

        await TestDevice.EventuallyAsync(() => VersionOf("packed.bin") == 1, "the upload", seconds: 60);
        Assert.InRange(_server.ChunkUploadRequests, 1, 4);
        Assert.True(_server.LargestChunkRequestBytes <= DriveLimits.RequestMaxBytes);
    }

    [Fact]
    public async Task Saving_by_writing_a_temp_file_and_renaming_over_the_original_uploads_a_new_version()
    {
        _a.Write("doc.txt", TestDevice.Random(10_000));
        await TestDevice.EventuallyAsync(() => VersionOf("doc.txt") == 1, "version 1", context: () => _a.Dump(_server, _mount.Id));
        var nodeId = _server.Find(_mount.Id, "doc.txt")?.Id;
        var edited = TestDevice.Random(12_000);

        _a.Write("doc.txt.tmp", edited);
        File.Move(_a.PathOf("doc.txt.tmp"), _a.PathOf("doc.txt"), overwrite: true);

        await TestDevice.EventuallyAsync(() => VersionOf("doc.txt") == 2, "version 2", context: () => _a.Dump(_server, _mount.Id));
        Assert.Equal(edited, _server.ReadFile(_mount.Id, "doc.txt"));
        Assert.Equal(nodeId, _server.Find(_mount.Id, "doc.txt")?.Id);
        await TestDevice.EventuallyAsync(() => _server.Find(_mount.Id, "doc.txt.tmp") is null, "the temp file to be gone", context: () => _a.Dump(_server, _mount.Id));
    }

    [Fact]
    public async Task Deleting_and_renaming_locally_reach_the_server_without_new_uploads()
    {
        _a.Write("gone.txt", TestDevice.Random(1000));
        _a.Write("sub/old.txt", TestDevice.Random(1000));
        await TestDevice.EventuallyAsync(
            () => VersionOf("gone.txt") == 1 && VersionOf("sub/old.txt") == 1 && StateOf("gone.txt") == "hot" && StateOf("sub/old.txt") == "hot",
            "both uploaded and recorded as clean",
            context: () => _a.Dump(_server, _mount.Id));
        var commits = _server.Commits;
        var id = _server.Find(_mount.Id, "sub/old.txt")?.Id;

        File.Delete(_a.PathOf("gone.txt"));
        File.Move(_a.PathOf("sub/old.txt"), _a.PathOf("sub/new.txt"));

        await TestDevice.EventuallyAsync(
            () => _server.Find(_mount.Id, "gone.txt") is null && _server.Find(_mount.Id, "sub/new.txt") is not null
                && _server.Find(_mount.Id, "sub/old.txt") is null, "the delete and the rename on the server", context: () => _a.Dump(_server, _mount.Id));
        Assert.Equal(id, _server.Find(_mount.Id, "sub/new.txt")?.Id);
        Assert.Equal(commits, _server.Commits);
    }

    [Fact]
    public async Task Ignored_paths_are_never_uploaded()
    {
        _a.Write("node_modules/pkg/index.js", TestDevice.Random(100));
        _a.Write("proj/bin/app.dll", TestDevice.Random(100));
        _a.Write("proj/obj/x.cache", TestDevice.Random(100));
        _a.Write(".DS_Store", TestDevice.Random(10));
        _a.Write("proj/keep.cs", TestDevice.Random(100));

        await TestDevice.EventuallyAsync(() => VersionOf("proj/keep.cs") == 1, "the normal file", context: () => _a.Dump(_server, _mount.Id));
        await Task.Delay(1500);

        Assert.DoesNotContain(_server.AllPaths(_mount.Id), p => p.Contains("node_modules") || p.Contains("/bin") || p.Contains("/obj") || p.EndsWith(".DS_Store"));
        Assert.Null(_server.Find(_mount.Id, "node_modules"));
    }

    [Fact]
    public async Task Edits_made_while_offline_are_queued_and_uploaded_when_the_server_returns()
    {
        _server.Offline = true;
        _a.Write("later.txt", TestDevice.Random(5000));
        await Task.Delay(1500);
        Assert.Null(_server.Find(_mount.Id, "later.txt"));

        _server.Offline = false;

        await TestDevice.EventuallyAsync(() => VersionOf("later.txt") == 1, "the queued upload", context: () => _a.Dump(_server, _mount.Id));
    }

    [Fact]
    public async Task A_failed_upload_is_listed_with_its_reason_and_can_be_retried()
    {
        _server.Hook = (_, call, _) => call == "DeclareIntentAsync"
            ? throw new DriveApiException(ApiProblem.For(ErrorCodes.LimitExceeded, "too many chunks"))
            : Task.CompletedTask;

        _a.Write("heavy.bin", TestDevice.Random(5000));

        await TestDevice.EventuallyAsync(
            () => _a.Daemon.GetStatus(null, null).Mounts[0].Failed.Count == 1, "the failed item to be listed", context: () => _a.Dump(_server, _mount.Id));
        var failed = _a.Daemon.GetStatus(null, null).Mounts[0].Failed[0];
        Assert.Equal("heavy.bin", failed.Path);
        Assert.Contains(ErrorCodes.LimitExceeded, failed.Reason, StringComparison.Ordinal);
        Assert.Equal("upload", failed.Kind);

        _server.Hook = null;
        _a.Daemon.RetryFailed(_mount.Id.ToString());

        await TestDevice.EventuallyAsync(() => VersionOf("heavy.bin") == 1, "the retried upload", context: () => _a.Dump(_server, _mount.Id));
        Assert.Empty(_a.Daemon.GetStatus(null, null).Mounts[0].Failed);
    }

    [Fact]
    public async Task Attaching_a_folder_that_already_has_content_uploads_it_and_skips_ignored_paths()
    {
        var home = TestDevice.NewHome();
        await using var b = await TestDevice.StartAsync(_server, "b", home);
        var other = _server.CreateMount("imported");
        for (var i = 0; i < 300; i++)
        {
            b.Write($"d{i % 10}/f{i}.txt", TestDevice.Random(200 + i, seed: i));
        }

        b.Write("node_modules/x/y.js", TestDevice.Random(50));

        await b.AttachAsync(other);

        await TestDevice.EventuallyAsync(
            () => _server.AllPaths(other.Id).Count(p => p.EndsWith(".txt", StringComparison.Ordinal)) == 300
                && Enumerable.Range(0, 300).All(i => _server.Find(other.Id, $"d{i % 10}/f{i}.txt")?.Version?.Number == 1),
            "all 300 files to be uploaded",
            seconds: 120);
        Assert.DoesNotContain(_server.AllPaths(other.Id), p => p.Contains("node_modules"));
        Assert.Equal(TestDevice.Random(200 + 7, seed: 7), _server.ReadFile(other.Id, "d7/f7.txt"));
    }

    [Fact]
    public async Task A_second_daemon_cannot_use_the_same_state_directory()
    {
        var second = new SyncDaemon(
            _server.CreateClient(DeviceId.New()),
            new Drive.Sync.Folder.FolderAdapterFactory(),
            new DriveSyncOptions { StateDirectory = _a.StateDirectory, DeviceName = "dup" });

        await Assert.ThrowsAsync<DaemonAlreadyRunningException>(() => second.StartAsync(CancellationToken.None));
    }

    [Fact]
    public async Task A_save_that_keeps_length_and_time_while_the_file_is_hashed_is_uploaded_not_marked_clean()
    {
        var original = TestDevice.Random(3000, seed: 21);
        _a.Write("same.txt", original);
        await TestDevice.EventuallyAsync(() => VersionOf("same.txt") == 1 && _a.StateOf("same.txt") == "hot", "the first upload");
        var adapter = _a.Adapters?.Latest ?? throw new InvalidOperationException("No adapter.");
        var path = _a.PathOf("same.txt");
        var touched = DateTime.UtcNow.AddMinutes(-5);
        var saved = TestDevice.Random(3000, seed: 22);
        var replaced = 0;

        // Once the engine has read the old bytes (which are the server's), a save writes new ones of the same length in
        // place and puts the time back: only the file's change time says anything happened.
        adapter.AfterRead = rel =>
        {
            if (rel == "same.txt" && Interlocked.Exchange(ref replaced, 1) == 0)
            {
                using (var stream = new FileStream(path, FileMode.Open, FileAccess.Write))
                {
                    stream.Write(saved);
                }

                File.SetLastWriteTimeUtc(path, touched);
            }
        };

        // A touch that changes nothing makes the engine look, and hash, the file.
        File.SetLastWriteTimeUtc(path, touched);

        await TestDevice.EventuallyAsync(() => VersionOf("same.txt") == 2, "the save to go up as version 2");
        Assert.Equal(1, Volatile.Read(ref replaced));
        Assert.Equal(saved, _server.ReadFile(_mount.Id, "same.txt"));
    }
}
