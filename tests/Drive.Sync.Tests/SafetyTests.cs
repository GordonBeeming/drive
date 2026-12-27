using System.Text;
using Drive.Contracts;
using Drive.Contracts.Mounts;
using Drive.Contracts.Nodes;
using Drive.Sync.Control;
using Drive.Sync.Platform;
using Drive.Sync.Tests.Fakes;

namespace Drive.Sync.Tests;

/// <summary>
/// Sequences in which a user's bytes used to be lost or a mount deleted on the server: a missing or replaced mount
/// folder, bytes written into a placeholder before the engine noticed, a crash in the middle of a conflict copy, a name
/// the server reuses while a local rename is pending, and two server names that are one file here.
/// </summary>
public sealed class SafetyTests : IAsyncLifetime
{
    private readonly FakeDriveServer _server = new();
    private readonly List<TestDevice> _devices = [];
    private MountInfo _mount = null!;
    private TestDevice _a = null!;
    private int _deletes;

    public Task InitializeAsync()
    {
        _mount = _server.CreateMount("work");
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        _server.Hook = null;
        foreach (var device in _devices)
        {
            await device.DisposeAsync();
        }
    }

    private async Task<TestDevice> StartAsync(
        string name, Action<DriveSyncOptions>? tweak = null, bool attach = true)
    {
        var device = await TestDevice.StartAsync(_server, name, tweak: tweak);
        _devices.Add(device);
        if (attach)
        {
            await device.AttachAsync(_mount);
        }

        return device;
    }

    private long VersionOf(string path) => _server.Find(_mount.Id, path)?.Version?.Number ?? 0;

    [Fact]
    public async Task Losses_on_both_sides_of_the_startup_scan_are_held_together()
    {
        _a = await StartAsync("a", options => options.BulkDeleteMinimum = 3);
        var content = TestDevice.Random(64, seed: 4);
        var gone = new[] { "z/first.txt", "a/second.txt", "a/third.txt" };
        await UploadedAsync(_a, ("keep.txt", content), (gone[0], content), (gone[1], content), (gone[2], content));
        await _a.StopDaemonAsync();

        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _a.BeforeAdapterCall = (method, path, ct) =>
        {
            if (method == nameof(ScriptedAdapter.EnumerateAsync) && path == "a")
            {
                reached.TrySetResult();
                return resume.Task.WaitAsync(ct);
            }

            return Task.CompletedTask;
        };

        await _a.StartDaemonAsync();
        try
        {
            await reached.Task.WaitAsync(TimeSpan.FromSeconds(30));
            var sink = _a.Adapters?.Latest?.Sink ?? throw new InvalidOperationException("The restarted adapter has no event sink.");
            foreach (var path in gone)
            {
                File.Delete(_a.PathOf(path));
                await sink.ReportAsync(new LocalEvent(LocalEventKind.Deleted, path), CancellationToken.None);
            }
        }
        finally
        {
            resume.TrySetResult();
        }

        await _a.Daemon.WaitUntilReadyAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal("paused", StatusOf(_a).State);
        Assert.Contains("3 files and folders are missing", StatusOf(_a).Error, StringComparison.Ordinal);
        Assert.All(gone, path => Assert.Equal(1, VersionOf(path)));
    }

    private MountStatus StatusOf(TestDevice device) => device.Daemon.GetStatus(null, null).Mounts[0];

    private void CountDeletes() =>
        _server.Hook = (_, call, _) =>
        {
            if (call == "DeleteNodeAsync")
            {
                Interlocked.Increment(ref _deletes);
            }

            return Task.CompletedTask;
        };

    /// <summary>The held set's token, as status shows it in the command to confirm it.</summary>
    private string HeldTokenOf(TestDevice device)
    {
        var match = System.Text.RegularExpressions.Regex.Match(StatusOf(device).Error ?? string.Empty, @"confirm-deletes work ([0-9a-f]+)`");
        Assert.True(match.Success, $"no held token in: {StatusOf(device).Error}");
        return match.Groups[1].Value;
    }

    private async Task UploadedAsync(TestDevice device, params (string Path, byte[] Content)[] files)
    {
        foreach (var (path, content) in files)
        {
            device.Write(path, content);
        }

        await TestDevice.EventuallyAsync(
            () => files.All(f => VersionOf(f.Path) == 1 && device.StateOf(f.Path) == "hot"), "the files to be uploaded and clean");

        // A file is clean a moment before its transfer row is completed; start from an empty queue.
        await TestDevice.EventuallyAsync(() => StatusOf(device).QueueDepth == 0, "the upload queue to drain");
    }

    private static string? ConflictCopyOf(TestDevice device, string folder, string pattern) =>
        Directory.GetFiles(Path.Combine(device.Root, folder), pattern).Select(Path.GetFileName).FirstOrDefault();

    // ---- F-H1: absence is not deletion ----

    [Fact]
    public async Task A_missing_mount_folder_deletes_nothing_and_is_picked_up_again_when_it_returns()
    {
        _a = await StartAsync("a");
        await UploadedAsync(_a, ("docs/one.txt", TestDevice.Random(100, 1)), ("docs/two.txt", TestDevice.Random(100, 2)), ("top.txt", TestDevice.Random(100, 3)));
        await _a.StopDaemonAsync();
        Directory.Move(_a.Root, _a.Root + ".unmounted");
        CountDeletes();

        await _a.StartDaemonAsync(createRoot: false);

        await TestDevice.EventuallyAsync(() => StatusOf(_a).State == "error", "the mount to report its missing folder");
        var engine = _a.Daemon.EngineFor("work");
        engine.ReportDiskPressure("scan", new IOException("Disk full"));
        Assert.Equal("error", StatusOf(_a).State);
        Assert.DoesNotContain("resume automatically", StatusOf(_a).Error, StringComparison.Ordinal);
        engine.ReportDiskPressure("scan", null);
        Assert.Contains("missing", StatusOf(_a).Error, StringComparison.Ordinal);
        Assert.False(Directory.Exists(_a.Root));
        Assert.Equal(0, Volatile.Read(ref _deletes));
        Assert.Equal(1, VersionOf("docs/one.txt"));
        Assert.Equal(1, VersionOf("top.txt"));

        Directory.Move(_a.Root + ".unmounted", _a.Root);
        await _a.Daemon.WaitUntilReadyAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal("ready", StatusOf(_a).State);
        Assert.Equal(0, Volatile.Read(ref _deletes));
        Assert.Equal(["docs/one.txt", "docs/two.txt", "top.txt"], _server.AllPaths(_mount.Id).Where(p => p.EndsWith(".txt", StringComparison.Ordinal)).Order());
        _a.Write("top.txt", TestDevice.Random(50, 4));
        await TestDevice.EventuallyAsync(() => VersionOf("top.txt") == 2, "syncing to carry on");
    }

    [Fact]
    public async Task A_mount_folder_replaced_by_an_empty_one_is_not_synced_until_it_is_reset()
    {
        _a = await StartAsync("a");
        await UploadedAsync(_a, ("one.txt", TestDevice.Random(100, 1)), ("dir/two.txt", TestDevice.Random(100, 2)));
        await _a.StopDaemonAsync();
        Directory.Delete(_a.Root, recursive: true);
        Directory.CreateDirectory(_a.Root);
        CountDeletes();

        await _a.StartDaemonAsync();

        await TestDevice.EventuallyAsync(() => StatusOf(_a).State == "error", "the mount to refuse the unmarked folder");
        Assert.Contains("drive reset work", StatusOf(_a).Error, StringComparison.Ordinal);
        Assert.Empty(Directory.GetFileSystemEntries(_a.Root));
        Assert.Equal(0, Volatile.Read(ref _deletes));

        await _a.Daemon.ResetAsync("work", CancellationToken.None);

        Assert.Equal("placeholder", _a.StateOf("one.txt"));
        Assert.Equal("placeholder", _a.StateOf("dir/two.txt"));
        Assert.Equal(0, Volatile.Read(ref _deletes));
        Assert.Equal(1, VersionOf("dir/two.txt"));
    }

    [Fact]
    public async Task Emptying_the_mount_folder_holds_the_deletions_until_they_are_confirmed()
    {
        _a = await StartAsync("a", o => o.BulkDeleteMinimum = 3);
        await UploadedAsync(_a, ("docs/one.txt", TestDevice.Random(100, 1)), ("docs/two.txt", TestDevice.Random(100, 2)), ("top.txt", TestDevice.Random(100, 3)));
        CountDeletes();

        Directory.Delete(_a.PathOf("docs"), recursive: true);
        File.Delete(_a.PathOf("top.txt"));

        await TestDevice.EventuallyAsync(() => StatusOf(_a).State == "paused", "the deletions to be held");
        var engine = _a.Daemon.EngineFor("work");
        engine.ReportDiskPressure("scan", new IOException("Disk full"));
        var paused = StatusOf(_a);
        Assert.Equal("paused", paused.State);
        Assert.Contains("disk is full", paused.Error, StringComparison.Ordinal);
        Assert.Contains("confirm-deletes work", paused.Error, StringComparison.Ordinal);
        engine.ReportDiskPressure("scan", null);
        Assert.Equal("paused", StatusOf(_a).State);
        Assert.Contains("confirm-deletes work", StatusOf(_a).Error, StringComparison.Ordinal);
        Assert.Equal(0, Volatile.Read(ref _deletes));
        Assert.Equal(1, VersionOf("docs/one.txt"));

        var deleted = await _a.Daemon.ConfirmDeletesAsync("work", HeldTokenOf(_a), CancellationToken.None);

        Assert.Equal(4, deleted);
        await TestDevice.EventuallyAsync(
            () => _server.Find(_mount.Id, "docs") is null && _server.Find(_mount.Id, "top.txt") is null, "the confirmed deletions");
        Assert.Equal("ready", StatusOf(_a).State);
    }

    [Fact]
    public async Task A_hold_on_local_deletions_never_holds_back_deletions_from_the_server()
    {
        _a = await StartAsync("a", o => o.BulkDeleteMinimum = 3);
        await UploadedAsync(
            _a, ("docs/one.txt", TestDevice.Random(100, 1)), ("docs/two.txt", TestDevice.Random(100, 2)), ("top.txt", TestDevice.Random(100, 3)),
            ("other.txt", TestDevice.Random(100, 4)));
        CountDeletes();
        Directory.Delete(_a.PathOf("docs"), recursive: true);
        File.Delete(_a.PathOf("top.txt"));
        await TestDevice.EventuallyAsync(() => StatusOf(_a).State == "paused", "the local deletions to be held");
        Assert.Contains("4 files and folders are missing", StatusOf(_a).Error, StringComparison.Ordinal);

        await _server.CreateClient(DeviceId.New()).DeleteSeeingEverythingAsync(_server.Find(_mount.Id, "other.txt")!.Id);

        await TestDevice.EventuallyAsync(() => !_a.Exists("other.txt"), "the server's deletion to apply while local ones are held");
        Assert.Equal("paused", StatusOf(_a).State);
        Assert.Equal(1, Volatile.Read(ref _deletes));
        Assert.Equal(1, VersionOf("top.txt"));
    }

    [Fact]
    public async Task Held_deletions_clear_by_themselves_when_the_files_come_back()
    {
        _a = await StartAsync("a", o => o.BulkDeleteMinimum = 2);
        await UploadedAsync(_a, ("one.txt", TestDevice.Random(100, 1)), ("two.txt", TestDevice.Random(100, 2)));
        var away = Path.Combine(_a.Home, "away");
        Directory.CreateDirectory(away);
        CountDeletes();

        File.Move(_a.PathOf("one.txt"), Path.Combine(away, "one.txt"));
        File.Move(_a.PathOf("two.txt"), Path.Combine(away, "two.txt"));
        await TestDevice.EventuallyAsync(() => StatusOf(_a).State == "paused", "the deletions to be held");
        File.Move(Path.Combine(away, "one.txt"), _a.PathOf("one.txt"));
        File.Move(Path.Combine(away, "two.txt"), _a.PathOf("two.txt"));

        await TestDevice.EventuallyAsync(() => StatusOf(_a).State == "ready", "the hold to clear");
        Assert.Equal(0, Volatile.Read(ref _deletes));
        Assert.Equal(1, VersionOf("one.txt"));
    }

    [Fact]
    public async Task Placeholders_put_back_after_their_deletion_was_held_are_placeholders_again_and_nothing_is_uploaded()
    {
        _a = await StartAsync("a", o => o.BulkDeleteMinimum = 2);
        await _server.SeedFileAsync(_mount.Id, "p/one.txt", TestDevice.Random(400, 1));
        await _server.SeedFileAsync(_mount.Id, "p/two.txt", TestDevice.Random(500, 2));
        await _server.SeedFileAsync(_mount.Id, "p/three.txt", TestDevice.Random(600, 3));
        // A declaration can be visible before the first version has created its placeholder on
        // disk. Moving the folder sooner lets that pending creation recreate p while it is away.
        string[] paths = ["p/one.txt", "p/two.txt", "p/three.txt"];
        await TestDevice.EventuallyAsync(
            () => paths.All(path => _a.StateOf(path) == "placeholder" && File.Exists(_a.PathOf(path))),
            "all three placeholders on disk");
        CountDeletes();
        var commits = _server.Commits;
        var away = Path.Combine(_a.Home, "away");

        Directory.Move(_a.PathOf("p"), away);
        await TestDevice.EventuallyAsync(() => StatusOf(_a).State == "paused", "the deletions to be held");
        Directory.Move(away, _a.PathOf("p"));

        await TestDevice.EventuallyAsync(() => StatusOf(_a).State == "ready", "the hold to clear");
        Assert.All(paths, f => Assert.Equal("placeholder", _a.StateOf(f)));
        Assert.Equal(0, Volatile.Read(ref _deletes));
        Assert.Equal(commits, _server.Commits);
        Assert.DoesNotContain(_server.AllPaths(_mount.Id), p => p.Contains("conflict", StringComparison.Ordinal));
        Assert.Empty(Directory.GetFiles(_a.PathOf("p"), "*conflict*"));
    }

    [Fact]
    public async Task Deleting_one_folder_of_several_syncs_without_confirmation()
    {
        // With the threshold this low, only the "half of the mount" rule stands between the folder and the server.
        _a = await StartAsync("a", o => o.BulkDeleteMinimum = 3);
        var files = new List<(string, byte[])> { ("top.txt", TestDevice.Random(10, 99)) };
        foreach (var folder in new[] { "a", "b", "c" })
        {
            for (var i = 0; i < 5; i++)
            {
                files.Add(($"{folder}/f{i}.txt", TestDevice.Random(10, (folder[0] * 10) + i)));
            }
        }

        await UploadedAsync(_a, [.. files]);

        Directory.Delete(_a.PathOf("b"), recursive: true);

        await TestDevice.EventuallyAsync(() => _server.Find(_mount.Id, "b") is null, "the folder to be deleted on the server");
        Assert.Equal("ready", StatusOf(_a).State);
        Assert.Equal(1, VersionOf("a/f0.txt"));
    }

    [Fact]
    public async Task Lost_adapter_records_restore_placeholders_instead_of_deleting_or_uploading()
    {
        await _server.SeedFileAsync(_mount.Id, "cold.txt", TestDevice.Random(400, 1));
        _a = await StartAsync("a");
        await UploadedAsync(_a, ("hot.txt", TestDevice.Random(300, 2)), ("dir/x.txt", TestDevice.Random(300, 3)));
        Assert.Equal("placeholder", _a.StateOf("cold.txt"));
        await _a.StopDaemonAsync();
        foreach (var file in Directory.GetFiles(Path.Combine(_a.StateDirectory, "mounts", _mount.Id.ToString()), "folder-index.db*"))
        {
            File.Delete(file);
        }

        File.Delete(_a.PathOf("dir/x.txt"));
        var intents = _server.IntentsDeclared;
        CountDeletes();

        await _a.RestartAsync();

        await _a.EventuallyStateAsync("hot.txt", "hot");
        Assert.Equal("placeholder", _a.StateOf("cold.txt"));
        Assert.Equal(0, _a.LengthOf("cold.txt"));
        Assert.Equal("placeholder", _a.StateOf("dir/x.txt"));
        Assert.True(File.Exists(_a.PathOf("dir/x.txt")));
        Assert.Equal(0, Volatile.Read(ref _deletes));
        Assert.Equal(intents, _server.IntentsDeclared);
        Assert.Equal(1, VersionOf("cold.txt"));
        Assert.Equal(1, VersionOf("hot.txt"));
        Assert.Empty(Directory.GetFiles(_a.Root, "*conflict*", SearchOption.AllDirectories));
    }

    // ---- F-H2 / C-3: bytes written into a placeholder ----

    [Fact]
    public async Task Bytes_written_into_a_placeholder_while_stopped_survive_a_remote_version()
    {
        await _server.SeedFileAsync(_mount.Id, "r.txt", TestDevice.Random(1000, 1));
        _a = await StartAsync("a");
        Assert.Equal("placeholder", _a.StateOf("r.txt"));
        await _a.StopDaemonAsync();
        var mine = TestDevice.Random(700, 5);
        File.WriteAllBytes(_a.PathOf("r.txt"), mine);
        var theirs = TestDevice.Random(900, 2);
        await _server.SeedFileAsync(_mount.Id, "r.txt", theirs);

        await _a.RestartAsync();

        string? copy = null;
        await TestDevice.EventuallyAsync(() => (copy = ConflictCopyOf(_a, "", "r (conflict a *).txt")) is not null, "the bytes kept as a conflict copy");
        Assert.Equal(mine, _a.Read(copy!));
        await TestDevice.EventuallyAsync(() => VersionOf(copy!) == 1, "the conflict copy on the server");
        Assert.Equal(mine, _server.ReadFile(_mount.Id, copy!));
        Assert.Equal(theirs, _server.ReadFile(_mount.Id, "r.txt"));
        Assert.Equal(2, VersionOf("r.txt"));
        Assert.Equal("placeholder", _a.StateOf("r.txt"));
    }

    [Fact]
    public async Task Bytes_written_into_a_placeholder_while_stopped_survive_a_remote_delete()
    {
        await _server.SeedFileAsync(_mount.Id, "r.txt", TestDevice.Random(1000, 1));
        _a = await StartAsync("a");
        var original = _server.Find(_mount.Id, "r.txt")!.Id;
        await _a.StopDaemonAsync();
        var mine = TestDevice.Random(700, 5);
        File.WriteAllBytes(_a.PathOf("r.txt"), mine);
        await _server.CreateClient(DeviceId.New()).DeleteSeeingEverythingAsync(original);

        await _a.RestartAsync();

        await TestDevice.EventuallyAsync(
            () => _server.Find(_mount.Id, "r.txt") is { Version.Number: 1 } node && node.Id != original, "the bytes uploaded as a new file");
        Assert.Equal(mine, _a.Read("r.txt"));
        Assert.Equal(mine, _server.ReadFile(_mount.Id, "r.txt"));
    }

    [Fact]
    public async Task Bytes_written_into_a_placeholder_survive_a_remote_version_that_arrives_before_the_engine_looks()
    {
        // A quiet period longer than the test: the local write is only ever seen by the feed.
        await _server.SeedFileAsync(_mount.Id, "r.txt", TestDevice.Random(1000, 1));
        _a = await StartAsync("a", o => o.QuietPeriod = TimeSpan.FromHours(1));
        var mine = TestDevice.Random(700, 5);

        File.WriteAllBytes(_a.PathOf("r.txt"), mine);
        var theirs = TestDevice.Random(900, 2);
        await _server.SeedFileAsync(_mount.Id, "r.txt", theirs);

        string? copy = null;
        await TestDevice.EventuallyAsync(() => (copy = ConflictCopyOf(_a, "", "r (conflict a *).txt")) is not null, "the bytes kept as a conflict copy");
        Assert.Equal(mine, _a.Read(copy!));
        await TestDevice.EventuallyAsync(() => _a.Daemon.GetStatus(null, _a.PathOf("r.txt")).Path?.Version == 2, "the placeholder at version 2");
        Assert.Equal(0, _a.LengthOf("r.txt"));
        Assert.Equal(theirs, _server.ReadFile(_mount.Id, "r.txt"));
    }

    // ---- F-M13 / C-10: a write into a stub is not an edit of the server's version ----

    [Fact]
    public async Task Appending_to_a_stub_never_replaces_the_servers_file()
    {
        var original = TestDevice.Random(500, 1);
        await _server.SeedFileAsync(_mount.Id, "notes.txt", original);
        _a = await StartAsync("a");
        Assert.Equal("placeholder", _a.StateOf("notes.txt"));

        File.AppendAllText(_a.PathOf("notes.txt"), "x\n");

        string? copy = null;
        await TestDevice.EventuallyAsync(() => (copy = ConflictCopyOf(_a, "", "notes (conflict a *).txt")) is not null, "the appended bytes kept apart");
        await TestDevice.EventuallyAsync(() => VersionOf(copy!) == 1, "the conflict copy on the server");
        Assert.Equal("x\n"u8.ToArray(), _server.ReadFile(_mount.Id, copy!));
        Assert.Equal(original, _server.ReadFile(_mount.Id, "notes.txt"));
        Assert.Equal(1, VersionOf("notes.txt"));
        await _a.EventuallyStateAsync("notes.txt", "placeholder");
    }

    // ---- C-4 / F-H3: a crash in the middle of a conflict copy ----

    [Fact]
    public async Task A_kill_before_the_placeholder_is_back_never_deletes_the_file_on_the_server()
    {
        _a = await StartAsync("a");
        await UploadedAsync(_a, ("c.txt", TestDevice.Random(1000, 1)));
        await _a.StopDaemonAsync();
        var mine = TestDevice.Random(1500, 2);
        File.WriteAllBytes(_a.PathOf("c.txt"), mine);
        var theirs = TestDevice.Random(900, 3);
        await _server.SeedFileAsync(_mount.Id, "c.txt", theirs);
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _a.BeforeAdapterCall = async (method, path, ct) =>
        {
            if (method == "MaterializePlaceholderAsync" && path == "c.txt")
            {
                // The edit has been moved aside; the process dies before the placeholder is back.
                reached.TrySetResult();
                await Task.Delay(Timeout.Infinite, ct);
            }
        };

        await _a.StartDaemonAsync();
        await reached.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.False(File.Exists(_a.PathOf("c.txt")));
        await _a.StopDaemonAsync();
        _a.BeforeAdapterCall = null;
        CountDeletes();
        await _a.StartDaemonAsync();
        await _a.Daemon.WaitUntilReadyAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(90));

        await _a.EventuallyStateAsync("c.txt", "placeholder");
        var copy = ConflictCopyOf(_a, "", "c (conflict a *).txt");
        Assert.NotNull(copy);
        Assert.Equal(mine, _a.Read(copy));
        await TestDevice.EventuallyAsync(() => VersionOf(copy) == 1, "the conflict copy on the server");
        Assert.Equal(0, Volatile.Read(ref _deletes));
        Assert.Equal(theirs, _server.ReadFile(_mount.Id, "c.txt"));
    }

    // ---- F-M3: a name clash while a local rename is pending ----

    [Fact]
    public async Task A_name_the_server_reuses_while_a_local_rename_is_pending_keeps_the_renamed_file()
    {
        _a = await StartAsync("a");
        var mine = TestDevice.Random(300, 1);
        await UploadedAsync(_a, ("z.txt", mine));
        var z = _server.Find(_mount.Id, "z.txt")!.Id;
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _server.Hook = async (device, call, ct) =>
        {
            if (device == _a.Id && call == "UpdateNodeAsync")
            {
                reached.TrySetResult();
                await release.Task.WaitAsync(ct);
            }
        };

        File.Move(_a.PathOf("z.txt"), _a.PathOf("foo.txt"));
        await reached.Task.WaitAsync(TimeSpan.FromSeconds(30));
        var theirs = TestDevice.Random(200, 2);
        await _server.SeedFileAsync(_mount.Id, "foo.txt", theirs);

        string? moved = null;
        await TestDevice.EventuallyAsync(
            () => (moved = ConflictCopyOf(_a, "", "foo (conflict a *).txt")) is not null, "the renamed file to step aside");
        Assert.Equal(mine, _a.Read(moved!));
        await _a.EventuallyStateAsync("foo.txt", "placeholder");
        release.SetResult();
        _server.Hook = null;

        var other = _server.CreateClient(DeviceId.New());
        await TestDevice.EventuallyAsync(
            async () => (await other.GetNodeAsync(z, CancellationToken.None)).Name.StartsWith("foo (conflict a", StringComparison.Ordinal),
            "the server's file to take the conflict name");
        Assert.Equal(mine, _a.Read(moved!));
        Assert.Equal(theirs, _server.ReadFile(_mount.Id, "foo.txt"));
    }

    // ---- F-M1: two server names that are one file here ----

    [Fact]
    public async Task Two_server_names_that_are_one_file_here_never_share_content()
    {
        var lower = Encoding.UTF8.GetBytes("lower case");
        var upper = Encoding.UTF8.GetBytes("UPPER CASE");
        await _server.SeedFileAsync(_mount.Id, "Readme.md", lower);
        await _server.SeedFileAsync(_mount.Id, "README.md", upper);
        _a = await StartAsync("a");
        var folds = File.Exists(_a.PathOf("readme.MD"));
        var expected = new Dictionary<string, byte[]> { ["Readme.md"] = lower, ["README.md"] = upper };

        if (!folds)
        {
            // A file system that tells them apart shows both.
            foreach (var (name, content) in expected)
            {
                await _a.Daemon.PullAsync(null, _a.PathOf(name), true, CancellationToken.None);
                Assert.Equal(content, _a.Read(name));
            }

            return;
        }

        var shown = expected.Keys.Single(n => _a.StateOf(n) == "placeholder");
        var hidden = expected.Keys.Single(n => n != shown);
        Assert.Equal("collided", _a.StateOf(hidden));
        Assert.Contains(StatusOf(_a).Failed, f => f.Path == hidden && f.Kind == "show");

        await _a.Daemon.PullAsync(null, _a.PathOf(shown), true, CancellationToken.None);
        Assert.Equal(expected[shown], File.ReadAllBytes(Directory.GetFiles(_a.Root, "*.md").Single()));
        await _a.EventuallyStateAsync(shown, "hot");
        Assert.Equal(1, VersionOf(shown));
        Assert.Equal(1, VersionOf(hidden));
        Assert.Equal(expected[hidden], _server.ReadFile(_mount.Id, hidden));

        // Once the clash goes away on the server, the other one is shown.
        await _server.CreateClient(DeviceId.New()).DeleteSeeingEverythingAsync(_server.Find(_mount.Id, shown)!.Id);
        await _a.EventuallyStateAsync(hidden, "placeholder");
        await _a.Daemon.PullAsync(null, _a.PathOf(hidden), true, CancellationToken.None);
        Assert.Equal(expected[hidden], File.ReadAllBytes(Directory.GetFiles(_a.Root, "*.md").Single()));
    }

    // ---- deletions decided as a set ----

    [Fact]
    public async Task A_mount_folder_swapped_for_an_unmarked_copy_holds_even_one_deletion()
    {
        _a = await StartAsync("a");
        var files = Enumerable.Range(0, 10).Select(i => ($"f{i}.txt", TestDevice.Random(100, i))).ToArray();
        await UploadedAsync(_a, files);
        CountDeletes();
        var copy = _a.Root + ".restored";
        Directory.CreateDirectory(copy);
        foreach (var (path, content) in files.Skip(1))
        {
            File.WriteAllBytes(Path.Combine(copy, path), content);
        }

        // Restored from elsewhere: no marker, and one file short.
        Directory.Move(_a.Root, _a.Root + ".old");
        Directory.Move(copy, _a.Root);

        await TestDevice.EventuallyAsync(() => StatusOf(_a).State == "paused", "the deletion to be held");
        Assert.Contains("does not carry this mount's mark", StatusOf(_a).Error, StringComparison.Ordinal);
        Assert.Equal(0, Volatile.Read(ref _deletes));
        Assert.Equal(1, VersionOf("f0.txt"));
    }

    [Fact]
    public async Task Losing_nearly_all_of_a_small_mount_is_held_even_below_the_minimum()
    {
        _a = await StartAsync("a");
        await UploadedAsync(_a, ("a.txt", TestDevice.Random(100, 1)), ("b.txt", TestDevice.Random(100, 2)), ("c.txt", TestDevice.Random(100, 3)), ("d.txt", TestDevice.Random(100, 4)));
        CountDeletes();

        foreach (var name in new[] { "a.txt", "b.txt", "c.txt", "d.txt" })
        {
            File.Delete(_a.PathOf(name));
        }

        await TestDevice.EventuallyAsync(() => StatusOf(_a).State == "paused", "the deletions to be held");
        Assert.Equal(0, Volatile.Read(ref _deletes));
        Assert.Equal(1, VersionOf("a.txt"));
    }

    [Fact]
    public async Task A_confirmation_releases_only_the_set_it_was_shown_and_two_confirmations_both_get_an_answer()
    {
        _a = await StartAsync("a", o => o.BulkDeleteMinimum = 3);
        var files = Enumerable.Range(0, 8).Select(i => ($"f{i}.txt", TestDevice.Random(100, i))).ToArray();
        await UploadedAsync(_a, files);
        CountDeletes();
        foreach (var i in Enumerable.Range(0, 5))
        {
            File.Delete(_a.PathOf($"f{i}.txt"));
        }

        await TestDevice.EventuallyAsync(() => StatusOf(_a).State == "paused", "the first set to be held");
        var first = HeldTokenOf(_a);

        // More goes missing: the held set changes, and the token shown for the first set no longer releases anything.
        File.Delete(_a.PathOf("f5.txt"));
        File.Delete(_a.PathOf("f6.txt"));
        // The two deletions can join the hold one at a time; the set to confirm is the one with both in it.
        await TestDevice.EventuallyAsync(
            () => HeldTokenOf(_a) != first && (StatusOf(_a).Error ?? string.Empty).StartsWith("7 files", StringComparison.Ordinal),
            "the held set to change to all seven");
        var refused = await Assert.ThrowsAsync<Drive.Sync.Engine.SyncRequestException>(
            () => _a.Daemon.ConfirmDeletesAsync("work", first, CancellationToken.None));
        Assert.Contains("changed", refused.Message, StringComparison.Ordinal);
        Assert.Equal(0, Volatile.Read(ref _deletes));
        Assert.Equal(1, VersionOf("f0.txt"));

        var second = HeldTokenOf(_a);
        var both = await Task.WhenAll(
            _a.Daemon.ConfirmDeletesAsync("work", second, CancellationToken.None),
            _a.Daemon.ConfirmDeletesAsync("work", second, CancellationToken.None)).WaitAsync(TimeSpan.FromSeconds(60));

        Assert.Equal(7, both.Sum());
        await TestDevice.EventuallyAsync(() => _server.Find(_mount.Id, "f6.txt") is null && _server.Find(_mount.Id, "f0.txt") is null, "the confirmed set deleted");
        Assert.Equal(1, VersionOf("f7.txt"));
    }

    [Fact]
    public async Task A_save_that_lands_while_an_upload_completes_is_uploaded_in_its_turn_and_never_marked_clean()
    {
        _a = await StartAsync("a");
        var first = TestDevice.Random(500, 1);
        var second = TestDevice.Random(700, 2);
        var saved = 0;
        _a.BeforeAdapterCall = (method, path, _) =>
        {
            if (method == "MarkCleanAsync" && path == "race.txt" && Interlocked.Exchange(ref saved, 1) == 0)
            {
                // The upload of the first save has committed; the second save lands just before it is recorded clean.
                File.WriteAllBytes(_a.PathOf("race.txt"), second);
            }

            return Task.CompletedTask;
        };
        await _a.StopDaemonAsync();
        await _a.StartDaemonAsync();
        await _a.Daemon.WaitUntilReadyAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(90));

        _a.Write("race.txt", first);

        await TestDevice.EventuallyAsync(() => VersionOf("race.txt") == 2, "the second save to be uploaded as the next version");
        Assert.Equal(second, _server.ReadFile(_mount.Id, "race.txt"));
        await _a.EventuallyStateAsync("race.txt", "hot");
    }

    // ---- the root going away while the daemon runs ----

    private async Task<(string, byte[])[]> ManyAsync(int count)
    {
        var files = Enumerable.Range(0, count).Select(i => ($"d{i % 4}/f{i}.txt", TestDevice.Random(64, 1000 + i))).ToArray();
        await UploadedAsync(_a, files);
        return files;
    }

    [Theory]
    [InlineData(6)]
    [InlineData(130)]
    public async Task A_running_mount_whose_folder_is_removed_deletes_nothing(int count)
    {
        _a = await StartAsync("a");
        var files = await ManyAsync(count);
        CountDeletes();
        var unavailable = new System.Collections.Concurrent.ConcurrentDictionary<string, byte>();
        _a.Adapters!.Latest!.OnState = (path, state) =>
        {
            if (state.Unavailable)
            {
                unavailable[path] = 0;
            }
        };

        Directory.Move(_a.Root, _a.Root + ".ejected");

        // The adapter's own scan posts nothing while the root is gone; a watcher may still report every file as
        // deleted. Report them the way it would, so the engine certainly looks.
        foreach (var (path, _) in files)
        {
            await _a.Adapters.Latest.Sink!.ReportAsync(new LocalEvent(LocalEventKind.Deleted, path), CancellationToken.None);
        }

        await TestDevice.EventuallyAsync(() => files.All(f => unavailable.ContainsKey(f.Item1)), "the engine to look and find every file unavailable");
        Assert.Equal(0, Volatile.Read(ref _deletes));
        Assert.Equal(0, StatusOf(_a).QueueDepth);

        Directory.Move(_a.Root + ".ejected", _a.Root);
        _a.Write(files[1].Item1, TestDevice.Random(32, 7));
        await TestDevice.EventuallyAsync(() => VersionOf(files[1].Item1) == 2, "syncing to carry on once the folder is back");
        Assert.Equal(0, Volatile.Read(ref _deletes));
        Assert.All(files, f => Assert.Equal(f.Item1 == files[1].Item1 ? 2 : 1, VersionOf(f.Item1)));
    }

    [Theory]
    [InlineData(6)]
    [InlineData(130)]
    public async Task A_running_mount_whose_folder_is_replaced_by_an_empty_one_holds_every_deletion(int count)
    {
        _a = await StartAsync("a");
        var files = await ManyAsync(count);
        CountDeletes();

        Directory.Move(_a.Root, _a.Root + ".old");
        Directory.CreateDirectory(_a.Root);

        await TestDevice.EventuallyAsync(() => StatusOf(_a).State == "paused", "the deletions to be held");
        Assert.Contains("does not carry this mount's mark", StatusOf(_a).Error, StringComparison.Ordinal);
        Assert.Equal(0, Volatile.Read(ref _deletes));
        Assert.All(files, f => Assert.Equal(1, VersionOf(f.Item1)));
    }

    [Theory]
    [InlineData(6)]
    [InlineData(130)]
    public async Task A_running_mount_whose_volume_stops_answering_deletes_nothing(int count)
    {
        if (OperatingSystem.IsWindows() || Environment.UserName == "root")
        {
            // Root reads every folder whatever its mode; the folder cannot be made unreadable to test it.
            return;
        }

        _a = await StartAsync("a");
        var files = await ManyAsync(count);
        CountDeletes();
        var unavailable = new System.Collections.Concurrent.ConcurrentDictionary<string, byte>();
        _a.Adapters!.Latest!.OnState = (path, state) =>
        {
            if (state.Unavailable)
            {
                unavailable[path] = 0;
            }
        };

        // The folder is still there but nothing in it can be read, as when a volume goes away under a mount point.
        File.SetUnixFileMode(_a.Root, UnixFileMode.None);
        try
        {
            foreach (var (path, _) in files)
            {
                await _a.Adapters.Latest.Sink!.ReportAsync(new LocalEvent(LocalEventKind.Deleted, path), CancellationToken.None);
            }

            await TestDevice.EventuallyAsync(() => files.All(f => unavailable.ContainsKey(f.Item1)), "the engine to look and find every file unavailable");
            Assert.Equal(0, Volatile.Read(ref _deletes));
            Assert.Equal(0, StatusOf(_a).QueueDepth);
        }
        finally
        {
            File.SetUnixFileMode(_a.Root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        _a.Write(files[1].Item1, TestDevice.Random(32, 7));
        await TestDevice.EventuallyAsync(() => VersionOf(files[1].Item1) == 2, "syncing to carry on once the folder answers again");
        Assert.Equal(0, Volatile.Read(ref _deletes));
        Assert.All(files, f => Assert.Equal(f.Item1 == files[1].Item1 ? 2 : 1, VersionOf(f.Item1)));
    }

    [Fact]
    public async Task A_restart_after_an_evict_stopped_with_the_file_moved_aside_puts_it_back_and_changes_nothing_on_the_server()
    {
        _a = await StartAsync("a");
        var content = TestDevice.Random(900, 9);
        await UploadedAsync(_a, ("e.txt", content));
        await _a.StopDaemonAsync();

        // What a kill between "move the old file aside" and "rename the placeholder in" leaves: the clean copy under a
        // private name, its journal row, and nothing at the path.
        var aside = ".drive-tmp-" + Guid.NewGuid().ToString("N");
        var info = new FileInfo(_a.PathOf("e.txt"));
        var (length, mtime) = (info.Length, info.LastWriteTimeUtc.Ticks);
        File.Move(_a.PathOf("e.txt"), _a.PathOf(aside));
        using (var index = new Drive.Sync.Folder.FolderIndex(Path.Combine(_a.StateDirectory, "mounts", _mount.Id.ToString(), "folder-index.db")))
        {
            index.AddAside(aside, "e.txt", length, mtime);
        }

        CountDeletes();
        var intents = _server.IntentsDeclared;
        await _a.RestartAsync();

        await _a.EventuallyStateAsync("e.txt", "hot");
        Assert.Equal(content, _a.Read("e.txt"));
        Assert.Equal(0, Volatile.Read(ref _deletes));
        Assert.Equal(intents, _server.IntentsDeclared);
        Assert.Equal(1, VersionOf("e.txt"));
        Assert.False(File.Exists(_a.PathOf(aside)));
    }

    [Fact]
    public async Task A_delete_waiting_for_the_write_gate_is_not_sent_when_the_root_goes_while_it_waits()
    {
        _a = await StartAsync("a", o => o.RootRecheckInterval = TimeSpan.FromSeconds(1));
        await UploadedAsync(_a, ("top.txt", TestDevice.Random(100, 3)), ("keep.txt", TestDevice.Random(100, 4)));
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gateHeld = 0;
        _server.Hook = async (_, call, ct) =>
        {
            if (call == "DeleteNodeAsync")
            {
                Interlocked.Increment(ref _deletes);
            }
            else if (call == "DeclareIntentsAsync" && Interlocked.Exchange(ref gateHeld, 1) == 0)
            {
                // The engine's write to the mount is in flight, and holds the gate until this returns.
                await release.Task.WaitAsync(ct);
            }
        };
        _a.Write("busy.txt", TestDevice.Random(100, 5));
        await TestDevice.EventuallyAsync(() => Volatile.Read(ref gateHeld) == 1, "the gate to be held by an upload");

        File.Delete(_a.PathOf("top.txt"));
        await TestDevice.EventuallyAsync(() => StatusOf(_a).QueueDepth >= 2, "the delete to be queued behind the held gate");
        // The folder loses its identity marker, which is how the engine tells a mount folder from a stand-in; the files stay.
        var marker = Path.Combine(_a.Root, ".drive-mount-id");
        var markerBytes = File.ReadAllBytes(marker);
        File.Delete(marker);
        release.SetResult();

        // The upload that held the gate finishes; the delete then has its turn, finds the root gone, and stays queued.
        await TestDevice.EventuallyAsync(
            () => Volatile.Read(ref _deletes) > 0 || (VersionOf("busy.txt") == 1 && StatusOf(_a).QueueDepth == 1),
            "the held upload to finish and the delete to have been refused",
            context: () => $"state {StatusOf(_a).State}, queue {StatusOf(_a).QueueDepth}, deletes {Volatile.Read(ref _deletes)}");
        Assert.Equal(0, Volatile.Read(ref _deletes));
        Assert.Equal(1, VersionOf("top.txt"));

        // The delete is waited out, not dropped: it goes once the root is back and vouches for it.
        File.WriteAllBytes(marker, markerBytes);
        await TestDevice.EventuallyAsync(() => _server.Find(_mount.Id, "top.txt") is null, "the delete to go once the root is back");
        Assert.Equal(1, VersionOf("keep.txt"));
    }
}

public sealed class ConflictNameTests
{
    private const string Tag = "conflict laptop 2026-12-02 1015";

    [Theory]
    [InlineData("report.docx")]
    [InlineData("a.0123456789012345678901234567890123456789012345678901234567890123456789012345678901234567890123456789012345678901234567890123456789012345678901234567890123456789012345678901234567890123456789012345678901234567890123456789012345678901234567890123456789012")]
    [InlineData("éééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééé.txt")]
    [InlineData(".hidden-with-a-long-name-0123456789012345678901234567890123456789012345678901234567890123456789012345678901234567890123456789012345678901234567890123456789012345678901234567890123456789012345678901234567890123456789012345678901234567890123456789")]
    public void A_conflict_name_always_fits_the_api_and_the_file_system(string name)
    {
        var conflict = Drive.Sync.Engine.MountEngine.ConflictName(name, Tag);

        Assert.True(conflict.Length <= DriveLimits.NodeNameMaxLength, $"{conflict.Length} characters");
        Assert.True(Encoding.UTF8.GetByteCount(conflict) <= 255, $"{Encoding.UTF8.GetByteCount(conflict)} bytes");
        Assert.Contains($"({Tag})", conflict, StringComparison.Ordinal);
        Assert.NotEqual(name, conflict);
    }

    [Fact]
    public void A_short_name_keeps_its_stem_and_extension()
    {
        Assert.Equal($"report ({Tag}).docx", Drive.Sync.Engine.MountEngine.ConflictName("report.docx", Tag));
    }

    [Fact]
    public void Different_counters_give_different_names_even_when_the_name_is_cut()
    {
        var name = "a." + new string('x', 250);

        var first = Drive.Sync.Engine.MountEngine.ConflictName(name, Tag);
        var second = Drive.Sync.Engine.MountEngine.ConflictName(name, Tag + " 2");

        Assert.NotEqual(first, second);
    }
}
