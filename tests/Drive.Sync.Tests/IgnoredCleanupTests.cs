using Drive.Sync.Rules;
using Drive.Sync.Tests.Fakes;

namespace Drive.Sync.Tests;

public sealed class IgnoredCleanupTests
{
    [Fact]
    public async Task Cleanup_is_opt_in_uses_the_mount_patterns_and_checks_descendants_even_without_access_times()
    {
        var server = new FakeDriveServer();
        var mount = server.CreateMount("cleanup");
        await using var device = await TestDevice.StartAsync(server, "a", adapterTweak: options => options.AccessTimes = false);
        await device.AttachAsync(mount, new RuleSet(IgnoreGlobs: ["node_modules", "*.cache", "build/"]));
        Task Sweep() => device.Daemon.RunColdSweepAsync("cleanup", CancellationToken.None);
        device.Write("src/node_modules/pkg/index.js", [1]);
        device.Write("active/node_modules/old.js", [2]);
        device.Write("active/node_modules/recent.js", [3]);
        device.Write("old.cache", [4]);
        device.Write("build", [4]);
        device.Write("keep.txt", [5]);
        await TestDevice.EventuallyAsync(() => device.StateOf("keep.txt") == "hot", "keep.txt uploaded");
        device.Clock.Advance(TimeSpan.FromDays(8));
        File.SetLastWriteTimeUtc(device.PathOf("active/node_modules/recent.js"), device.Clock.GetUtcNow().UtcDateTime);

        await Sweep();
        Assert.True(File.Exists(device.PathOf("old.cache")));
        device.Daemon.SetRules("cleanup", new RuleSet(DeleteIgnoredAfterDays: 7));
        await Sweep();
        Assert.False(Directory.Exists(device.PathOf("src/node_modules")));
        Assert.False(File.Exists(device.PathOf("old.cache")));
        Assert.True(File.Exists(device.PathOf("build")));
        Assert.True(File.Exists(device.PathOf("active/node_modules/old.js")));
        Assert.True(File.Exists(device.PathOf("active/node_modules/recent.js")));
        Assert.True(File.Exists(device.PathOf("keep.txt")));
        Assert.True(File.Exists(device.PathOf(".drive-mount-id")));
        device.Daemon.SetRules("cleanup", new RuleSet(DeleteIgnoredAfterDays: 0));
        device.Clock.Advance(TimeSpan.FromDays(8));
        await Sweep();
        Assert.True(File.Exists(device.PathOf("active/node_modules/old.js")));
    }

    [Fact]
    public async Task Cleanup_never_follows_links_or_removes_a_nested_mount()
    {
        var server = new FakeDriveServer();
        var mount = server.CreateMount("cleanup");
        // The clock jumps eight days immediately after setup. A delayed creation notice from
        // the real watcher would correctly defer this sweep before it can exercise link safety.
        await using var device = await TestDevice.StartAsync(server, "a", adapterTweak: DisableWatcher);
        await device.AttachAsync(mount, new RuleSet(DeleteIgnoredAfterDays: 7));
        var outside = Directory.CreateDirectory(Path.Combine(device.StateDirectory, "outside"));
        var target = Path.Combine(outside.FullName, "node_modules");
        Directory.CreateDirectory(target);
        File.WriteAllText(Path.Combine(target, "keep"), "outside");
        Directory.CreateSymbolicLink(device.PathOf("link"), outside.FullName);
        Directory.CreateDirectory(device.PathOf("node_modules"));
        Directory.CreateSymbolicLink(device.PathOf("node_modules/link"), target);
        device.Write("nested/node_modules/.drive-mount-id", [1]);
        device.Write("nested/node_modules/keep", [2]);
        device.Clock.Advance(TimeSpan.FromDays(8));
        await device.Daemon.RunColdSweepAsync("cleanup", CancellationToken.None);
        Assert.True(File.Exists(Path.Combine(target, "keep")));
        Assert.True(File.Exists(device.PathOf("nested/node_modules/keep")));
        Assert.False(Directory.Exists(device.PathOf("node_modules")));
    }

    [Fact]
    public async Task Concurrent_watcher_echoes_do_not_interrupt_removal()
    {
        var server = new FakeDriveServer();
        var mount = server.CreateMount("cleanup");
        await using var device = await TestDevice.StartAsync(server, "a", adapterTweak: options => options.UseWatcher = false);
        await device.AttachAsync(mount, new RuleSet(DeleteIgnoredAfterDays: 7));
        var paths = Enumerable.Range(0, 512).Select(i => $"node_modules/{i}.js").ToArray();
        foreach (var path in paths)
        {
            device.Write(path, [1]);
        }

        var engine = device.Daemon.EngineFor("cleanup");
        device.Clock.Advance(TimeSpan.FromDays(8));
        var unseen = paths.ToHashSet(StringComparer.Ordinal);
        engine.Steps = async (step, ct) =>
        {
            if (step == "cleanup:removed-batch")
            {
                var removed = unseen.Where(path => !device.Exists(path)).ToArray();
                await Task.WhenAll(removed.Select(path => Task.Run(() => engine.NoteRetentionChange(path), ct)));
                unseen.ExceptWith(removed);
            }
        };

        await device.Daemon.RunColdSweepAsync("cleanup", CancellationToken.None);
        Assert.False(device.Exists("node_modules"));
        Assert.Empty(unseen);
    }

    [Fact]
    public async Task Ignored_server_nodes_still_protect_unseen_local_edits()
    {
        var server = new FakeDriveServer();
        var mount = server.CreateMount("cleanup");
        await server.SeedFileAsync(mount.Id, "ignored.txt", [1, 2]);
        await using var device = await TestDevice.StartAsync(server, "a");
        device.Write("ignored.txt", [3, 4]);
        await device.AttachAsync(mount, new RuleSet(IgnoreGlobs: ["ignored.txt"], DeleteIgnoredAfterDays: 7));
        device.Clock.Advance(TimeSpan.FromDays(8));
        await device.Daemon.RunColdSweepAsync("cleanup", CancellationToken.None);
        Assert.Equal(new byte[] { 3, 4 }, device.Read("ignored.txt"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Cleanup_limits_pending_watcher_notices_without_counting_drained_echoes(bool overflow)
    {
        var server = new FakeDriveServer();
        var mount = server.CreateMount("cleanup");
        await using var device = await TestDevice.StartAsync(server, "a", adapterTweak: options =>
        {
            options.AccessTimes = false;
            options.UseWatcher = false;
            options.ScanInterval = TimeSpan.FromHours(1);
        });
        await device.AttachAsync(mount, new RuleSet(DeleteIgnoredAfterDays: 7));
        var paths = Enumerable.Range(0, 100).Select(i => $"node_modules/file-{i}.js").ToList();
        foreach (var path in paths)
        {
            device.Write(path, [1, 2]);
        }

        var engine = device.Daemon.EngineFor("cleanup");
        engine.RetentionNoticeLimit = 32;
        var reported = new HashSet<string>(StringComparer.Ordinal);
        engine.Steps = (step, _) =>
        {
            if (step == "cleanup:removed-batch")
            {
                foreach (var path in paths.Where(path => !device.Exists(path) && reported.Add(path)))
                {
                    engine.NoteRetentionChange(path);
                }

                if (overflow)
                {
                    engine.NoteRetentionChange("another-file.txt");
                }
            }

            return Task.CompletedTask;
        };

        device.Clock.Advance(TimeSpan.FromDays(8));
        await device.Daemon.RunColdSweepAsync("cleanup", CancellationToken.None);

        if (overflow)
        {
            Assert.Equal(engine.RetentionNoticeLimit, reported.Count);
            Assert.True(device.Exists("node_modules"));
        }
        else
        {
            Assert.Equal(paths.Count, reported.Count);
            Assert.False(device.Exists("node_modules"));
        }
    }

    [Theory]
    [InlineData("unrelated feed change", true)]
    [InlineData("same project feed change", false)]
    [InlineData("watcher lost events", false)]
    public async Task Batched_cleanup_responds_to_changes_that_affect_its_project(string change, bool finish)
    {
        var server = new FakeDriveServer();
        var mount = server.CreateMount("cleanup");
        await server.SeedFileAsync(mount.Id, "project/package.json", [1, 2]);
        await using var device = await TestDevice.StartAsync(server, "a", adapterTweak: DisableWatcher);
        await device.AttachAsync(mount, new RuleSet(DeleteIgnoredAfterDays: 7));
        for (var i = 0; i < 64; i++)
        {
            device.Write($"project/node_modules/{i}.js", [1]);
        }

        var engine = device.Daemon.EngineFor("cleanup");
        engine.Steps = async (step, _) =>
        {
            if (step != "cleanup:removed-batch")
            {
                return;
            }

            engine.Steps = null;
            if (change == "watcher lost events")
            {
                engine.RetentionEventsLost();
                return;
            }

            var path = change == "same project feed change" ? "project/new.txt" : "another/new.txt";
            await server.SeedFileAsync(mount.Id, path, [3, 4]);
            await TestDevice.EventuallyAsync(() => device.StateOf(path) == "placeholder", "concurrent feed applied");
        };

        device.Clock.Advance(TimeSpan.FromDays(8));
        await device.Daemon.RunColdSweepAsync("cleanup", CancellationToken.None);

        Assert.Equal(!finish, device.Exists("project/node_modules"));
        if (!finish)
        {
            Assert.Equal(32, Directory.GetFiles(device.PathOf("project/node_modules")).Length);
        }
    }

    [Fact]
    public async Task Linked_mount_roots_are_supported_and_retargeting_stops_cleanup()
    {
        var server = new FakeDriveServer();
        var mount = server.CreateMount("cleanup");
        await server.SeedFileAsync(mount.Id, "old.txt", [1, 2]);
        await using var device = await TestDevice.StartAsync(server, "a", adapterTweak: options =>
        {
            DisableWatcher(options);
            options.AccessTimes = true;
        });
        var original = Path.Combine(device.Home, "original");
        var other = Path.Combine(device.Home, "other");
        Directory.CreateDirectory(original);
        Directory.CreateDirectory(Path.Combine(other, "node_modules"));
        Directory.Delete(device.Root);
        Directory.CreateSymbolicLink(device.Root, original);
        await device.AttachAsync(mount, new RuleSet(ColdAfterDays: 7, DeleteIgnoredAfterDays: 7));
        await device.Daemon.PullAsync(null, device.PathOf("old.txt"), true, CancellationToken.None);
        device.Write("small/node_modules/old.js", [1]);
        for (var i = 0; i < 64; i++)
        {
            device.Write($"z/node_modules/{i}.js", [1]);
        }

        await File.WriteAllTextAsync(Path.Combine(other, "node_modules", "keep"), "alternate");
        device.Clock.Advance(TimeSpan.FromDays(8));
        var engine = device.Daemon.EngineFor("cleanup");
        engine.Steps = (step, _) =>
        {
            var remaining = Path.Combine(original, "z", "node_modules");
            if (step == "cleanup:removed-batch" && Directory.GetFiles(remaining).Length == 32)
            {
                Directory.Delete(device.Root);
                Directory.CreateSymbolicLink(device.Root, other);
            }

            return Task.CompletedTask;
        };

        Assert.Equal(1, await device.Daemon.RunColdSweepAsync("cleanup", CancellationToken.None));
        Assert.False(Directory.Exists(Path.Combine(original, "small", "node_modules")));
        Assert.Equal(32, Directory.GetFiles(Path.Combine(original, "z", "node_modules")).Length);
        Assert.Equal("alternate", await File.ReadAllTextAsync(Path.Combine(other, "node_modules", "keep")));
    }

    [Theory]
    [InlineData("file")]
    [InlineData("directory")]
    [InlineData("symlink")]
    public void Checked_removal_restores_a_replacement(string kind)
    {
        using var local = new CleanupDirectory();
        var fs = new Drive.Sync.Folder.FolderFs(local.Root);
        var path = fs.FullPath("item");
        var expected = CreateEntry(path, kind, "original");
        fs.BeforeChange = _ =>
        {
            MoveEntry(path, fs.FullPath("kept"), kind);
            CreateEntry(path, kind, "replacement");
        };

        Assert.False(fs.RemoveIgnoredChecked("item", Drive.Sync.Folder.FolderFs.IgnoredRecoveryName("item"), expected));
        Assert.Equal("replacement", ReadEntry(path, kind));
        Assert.Equal("original", ReadEntry(fs.FullPath("kept"), kind));
    }

    [Fact]
    public async Task A_visible_recovery_copy_survives_future_ignored_cleanup()
    {
        var server = new FakeDriveServer();
        var mount = server.CreateMount("cleanup");
        await using var device = await TestDevice.StartAsync(server, "a", adapterTweak: DisableWatcher);
        await device.AttachAsync(mount, new RuleSet(DeleteIgnoredAfterDays: 7));
        device.Write("node_modules/item", [1]);
        var fs = new Drive.Sync.Folder.FolderFs(device.Root);
        var original = "node_modules/item";
        var recoveryName = Drive.Sync.Folder.FolderFs.IgnoredRecoveryName("item");
        var recovery = $"node_modules/{recoveryName}";
        var expected = Assert.IsType<Drive.Sync.Folder.FsIdentity>(Drive.Sync.Folder.FolderFs.EntryId(fs.FullPath(original)));
        fs.BeforeChange = _ =>
        {
            File.Move(fs.FullPath(original), fs.FullPath("kept"));
            device.Write(original, [2]);
        };
        fs.AfterDisplace = _ => device.Write(original, [3]);

        Assert.False(fs.RemoveIgnoredChecked(original, recovery, expected));
        device.Clock.Advance(TimeSpan.FromDays(8));
        await device.Daemon.RunColdSweepAsync("cleanup", CancellationToken.None);
        Assert.Equal(new byte[] { 2 }, device.Read(recovery));
        Assert.Equal(new byte[] { 3 }, device.Read(original));
    }

    private static Drive.Sync.Folder.FsIdentity CreateEntry(string path, string kind, string content)
    {
        switch (kind)
        {
            case "file":
                File.WriteAllText(path, content);
                break;
            case "directory":
                Directory.CreateDirectory(path);
                File.WriteAllText(Path.Combine(path, "content"), content);
                break;
            case "symlink":
                File.CreateSymbolicLink(path, content);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(kind));
        }

        return Assert.IsType<Drive.Sync.Folder.FsIdentity>(Drive.Sync.Folder.FolderFs.EntryId(path));
    }

    private static void MoveEntry(string source, string destination, string kind)
    {
        if (kind == "directory")
        {
            Directory.Move(source, destination);
        }
        else
        {
            File.Move(source, destination);
        }
    }

    private static string? ReadEntry(string path, string kind) => kind switch
    {
        "file" => File.ReadAllText(path),
        "directory" => File.ReadAllText(Path.Combine(path, "content")),
        "symlink" => new FileInfo(path).LinkTarget,
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    private sealed class CleanupDirectory : IDisposable
    {
        public string Root { get; } = Directory.CreateTempSubdirectory("drive-cleanup-").FullName;

        public void Dispose() => Directory.Delete(Root, recursive: true);
    }

    private static void DisableWatcher(Drive.Sync.Folder.FolderAdapterOptions options)
    {
        options.AccessTimes = false;
        options.UseWatcher = false;
        options.ScanInterval = TimeSpan.FromHours(1);
    }

    [Fact]
    public async Task Status_tracks_the_local_length_before_upload()
    {
        var server = new FakeDriveServer();
        var mount = server.CreateMount("sizes");
        await using var device = await TestDevice.StartAsync(server, "a");
        await device.AttachAsync(mount);
        // Keep uploads waiting for the file to settle while the watcher can still report changes.
        var future = device.Clock.GetUtcNow().UtcDateTime.AddHours(1);
        device.Write("new.txt", [1, 2, 3]);
        File.SetLastWriteTimeUtc(device.PathOf("new.txt"), future);
        await TestDevice.EventuallyAsync(() => device.Daemon.GetStatus("sizes", null).Mounts[0].LocalBytes == 3, "initial size");
        device.Write("new.txt", [1, 2, 3, 4]);
        File.SetLastWriteTimeUtc(device.PathOf("new.txt"), future);
        await TestDevice.EventuallyAsync(() => device.Daemon.GetStatus("sizes", null).Mounts[0].LocalBytes == 4, "edited size");
        Assert.Equal("dirty", device.StateOf("new.txt"));
    }
}
