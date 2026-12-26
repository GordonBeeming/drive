using Drive.Contracts.Mounts;
using Drive.Sync.Tests.Fakes;

namespace Drive.Sync.Tests;

public sealed class RecoveryTests : IAsyncLifetime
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_folder_moved_into_an_already_scanned_parent_still_has_its_offline_edit_found(bool discoveredAtDeleteCheck)
    {
        await _server.SeedFileAsync(_mount.Id, "a/child/edit.txt", "before"u8.ToArray());
        await _server.SeedFileAsync(_mount.Id, "z/keep.txt", "keep"u8.ToArray());
        await using var device = await TestDevice.StartAsync(_server, "b", adapterTweak: options =>
        {
            options.UseWatcher = false;
            options.ScanInterval = TimeSpan.FromHours(1);
        });
        await device.AttachAsync(_mount);
        await device.Daemon.PullAsync(_mount.Id.ToString(), "a/child/edit.txt", wait: true, CancellationToken.None);
        await device.StopDaemonAsync();
        var edited = "edited while stopped"u8.ToArray();
        device.Write("a/child/edit.txt", edited);

        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        device.BeforeAdapterCall = (method, path, ct) =>
        {
            if (method == nameof(ScriptedAdapter.EnumerateAsync) && path == "a")
            {
                reached.TrySetResult();
                return resume.Task.WaitAsync(ct);
            }

            return Task.CompletedTask;
        };

        await device.StartDaemonAsync();
        try
        {
            await reached.Task.WaitAsync(TimeSpan.FromSeconds(30));
            if (discoveredAtDeleteCheck)
            {
                var folderId = _server.Find(_mount.Id, "a/child")!.Id;
                var adapter = device.Adapters?.Latest ?? throw new InvalidOperationException("The restarted adapter is missing.");
                Directory.Move(device.PathOf("a/child"), device.PathOf("z/child"));
                adapter.PathForNode = id => id == folderId ? "z/child" : null;
            }
            else
            {
                _server.RenameNode(_mount.Id, "a/child", "z/child");
                await TestDevice.EventuallyAsync(() => device.Exists("z/child/edit.txt"), "the feed to move the folder during the scan");
            }
        }
        finally
        {
            resume.TrySetResult();
        }

        await device.Daemon.WaitUntilReadyAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));
        await TestDevice.EventuallyAsync(() => VersionOf("z/child/edit.txt") == 2, "the offline edit in the moved subtree to upload");
        Assert.Equal(edited, _server.ReadFile(_mount.Id, "z/child/edit.txt"));
    }

    [Fact]
    public async Task A_restarted_mount_resumes_transfers_while_the_startup_scan_is_still_running()
    {
        var cold = TestDevice.Random(1000, seed: 11);
        await _server.SeedFileAsync(_mount.Id, "cold.bin", cold);
        await _a.EventuallyStateAsync("cold.bin", "placeholder");
        var uploading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _server.Hook = async (_, call, ct) =>
        {
            if (call == "UploadMountChunksAsync")
            {
                uploading.TrySetResult();
                await Task.Delay(Timeout.Infinite, ct);
            }
        };
        var queued = TestDevice.Random(1200, seed: 12);
        _a.Write("queued.bin", queued);
        await uploading.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await _a.StopDaemonAsync();
        _server.Hook = null;

        var scanning = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _a.BeforeAdapterCall = (method, path, ct) =>
        {
            if (method == nameof(ScriptedAdapter.EnumerateAsync) && path.Length == 0)
            {
                scanning.TrySetResult();
                return finish.Task.WaitAsync(ct);
            }

            return Task.CompletedTask;
        };

        await _a.StartDaemonAsync();
        try
        {
            await scanning.Task.WaitAsync(TimeSpan.FromSeconds(30));
            var status = Assert.Single(_a.Daemon.GetStatus(null, null).Mounts);
            Assert.Equal("ready", status.State);
            Assert.Equal(2, status.StartupScan?.FilesKnownAtStart);
            Assert.Equal(0, status.StartupScan?.FilesChecked);

            var pulled = await _a.Daemon.PullAsync(_mount.Id.ToString(), "cold.bin", wait: true, CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(30));
            Assert.True(pulled.Hydrated);
            Assert.Equal(cold, _a.Read("cold.bin"));
            await TestDevice.EventuallyAsync(() => VersionOf("queued.bin") == 1, "the resumed upload to commit while scanning");
            Assert.Equal(queued, _server.ReadFile(_mount.Id, "queued.bin"));
        }
        finally
        {
            finish.TrySetResult();
        }

        await _a.Daemon.WaitUntilReadyAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Null(Assert.Single(_a.Daemon.GetStatus(null, null).Mounts).StartupScan);
    }

    [Fact]
    public async Task A_crash_between_the_intent_and_the_chunks_resumes_the_same_session()
    {
        var reached = 0;
        _server.Hook = async (_, name, ct) =>
        {
            if (name == "UploadMountChunksAsync")
            {
                Interlocked.Increment(ref reached);
                await Task.Delay(Timeout.Infinite, ct);
            }
        };
        var content = TestDevice.Random(6 * 1024 * 1024);
        _a.Write("crash.bin", content);
        await TestDevice.EventuallyAsync(() => Volatile.Read(ref reached) > 0, "the upload to reach the chunk step");
        Assert.Equal(1, _server.IntentsDeclared);

        await _a.StopDaemonAsync();
        Assert.Equal(0, _server.ChunkBytesReceived);
        Assert.Equal(1, _server.OpenSessions());
        _server.Hook = null;
        await _a.StartDaemonAsync();
        await _a.Daemon.WaitUntilReadyAsync(CancellationToken.None);

        await TestDevice.EventuallyAsync(() => VersionOf("crash.bin") == 1, "the resumed upload to commit");
        Assert.Equal(content, _server.ReadFile(_mount.Id, "crash.bin"));
        Assert.Equal(1, _server.IntentsDeclared);
        Assert.Equal(1, _server.Commits);
        Assert.Equal(content.Length, _server.ChunkBytesReceived);
        await TestDevice.EventuallyAsync(() => StateOf("crash.bin") == "hot", "the file to be clean");
    }

    [Fact]
    public async Task A_crash_between_the_chunks_and_the_commit_uploads_nothing_twice()
    {
        var reached = 0;
        _server.Hook = async (_, name, ct) =>
        {
            if (name == "CommitUploadsAsync")
            {
                Interlocked.Increment(ref reached);
                await Task.Delay(Timeout.Infinite, ct);
            }
        };
        var content = TestDevice.Random(5 * 1024 * 1024);
        _a.Write("crash2.bin", content);
        await TestDevice.EventuallyAsync(() => Volatile.Read(ref reached) > 0, "the upload to reach the commit step");
        var sentBefore = _server.ChunkBytesReceived;
        Assert.Equal(content.Length, sentBefore);

        await _a.StopDaemonAsync();
        _server.Hook = null;
        await _a.StartDaemonAsync();
        await _a.Daemon.WaitUntilReadyAsync(CancellationToken.None);

        await TestDevice.EventuallyAsync(() => VersionOf("crash2.bin") == 1, "the commit after the restart");
        Assert.Equal(sentBefore, _server.ChunkBytesReceived);
        Assert.Equal(1, _server.Commits);
        Assert.Equal(1, _server.IntentsDeclared);
        Assert.Equal(content, _server.ReadFile(_mount.Id, "crash2.bin"));
    }

    [Fact]
    public async Task A_commit_whose_response_was_lost_is_not_committed_twice()
    {
        _server.LoseNextCommitResponse = true;
        var content = TestDevice.Random(200_000);

        _a.Write("lost.bin", content);

        await TestDevice.EventuallyAsync(() => StateOf("lost.bin") == "hot", "the retry to notice the commit");
        Assert.Equal(1, VersionOf("lost.bin"));
        Assert.Equal(1, _server.Commits);
        Assert.Equal(1, _server.IntentsDeclared);
    }

    [Fact]
    public async Task Changes_made_while_the_daemon_was_off_are_found_on_the_next_start()
    {
        _a.Write("keep.txt", TestDevice.Random(1000));
        _a.Write("remove.txt", TestDevice.Random(1000));
        await TestDevice.EventuallyAsync(() => VersionOf("keep.txt") == 1 && VersionOf("remove.txt") == 1, "both uploaded");
        await TestDevice.EventuallyAsync(() => StateOf("keep.txt") == "hot", "keep.txt to be clean");
        await _a.StopDaemonAsync();

        File.Delete(_a.PathOf("remove.txt"));
        var edited = TestDevice.Random(2000);
        File.WriteAllBytes(_a.PathOf("keep.txt"), edited);
        _a.Write("added.txt", TestDevice.Random(300));
        await _a.StartDaemonAsync();
        await _a.Daemon.WaitUntilReadyAsync(CancellationToken.None);

        await TestDevice.EventuallyAsync(
            () => VersionOf("keep.txt") == 2 && VersionOf("added.txt") == 1 && _server.Find(_mount.Id, "remove.txt") is null,
            "the offline edit, addition and delete to reach the server");
        Assert.Equal(edited, _server.ReadFile(_mount.Id, "keep.txt"));
    }

    [Fact]
    public async Task A_version_conflict_when_declaring_keeps_the_edit_as_a_conflict_copy()
    {
        _a.Write("v.txt", TestDevice.Random(1000, seed: 1));
        await TestDevice.EventuallyAsync(() => VersionOf("v.txt") == 1 && StateOf("v.txt") == "hot", "v.txt to be uploaded and clean");
        var raced = false;
        _server.Hook = async (_, call, _) =>
        {
            if (call == "DeclareIntentAsync" && !raced)
            {
                raced = true;
                await _server.SeedFileAsync(_mount.Id, "v.txt", TestDevice.Random(900, seed: 3));
            }
        };
        var edit = TestDevice.Random(1500, seed: 2);

        File.WriteAllBytes(_a.PathOf("v.txt"), edit);

        var copy = "";
        await TestDevice.EventuallyAsync(
            () =>
            {
                copy = Directory.GetFiles(_a.Root, "v (conflict a *).txt").Select(Path.GetFileName).FirstOrDefault() ?? "";
                return copy.Length > 0;
            },
            "the conflict copy");
        Assert.Equal(edit, _a.Read(copy));
        await TestDevice.EventuallyAsync(() => VersionOf(copy) == 1, "the copy on the server");
        Assert.Equal(edit, _server.ReadFile(_mount.Id, copy));
        Assert.Equal(TestDevice.Random(900, seed: 3), _server.ReadFile(_mount.Id, "v.txt"));
        await _a.EventuallyStateAsync("v.txt", "placeholder");
        Assert.Equal(2, VersionOf("v.txt"));
    }

    [Fact]
    public async Task A_conflict_interrupted_halfway_is_finished_on_the_next_start()
    {
        // Another device takes the file and commits while this one has an undeclared edit.
        _a.Write("c.txt", TestDevice.Random(1000, seed: 1));
        await TestDevice.EventuallyAsync(() => VersionOf("c.txt") == 1 && StateOf("c.txt") == "hot", "c.txt to be uploaded and clean");
        await _a.StopDaemonAsync();
        var edit = TestDevice.Random(1500, seed: 2);
        File.WriteAllBytes(_a.PathOf("c.txt"), edit);
        await _server.SeedFileAsync(_mount.Id, "c.txt", TestDevice.Random(900, seed: 3));

        await _a.StartDaemonAsync();
        await _a.Daemon.WaitUntilReadyAsync(CancellationToken.None);

        var copy = "";
        await TestDevice.EventuallyAsync(
            () =>
            {
                copy = Directory.GetFiles(_a.Root, "c (conflict a *).txt").Select(Path.GetFileName).FirstOrDefault() ?? "";
                return copy.Length > 0;
            },
            "the conflict copy");
        Assert.Equal(edit, _a.Read(copy));
        await TestDevice.EventuallyAsync(() => StateOf("c.txt") == "placeholder", "the original to be a placeholder");
        await TestDevice.EventuallyAsync(() => VersionOf(copy) == 1, "the copy on the server");
        Assert.Equal(2, VersionOf("c.txt"));
    }
}
