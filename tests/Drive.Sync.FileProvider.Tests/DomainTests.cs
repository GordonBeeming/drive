using System.Diagnostics;
using Drive.Contracts;
using Drive.Sync.FileProvider.Catalog;
using Drive.Sync.FileProvider.Host;
using Drive.Sync.FileProvider.Tests.Support;
using Drive.Sync.FileProvider.Wire;
using Drive.Sync.Engine;
using Drive.Sync.Platform;
using Drive.Sync.Tests.Fakes;

namespace Drive.Sync.FileProvider.Tests;

public sealed class DomainTests(Xunit.Abstractions.ITestOutputHelper output) : IAsyncLifetime
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "fm" + Guid.NewGuid().ToString("N")[..8]);
    private readonly FakeDriveServer _server = new();
    private readonly DeviceId _device = DeviceId.New();
    private FakeSystem _system = null!;
    private FileProviderAdapterFactory _factory = null!;
    private SyncDaemon _daemon = null!;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_root);
        _system = new FakeSystem(_root);
        _factory = FileProviderAdapterFactory.ForTesting(
            new FileProviderOptions { GroupContainer = _system.SocketDirectory, WatchDomainFolder = false, PollInterval = TimeSpan.FromHours(1) },
            _system, _system);
        _daemon = new SyncDaemon(
            _server.CreateClient(_device), _factory,
            new DriveSyncOptions { StateDirectory = Path.Combine(_root, "s"), DeviceName = "mac", DeviceId = _device, QuietPeriod = TimeSpan.FromMilliseconds(100) });
        await _daemon.StartAsync(CancellationToken.None);
    }

    public async Task DisposeAsync()
    {
        await _daemon.DisposeAsync();
        await _factory.DisposeAsync();
        Directory.Delete(_root, recursive: true);
    }

    private string StateOf(Drive.Contracts.Mounts.MountInfo mount) => Path.Combine(_root, "s", "mounts", mount.Id.ToString());

    private async Task RestartDaemonAsync(DriveSyncOptions? options = null)
    {
        await _daemon.DisposeAsync();
        await _factory.DisposeAsync();
        _factory = FileProviderAdapterFactory.ForTesting(
            new FileProviderOptions { GroupContainer = _system.SocketDirectory, WatchDomainFolder = false, PollInterval = TimeSpan.FromHours(1) },
            _system, _system);
        _daemon = new SyncDaemon(
            _server.CreateClient(_device), _factory,
            options ?? new DriveSyncOptions
            {
                StateDirectory = Path.Combine(_root, "s"), DeviceName = "mac", DeviceId = _device,
                QuietPeriod = TimeSpan.FromMilliseconds(100),
            });
        await _daemon.StartAsync(CancellationToken.None);
    }

    [Fact]
    public async Task Startup_recovery_recognises_only_the_file_provider_domain_codes_and_exposes_safe_guidance()
    {
        var mount = _server.CreateMount("Recovery");
        await _daemon.AttachAsync(mount.Id.ToString(), Path.Combine(_root, "recovery"), null, CancellationToken.None);
        var recovery = Assert.IsAssignableFrom<IPlatformAdapterStartupRecovery>(_factory.LastAdapter);
        var consent = new InvalidOperationException("outer", new Exception("Error Domain=NSFileProviderErrorDomain Code=-2001"));
        var unrelated = new Exception("Error Domain=NSFileProviderErrorDomain Code=-20010");
        var guidance = recovery.StartupFailureMessage(consent, initialAttach: false);

        Assert.True(recovery.IsKnownStartupFailure(consent));
        Assert.True(recovery.IsRetryableStartupFailure(consent));
        Assert.Contains("System Settings", guidance, StringComparison.Ordinal);
        Assert.Contains("retry automatically", guidance, StringComparison.Ordinal);
        Assert.False(recovery.IsKnownStartupFailure(unrelated));
        Assert.False(recovery.IsRetryableStartupFailure(unrelated));

        var firstAttachGuidance = recovery.StartupFailureMessage(consent, initialAttach: true);
        Assert.Contains("run 'drive mount attach' again", firstAttachGuidance, StringComparison.Ordinal);
        Assert.DoesNotContain("retry automatically", firstAttachGuidance, StringComparison.Ordinal);

        var restoreFailure = new Exception("Error Domain=NSFileProviderErrorDomain Code=-2004");
        Assert.True(recovery.IsKnownStartupFailure(restoreFailure));
        Assert.False(recovery.IsRetryableStartupFailure(restoreFailure));
        Assert.Contains("version conflict", recovery.StartupFailureMessage(restoreFailure, initialAttach: true), StringComparison.Ordinal);

        Assert.DoesNotContain("retry automatically", recovery.StartupFailureMessage(restoreFailure, initialAttach: false), StringComparison.Ordinal);
        var disabled = new Exception("the folder did not appear: Error Domain=NSFileProviderErrorDomain Code=-2011");
        Assert.Contains("System Settings", recovery.StartupFailureMessage(disabled, initialAttach: false), StringComparison.Ordinal);
        Assert.True(recovery.IsUserActionRequired(disabled));
        Assert.False(recovery.IsUserActionRequired(new Exception("Error Domain=NSFileProviderErrorDomain Code=-2012")));

        var versionFailure = new Exception("Error Domain=NSFileProviderErrorDomain Code=-2014");
        Assert.True(recovery.IsRetryableStartupFailure(versionFailure));
        Assert.Contains("extension", recovery.StartupFailureMessage(versionFailure, initialAttach: false), StringComparison.Ordinal);

        var folderNotReady = new HostDomainFolderUnavailableException();
        Assert.True(recovery.IsKnownStartupFailure(folderNotReady));
        Assert.True(recovery.IsRetryableStartupFailure(folderNotReady));
        Assert.DoesNotContain("not created", recovery.StartupFailureMessage(folderNotReady, initialAttach: false), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_restored_attachment_retries_transient_helper_failure_until_its_domain_is_ready()
    {
        var mount = _server.CreateMount("Recover after restart");
        await _daemon.AttachAsync(mount.Id.ToString(), Path.Combine(_root, "restored"), null, CancellationToken.None);
        var attemptsBeforeRestart = _system.AddDomainAttempts;
        _system.AddDomainFailuresRemaining = 1;
        await RestartDaemonAsync();

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Assert.Equal("starting", Assert.Single(_daemon.GetStatus(null, null).Mounts).State);
        await _daemon.WaitUntilReadyAsync(timeout.Token);

        Assert.Equal(attemptsBeforeRestart + 2, _system.AddDomainAttempts);
        Assert.Equal("ready", Assert.Single(_daemon.GetStatus(null, null).Mounts).State);
    }

    [Fact]
    public async Task A_timed_out_add_queues_cleanup_before_reattach_even_without_a_folder_path()
    {
        _system.HangOnAddDomain = true;
        _system.HangOnRemoveDomain = true;
        await RestartDaemonAsync(new DriveSyncOptions
        {
            StateDirectory = Path.Combine(_root, "s"), DeviceName = "mac", DeviceId = _device,
            QuietPeriod = TimeSpan.FromMilliseconds(100),
            InitialAttachTimeout = TimeSpan.FromMilliseconds(80),
            BackoffInitial = TimeSpan.FromMilliseconds(5),
            BackoffCap = TimeSpan.FromMilliseconds(10),
        });
        var mount = _server.CreateMount("First attach");

        var elapsed = Stopwatch.StartNew();
        var attach = _daemon.AttachAsync(mount.Id.ToString(), Path.Combine(_root, "first"), null, CancellationToken.None);
        var failure = await Assert.ThrowsAsync<SyncRequestException>(() => attach.WaitAsync(TimeSpan.FromSeconds(15)));

        Assert.Contains("run 'drive mount attach' again", failure.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("retry automatically", failure.Message, StringComparison.Ordinal);
        Assert.True(elapsed.Elapsed < TimeSpan.FromSeconds(10), $"Attach rollback took {elapsed.Elapsed}.");
        Assert.Empty(_daemon.GetStatus(null, null).Mounts);
        Assert.Equal(1, _system.RemoveDomainAttempts);
        _system.HangOnAddDomain = false;
        _system.HangOnRemoveDomain = false;
        await _daemon.AttachAsync(mount.Id.ToString(), Path.Combine(_root, "first"), null, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal("ready", Assert.Single(_daemon.GetStatus(null, null).Mounts).State);
    }

    [Fact]
    public async Task Reset_does_not_charge_server_catch_up_against_the_provider_deadline()
    {
        var mount = _server.CreateMount("Slow list");
        await _daemon.AttachAsync(mount.Id.ToString(), Path.Combine(_root, "slow"), null, CancellationToken.None);
        var budget = TimeSpan.FromMilliseconds(250);
        await RestartDaemonAsync(new DriveSyncOptions
        {
            StateDirectory = Path.Combine(_root, "s"), DeviceName = "mac", DeviceId = _device,
            InitialAttachTimeout = budget,
        });
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await _daemon.WaitUntilReadyAsync(timeout.Token);
        var listed = false;
        _server.Hook = async (_, call, ct) =>
        {
            if (call == "ListChildrenAsync")
            {
                await Task.Delay(budget + budget, ct);
                listed = true;
            }
        };

        await _daemon.ResetAsync(mount.Id.ToString(), timeout.Token);

        Assert.True(listed);
        Assert.Equal("ready", Assert.Single(_daemon.GetStatus(null, null).Mounts).State);
    }

    [Fact]
    public async Task Reset_bounds_its_wait_for_provider_recovery_without_stopping_the_mount()
    {
        var mount = _server.CreateMount("Reset recovery");
        await _daemon.AttachAsync(mount.Id.ToString(), Path.Combine(_root, "reset"), null, CancellationToken.None);
        _system.AddDomainFailuresRemaining = int.MaxValue;
        await RestartDaemonAsync(new DriveSyncOptions
        {
            StateDirectory = Path.Combine(_root, "s"), DeviceName = "mac", DeviceId = _device,
            QuietPeriod = TimeSpan.FromMilliseconds(100),
            InitialAttachTimeout = TimeSpan.FromMilliseconds(80),
        });

        var progress = await _daemon.ResetAsync(mount.Id.ToString(), CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(15));

        Assert.Contains("automatically", progress, StringComparison.Ordinal);
        Assert.Equal("starting", Assert.Single(_daemon.GetStatus(null, null).Mounts).State);
    }

    [Fact]
    public async Task Two_mounts_with_the_same_name_get_separate_domains_and_each_saves_into_its_own_mount()
    {
        var mine = _server.CreateMount("Docs");
        var shared = _server.CreateMount("Docs");
        await _daemon.AttachAsync(mine.Id.ToString(), Path.Combine(_root, "mine"), null, CancellationToken.None);
        await _daemon.AttachAsync(shared.Id.ToString(), Path.Combine(_root, "shared"), null, CancellationToken.None);

        Assert.Equal([mine.Id.ToString(), shared.Id.ToString()], _system.DomainsAdded);
        Assert.Equal(["Docs", "Docs"], _system.DisplayNames);

        var content = TestDevice.Random(900, 1);
        var client = new ExtensionClient(_system.SocketPath, mine.Id.ToString());
        await client.CreateAsync(WireIds.Root, "mine.txt", content);

        await Wait.UntilAsync(() => _server.Find(mine.Id, "mine.txt")?.Version is not null, "the file in the first mount");
        await Task.Delay(400);
        Assert.Null(_server.Find(shared.Id, "mine.txt"));
        var other = new ExtensionClient(_system.SocketPath, shared.Id.ToString());
        Assert.DoesNotContain(await other.ListAsync(WireIds.Root), i => i.Name == "mine.txt");
    }

    [Fact]
    public async Task Detaching_one_of_two_same_named_mounts_leaves_the_other_domain_alone()
    {
        var mine = _server.CreateMount("Docs");
        var shared = _server.CreateMount("Docs");
        await _daemon.AttachAsync(mine.Id.ToString(), Path.Combine(_root, "mine"), null, CancellationToken.None);
        await _daemon.AttachAsync(shared.Id.ToString(), Path.Combine(_root, "shared"), null, CancellationToken.None);

        await _daemon.DetachAsync(shared.Id.ToString(), CancellationToken.None);

        Assert.Equal([shared.Id.ToString()], _system.DomainsRemoved);
        var client = new ExtensionClient(_system.SocketPath, mine.Id.ToString());
        Assert.Empty(await client.ListAsync(WireIds.Root));
    }

    [Fact]
    public async Task State_left_by_a_detach_that_did_not_finish_is_removed_when_the_daemon_starts()
    {
        var mount = _server.CreateMount("Left");
        var stray = StateOf(mount);
        Directory.CreateDirectory(stray);
        await File.WriteAllTextAsync(Path.Combine(stray, "fileprovider-catalog.db"), "stale");
        await _daemon.DisposeAsync();
        _daemon = new SyncDaemon(
            _server.CreateClient(_device), _factory,
            new DriveSyncOptions { StateDirectory = Path.Combine(_root, "s"), DeviceName = "mac", DeviceId = _device });

        await _daemon.StartAsync(CancellationToken.None);

        Assert.False(Directory.Exists(stray));
    }

    [Fact]
    public async Task Attaching_starts_from_nothing_even_when_a_stale_catalog_is_lying_around()
    {
        var mount = _server.CreateMount("Again");
        var stray = StateOf(mount);
        Directory.CreateDirectory(stray);
        await File.WriteAllTextAsync(Path.Combine(stray, "stale.txt"), "stale");

        await _daemon.AttachAsync(mount.Id.ToString(), Path.Combine(_root, "again"), null, CancellationToken.None);

        Assert.False(File.Exists(Path.Combine(stray, "stale.txt")));
        Assert.True(_factory.LastAdapter?.StateWasReset);
    }

    [Fact]
    public async Task A_mount_restarted_with_its_catalog_intact_is_not_a_reset()
    {
        var mount = _server.CreateMount("Kept");
        await _daemon.AttachAsync(mount.Id.ToString(), Path.Combine(_root, "kept"), null, CancellationToken.None);
        await _daemon.DisposeAsync();
        await _factory.DisposeAsync();
        _factory = FileProviderAdapterFactory.ForTesting(
            new FileProviderOptions { GroupContainer = _system.SocketDirectory, WatchDomainFolder = false, PollInterval = TimeSpan.FromHours(1) },
            _system, _system);
        _daemon = new SyncDaemon(
            _server.CreateClient(_device), _factory,
            new DriveSyncOptions { StateDirectory = Path.Combine(_root, "s"), DeviceName = "mac", DeviceId = _device });

        await _daemon.StartAsync(CancellationToken.None);
        await _daemon.WaitUntilReadyAsync(CancellationToken.None);

        Assert.False(_factory.LastAdapter?.StateWasReset);
    }

    [Fact]
    public async Task A_File_Provider_mount_with_sixty_thousand_unchanged_files_is_ready_within_a_minute()
    {
        const int fileCount = 60_000;
        var mount = _server.CreateMount("Wide");
        _server.SeedManyEmptyFiles(mount.Id, "wide", fileCount);
        await _daemon.AttachAsync(mount.Id.ToString(), Path.Combine(_root, "wide"), null, CancellationToken.None);
        await _daemon.DisposeAsync();

        _daemon = new SyncDaemon(
            _server.CreateClient(_device), _factory,
            new DriveSyncOptions { StateDirectory = Path.Combine(_root, "s"), DeviceName = "mac", DeviceId = _device });

        var stopwatch = Stopwatch.StartNew();
        await _daemon.StartAsync(CancellationToken.None);
        await TestDevice.EventuallyAsync(
            () => _daemon.GetStatus(null, null).Mounts.Single().State == "ready", "the wide mount to be ready", seconds: 60);
        var elapsed = stopwatch.Elapsed;
        Assert.True(elapsed < TimeSpan.FromMinutes(1), $"Ready after {elapsed}.");
        output.WriteLine($"File Provider mount with {fileCount} files ready after {elapsed.TotalSeconds:F2} seconds.");
        Assert.Equal((long)fileCount, _daemon.GetStatus(null, null).Mounts.Single().FileStates["placeholder"]);
        await _daemon.WaitUntilReadyAsync(CancellationToken.None).WaitAsync(TimeSpan.FromMinutes(1));
        output.WriteLine($"Startup scan completed after {stopwatch.Elapsed.TotalSeconds:F2} seconds.");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_cold_item_moved_in_the_catalog_before_the_engine_saw_the_event_is_renamed_on_restart(bool createdLocally)
    {
        var mount = _server.CreateMount("Moved");
        var bytes = "keep"u8.ToArray();
        if (!createdLocally)
        {
            await _server.SeedFileAsync(mount.Id, "before.txt", bytes);
        }

        var link = Path.Combine(_root, "moved");
        await _daemon.AttachAsync(mount.Id.ToString(), link, null, CancellationToken.None);
        if (createdLocally)
        {
            var extension = new ExtensionClient(_system.SocketPath, mount.Id.ToString());
            _system.Extension = extension;
            await File.WriteAllBytesAsync(_system.FullPath("before.txt"), bytes);
            await extension.CreateAsync(WireIds.Root, "before.txt", bytes);
            var path = Path.Combine(link, "before.txt");
            await Wait.UntilAsync(
                () => _server.Find(mount.Id, "before.txt")?.Version?.Number == 1 && _daemon.GetStatus(null, path).Path?.State == "hot",
                "the new file to upload");
            Assert.Equal(1, (await _daemon.EvictAsync(null, path, CancellationToken.None)).Evicted);
        }

        var id = _server.Find(mount.Id, "before.txt")!.Id;
        await _daemon.DisposeAsync();

        using (var catalog = ItemCatalog.Open(Path.Combine(StateOf(mount), "fileprovider-catalog.db")))
        {
            // The extension committed the rename to its catalog, then stopped before notifying the engine.
            var item = Assert.IsType<ItemRow>(catalog.FindByEngineId(id.ToString()));
            Assert.NotNull(catalog.Update(item.Id, row => row with { Name = "after.txt" }));
        }

        _daemon = new SyncDaemon(
            _server.CreateClient(_device), _factory,
            new DriveSyncOptions { StateDirectory = Path.Combine(_root, "s"), DeviceName = "mac", DeviceId = _device });
        await _daemon.StartAsync(CancellationToken.None);
        await _daemon.WaitUntilReadyAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));
        await Wait.UntilAsync(() => _server.Find(mount.Id, "after.txt")?.Id == id, "the same server node at the new name");
        Assert.Null(_server.Find(mount.Id, "before.txt"));
    }

    private static readonly TimeSpan SettleForNegativeCheck = TimeSpan.FromMilliseconds(100);

    [Fact]
    public async Task A_mount_restarted_without_its_catalog_is_a_reset_view_and_deletes_nothing()
    {
        var mount = _server.CreateMount("Lost");
        await _server.SeedFileAsync(mount.Id, "keep.txt", "keep"u8.ToArray());
        await _server.SeedFileAsync(mount.Id, "dir/also.txt", "also"u8.ToArray());
        await _daemon.AttachAsync(mount.Id.ToString(), Path.Combine(_root, "lost"), null, CancellationToken.None);
        await _daemon.DisposeAsync();
        await _factory.DisposeAsync();
        foreach (var file in Directory.GetFiles(StateOf(mount), "fileprovider-catalog.db*"))
        {
            File.Delete(file);
        }

        _factory = FileProviderAdapterFactory.ForTesting(
            new FileProviderOptions { GroupContainer = _system.SocketDirectory, WatchDomainFolder = false, PollInterval = TimeSpan.FromHours(1) },
            _system, _system);
        _daemon = new SyncDaemon(
            _server.CreateClient(_device), _factory,
            new DriveSyncOptions { StateDirectory = Path.Combine(_root, "s"), DeviceName = "mac", DeviceId = _device, DeleteSettlePeriod = SettleForNegativeCheck });

        await _daemon.StartAsync(CancellationToken.None);
        await _daemon.WaitUntilReadyAsync(CancellationToken.None);

        Assert.True(_factory.LastAdapter?.StateWasReset);

        // A deletion would be decided once the settle period had passed with nothing new missing; the check below looks
        // well after that, so "nothing was deleted" is not just "not yet".
        await Task.Delay(SettleForNegativeCheck * 10);

        // Rebuilt from the server: the view is this mount's again, and nothing was queued for deletion on the way.
        Assert.Equal(LocalRootStatus.Ready, (await _factory.LastAdapter!.CheckRootAsync(CancellationToken.None)).Status);
        var status = _daemon.GetStatus(mount.Id.ToString(), null).Mounts[0];
        Assert.Equal(0, status.QueueDepth);
        Assert.Equal("ready", status.State);
        Assert.NotNull(_server.Find(mount.Id, "keep.txt"));
        Assert.NotNull(_server.Find(mount.Id, "dir/also.txt"));
        Assert.Equal("placeholder", _daemon.GetStatus(mount.Id.ToString(), "keep.txt").Path?.State);
    }
}
