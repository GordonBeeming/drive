using Drive.Sync.Folder;
using Drive.Sync.Platform;
using Drive.Sync.Rules;
using Drive.Sync.Tests.Fakes;

namespace Drive.Sync.Tests;

public sealed class ProjectRetentionTests
{
    [Fact]
    public async Task A_cold_open_and_real_downloads_renew_the_enclosing_project_only()
    {
        var server = new FakeDriveServer();
        var mount = server.CreateMount("projects");
        foreach (var path in new[]
        {
            "a/README.md", "a/pkg/package.json", "a/pkg/code.cs",
            "a/excluded/.nopull", "a/excluded/loose.cs", "other/.git", "other/code.cs", "loose.txt",
        })
        {
            await server.SeedFileAsync(mount.Id, path, [1, 2]);
        }

        await using var device = await TestDevice.StartAsync(server, "a", adapterTweak: NoAccess);
        Directory.CreateDirectory(device.PathOf("a/.git"));
        await device.AttachAsync(mount, new RuleSet(IgnoreGlobs: [".git", ".DS_Store"], NoPullMarkers: [".nopull"]));

        await PullAsync(device, "a/pkg");
        await PullAsync(device, "a/excluded/loose.cs");
        await PullAsync(device, "other");
        await PullAsync(device, "loose.txt");
        await WaitForIdleAsync(device);
        device.Clock.Advance(TimeSpan.FromDays(31));

        Assert.Equal("placeholder", device.StateOf("a/README.md"));
        await PullAsync(device, "a/README.md");
        await WaitForIdleAsync(device);
        await server.SeedFileAsync(mount.Id, "other/new.md", [3]);
        await TestDevice.EventuallyAsync(() => device.StateOf("other/new.md") == "placeholder", "feed-only file");
        await SweepAsync(device);

        Assert.Equal("hot", device.StateOf("a/README.md"));
        Assert.Equal("hot", device.StateOf("a/pkg/code.cs"));
        Assert.Equal("placeholder", device.StateOf("other/code.cs"));
        Assert.Equal("hot", device.StateOf("a/excluded/loose.cs"));
        Assert.Equal("hot", device.StateOf("loose.txt"));

        device.Clock.Advance(TimeSpan.FromDays(31));
        device.Write("a/.DS_Store", [3]);
        File.SetLastWriteTimeUtc(device.PathOf("a/.DS_Store"), device.Clock.GetUtcNow().UtcDateTime);
        await SweepAsync(device);
        Assert.Equal("placeholder", device.StateOf("a/README.md"));
        Assert.Equal("placeholder", device.StateOf("a/pkg/code.cs"));

        await PullAsync(device, "a/pkg/code.cs");
        await WaitForIdleAsync(device);
        Assert.Equal("hot", device.StateOf("a/pkg/code.cs"));
        Assert.Equal("placeholder", device.StateOf("a/README.md"));
    }

    [Fact]
    public async Task An_ancestor_pull_renews_already_local_files_in_each_project_across_restart()
    {
        var server = new FakeDriveServer();
        var mount = server.CreateMount("projects");
        foreach (var path in new[] { "a/package.json", "a/code.cs", "b/package.json", "b/code.cs" })
        {
            await server.SeedFileAsync(mount.Id, path, [1, 2]);
        }

        await using var device = await TestDevice.StartAsync(server, "a", adapterTweak: NoAccess);
        await device.AttachAsync(mount);
        await PullAsync(device, "");
        await WaitForIdleAsync(device);
        device.Clock.Advance(TimeSpan.FromDays(29));
        await PullAsync(device, "");
        await device.RestartAsync();
        device.Clock.Advance(TimeSpan.FromDays(2));

        Assert.Equal(0, await SweepAsync(device));
        Assert.Equal("hot", device.StateOf("a/code.cs"));
        Assert.Equal("hot", device.StateOf("b/code.cs"));
        device.Clock.Advance(TimeSpan.FromDays(29));
        Assert.Equal(4, await SweepAsync(device));
    }

    [Fact]
    public async Task A_recent_ignored_write_protects_its_project_but_neither_another_project_nor_unmarked_cleanup()
    {
        var server = new FakeDriveServer();
        var mount = server.CreateMount("projects");
        foreach (var path in new[] { "a/README.md", "a/old.cs", "b/package.json", "b/code.cs" })
        {
            await server.SeedFileAsync(mount.Id, path, [1, 2]);
        }

        await using var device = await TestDevice.StartAsync(server, "a", adapterTweak: NoAccess);
        Directory.CreateDirectory(device.PathOf("a/.git"));
        await device.AttachAsync(mount, new RuleSet(IgnoreGlobs: [".git", "node_modules", ".DS_Store"], ColdAfterDays: 7, DeleteIgnoredAfterDays: 7));
        await PullAsync(device, "");
        await WaitForIdleAsync(device);
        device.Write("a/node_modules/dep/package.json", [7]);
        device.Write("b/node_modules/dep/package.json", [7]);
        device.Write("loose/node_modules/dep/package.json", [7]);
        device.Clock.Advance(TimeSpan.FromDays(8));
        device.Write("a/node_modules/dep/recent", [8]);
        File.SetLastWriteTimeUtc(device.PathOf("a/node_modules/dep/recent"), device.Clock.GetUtcNow().UtcDateTime);

        await SweepAsync(device);
        Assert.Equal("hot", device.StateOf("a/old.cs"));
        Assert.Equal("placeholder", device.StateOf("b/code.cs"));
        Assert.True(device.Exists("a/node_modules/dep/package.json"));
        Assert.False(device.Exists("b/node_modules"));
        Assert.False(device.Exists("loose/node_modules"));

        device.Clock.Advance(TimeSpan.FromDays(8));
        await SweepAsync(device);
        Assert.Equal("placeholder", device.StateOf("a/old.cs"));
        Assert.False(device.Exists("a/node_modules"));
        Assert.True(device.Exists("a/.git"));
    }

    [Fact]
    public async Task Reliable_access_to_one_member_protects_siblings_and_an_unknown_probe_defers_every_action()
    {
        var server = new FakeDriveServer();
        var mount = server.CreateMount("projects");
        foreach (var path in new[] { "a/package.json", "a/old.cs", "a/read.txt", "b/package.json", "b/old.cs" })
        {
            await server.SeedFileAsync(mount.Id, path, [1, 2]);
        }

        await using var device = await TestDevice.StartAsync(server, "a", adapterTweak: options =>
        {
            NoAccess(options);
            options.AccessTimes = true;
        });
        await device.AttachAsync(mount, new RuleSet(ColdAfterDays: 7, DeleteIgnoredAfterDays: 7));
        await PullAsync(device, "");
        await WaitForIdleAsync(device);
        device.Write("a/node_modules/old.js", [1]);
        device.Write("b/node_modules/old.js", [1]);
        device.Clock.Advance(TimeSpan.FromDays(8));
        File.SetLastAccessTimeUtc(device.PathOf("a/read.txt"), device.Clock.GetUtcNow().UtcDateTime);

        var adapter = device.Adapters?.Latest ?? throw new InvalidOperationException("No adapter.");
        // A real read leaves ctime alone. Accept the metadata change from setting atime by hand.
        var state = await adapter.GetStateAsync("a/read.txt", CancellationToken.None);
        Assert.True(await adapter.MarkCleanAsync("a/read.txt", Drive.Contracts.ContentHash.Compute([1, 2]), state.Generation, CancellationToken.None));
        adapter.AccessProbeUnavailable = true;
        Assert.Equal(0, await SweepAsync(device));
        Assert.True(device.Exists("b/node_modules"));

        adapter.AccessProbeUnavailable = false;
        await SweepAsync(device);
        Assert.Equal("hot", device.StateOf("a/old.cs"));
        Assert.True(device.Exists("a/node_modules"));
        Assert.Equal("placeholder", device.StateOf("b/old.cs"));
        Assert.False(device.Exists("b/node_modules"));
    }

    [Fact]
    public async Task An_edit_observed_during_eviction_protects_the_entire_project_in_that_pass()
    {
        var server = new FakeDriveServer();
        var mount = server.CreateMount("projects");
        foreach (var path in new[] { "a/package.json", "a/code.cs", "a/z-last.cs", "b/package.json", "b/code.cs" })
        {
            await server.SeedFileAsync(mount.Id, path, [1, 2]);
        }

        await using var device = await TestDevice.StartAsync(server, "a", adapterTweak: NoAccess);
        await device.AttachAsync(mount, new RuleSet(ColdAfterDays: 7, DeleteIgnoredAfterDays: 7));
        await PullAsync(device, "");
        await WaitForIdleAsync(device);
        device.Write("a/node_modules/old.js", [1]);
        device.Clock.Advance(TimeSpan.FromDays(8));
        var sink = device.Adapters?.Latest?.Sink ?? throw new InvalidOperationException("No adapter event sink.");
        var reported = 0;
        device.BeforeAdapterCall = async (method, path, ct) =>
        {
            if (method == nameof(IPlatformAdapter.GetStateAsync) && path == "a/code.cs" && Interlocked.Exchange(ref reported, 1) == 0)
            {
                device.Write("a/z-last.cs", [3, 4, 5]);
                await sink.ReportAsync(new LocalEvent(LocalEventKind.Modified, "a/z-last.cs"), ct);
            }
        };

        await SweepAsync(device);
        Assert.Equal("hot", device.StateOf("a/code.cs"));
        Assert.Equal("hot", device.StateOf("a/package.json"));
        Assert.True(device.Exists("a/node_modules"));
        Assert.Equal("placeholder", device.StateOf("b/code.cs"));
    }

    [Fact]
    public async Task A_guarded_eviction_refusing_a_save_blocks_siblings_and_cleanup()
    {
        var server = new FakeDriveServer();
        var mount = server.CreateMount("projects");
        await server.SeedFileAsync(mount.Id, "a/package.json", [1]);
        await server.SeedFileAsync(mount.Id, "a/code.cs", [2]);
        await using var device = await TestDevice.StartAsync(server, "a", adapterTweak: NoAccess);
        await device.AttachAsync(mount, new RuleSet(ColdAfterDays: 7, DeleteIgnoredAfterDays: 7));
        await PullAsync(device, "a");
        await WaitForIdleAsync(device);
        device.Write("a/node_modules/old.js", [3]);
        device.Clock.Advance(TimeSpan.FromDays(8));
        var refused = false;
        device.BeforeAdapterCall = (method, path, _) =>
        {
            if (method == nameof(IPlatformAdapter.EvictAsync) && path == "a/code.cs")
            {
                refused = true;
                throw new ConcurrentEditException(path);
            }

            return Task.CompletedTask;
        };

        Assert.Equal(0, await SweepAsync(device));
        Assert.True(refused);
        Assert.Equal("hot", device.StateOf("a/package.json"));
        Assert.True(device.Exists("a/node_modules/old.js"));
    }

    [Fact]
    public async Task A_write_into_a_placeholder_protects_its_project_before_watcher_delivery()
    {
        var server = new FakeDriveServer();
        var mount = server.CreateMount("projects");
        await server.SeedFileAsync(mount.Id, "a/package.json", [1]);
        await server.SeedFileAsync(mount.Id, "a/src/code.cs", [2]);
        await using var device = await TestDevice.StartAsync(server, "a", adapterTweak: NoAccess);
        await device.AttachAsync(mount, new RuleSet(ColdAfterDays: 7, DeleteIgnoredAfterDays: 7));
        await PullAsync(device, "a/src");
        await WaitForIdleAsync(device);
        device.Write("a/node_modules/old.js", [3]);
        device.Clock.Advance(TimeSpan.FromDays(8));
        Assert.Equal("placeholder", device.StateOf("a/package.json"));
        device.Write("a/package.json", [4, 5]);
        Assert.Equal(0, await SweepAsync(device));
        Assert.Equal("hot", device.StateOf("a/src/code.cs"));
        Assert.True(device.Exists("a/node_modules/old.js"));
    }

    [Fact]
    public async Task Unignoring_identical_local_content_starts_a_fresh_project_interval()
    {
        var server = new FakeDriveServer();
        var mount = server.CreateMount("projects");
        await server.SeedFileAsync(mount.Id, "a/package.json", [1]);
        await server.SeedFileAsync(mount.Id, "a/code.cs", [2]);
        await using var device = await TestDevice.StartAsync(server, "a", adapterTweak: NoAccess);
        await device.AttachAsync(mount, new RuleSet(IgnoreGlobs: ["code.cs"], ColdAfterDays: 7));
        device.Write("a/code.cs", [2]);
        device.Clock.Advance(TimeSpan.FromDays(8));
        device.Daemon.SetRules("projects", new RuleSet(IgnoreGlobs: []));
        await device.EventuallyStateAsync("a/code.cs", "hot");
        await WaitForIdleAsync(device);
        Assert.Equal(0, await SweepAsync(device));
        Assert.Equal("hot", device.StateOf("a/code.cs"));
    }

    [Fact]
    public async Task Startup_scanning_defers_automatic_eviction_and_ignored_cleanup()
    {
        var server = new FakeDriveServer();
        var mount = server.CreateMount("projects");
        await server.SeedFileAsync(mount.Id, "a/package.json", [1, 2]);
        await server.SeedFileAsync(mount.Id, "a/code.cs", [1, 2]);
        await using var device = await TestDevice.StartAsync(server, "a", adapterTweak: NoAccess);
        await device.AttachAsync(mount, new RuleSet(ColdAfterDays: 7, DeleteIgnoredAfterDays: 7));
        await PullAsync(device, "a");
        await WaitForIdleAsync(device);
        device.Write("a/node_modules/old.js", [1]);
        await device.StopDaemonAsync();
        device.Clock.Advance(TimeSpan.FromDays(8));

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        device.BeforeAdapterCall = (method, path, ct) =>
        {
            if (method == nameof(IPlatformAdapter.EnumerateAsync) && path.Length == 0)
            {
                entered.TrySetResult();
                return finish.Task.WaitAsync(ct);
            }

            return Task.CompletedTask;
        };

        await device.StartDaemonAsync();
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.Equal(0, await SweepAsync(device).WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal("hot", device.StateOf("a/code.cs"));
            Assert.True(device.Exists("a/node_modules"));
        }
        finally
        {
            finish.TrySetResult();
        }

        await device.Daemon.WaitUntilReadyAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(2, await SweepAsync(device));
        Assert.False(device.Exists("a/node_modules"));
    }

    [Fact]
    public async Task Cleanup_leaves_an_ignored_tree_with_hard_links_intact()
    {
        var server = new FakeDriveServer();
        var mount = server.CreateMount("projects");
        await using var device = await TestDevice.StartAsync(server, "a", adapterTweak: NoAccess);
        await device.AttachAsync(mount, new RuleSet(DeleteIgnoredAfterDays: 7));
        var outside = Path.Combine(device.Home, "original");
        await File.WriteAllTextAsync(outside, "shared");
        Directory.CreateDirectory(device.PathOf("node_modules"));
        var link = device.PathOf("node_modules/link");
        var start = new System.Diagnostics.ProcessStartInfo("/bin/ln")
        {
            ArgumentList = { outside, link },
            RedirectStandardError = true,
        };
        using var process = System.Diagnostics.Process.Start(start) ?? throw new InvalidOperationException("Could not start ln.");
        await process.WaitForExitAsync();
        Assert.True(process.ExitCode == 0, await process.StandardError.ReadToEndAsync());

        device.Clock.Advance(TimeSpan.FromDays(8));
        await SweepAsync(device);
        Assert.Equal("shared", await File.ReadAllTextAsync(link));
        Assert.Equal("shared", await File.ReadAllTextAsync(outside));
    }

    [Fact]
    public async Task Eviction_only_pass_skips_disk_walks_until_needed_and_scopes_them_to_candidate_projects()
    {
        var server = new FakeDriveServer();
        var mount = server.CreateMount("projects");
        foreach (var path in new[] { "a/package.json", "a/old.cs", "b/package.json", "b/src/untouched.cs" })
        {
            await server.SeedFileAsync(mount.Id, path, [1, 2]);
        }

        await using var device = await TestDevice.StartAsync(server, "a", adapterTweak: NoAccess);
        await device.AttachAsync(mount);
        var adapter = device.Adapters?.Latest ?? throw new InvalidOperationException("No adapter.");
        var inspected = new List<string>();
        adapter.OnMaintenanceInspection = inspected.Add;
        await SweepAsync(device);
        Assert.Empty(inspected);

        await PullAsync(device, "a");
        await WaitForIdleAsync(device);
        await SweepAsync(device);
        Assert.Empty(inspected);

        device.Clock.Advance(TimeSpan.FromDays(31));
        Assert.Equal(2, await SweepAsync(device));
        Assert.DoesNotContain(inspected, path => path.StartsWith(device.PathOf("b") + Path.DirectorySeparatorChar, StringComparison.Ordinal));
    }

    private static void NoAccess(FolderAdapterOptions options)
    {
        options.AccessTimes = false;
        options.UseWatcher = false;
        options.ScanInterval = TimeSpan.FromHours(1);
    }

    private static Task PullAsync(TestDevice device, string path) =>
        device.Daemon.PullAsync(null, device.PathOf(path), true, CancellationToken.None);

    private static Task WaitForIdleAsync(TestDevice device) =>
        TestDevice.EventuallyAsync(() => device.Daemon.GetStatus(null, null).Mounts[0].QueueDepth == 0, "download queue empty");

    private static Task<int> SweepAsync(TestDevice device) => device.Daemon.RunColdSweepAsync("projects", CancellationToken.None);
}
