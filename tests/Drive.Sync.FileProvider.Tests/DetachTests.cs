using System.Diagnostics;
using Drive.Contracts;
using Drive.Contracts.Mounts;
using Drive.Sync.Engine;
using Drive.Sync.FileProvider.Host;
using Drive.Sync.FileProvider.Tests.Support;
using Drive.Sync.FileProvider.Wire;
using Drive.Sync.Tests.Fakes;

namespace Drive.Sync.FileProvider.Tests;

public sealed class DetachTests : IAsyncLifetime
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "fd" + Guid.NewGuid().ToString("N")[..8]);
    private readonly FakeDriveServer _server = new();
    private readonly DeviceId _device = DeviceId.New();
    private FakeSystem _system = null!;
    private FileProviderAdapterFactory _factory = null!;
    private SyncDaemon _daemon = null!;
    private MountInfo _mount = null!;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_root);
        _system = new FakeSystem(_root);
        _system.Extension = new ExtensionClient(_system.SocketPath, "m");
        _mount = _server.CreateMount("m");
        _factory = FileProviderAdapterFactory.ForTesting(
            new FileProviderOptions { DomainIdentifiers = DomainIdentifierSource.MountName, GroupContainer = _system.SocketDirectory, WatchDomainFolder = false, PollInterval = TimeSpan.FromHours(1), CreateSettle = TimeSpan.FromMilliseconds(30) },
            _system, _system);
        _daemon = new SyncDaemon(
            _server.CreateClient(_device), _factory,
            new DriveSyncOptions
            {
                StateDirectory = Path.Combine(_root, "s"), DeviceName = "mac", DeviceId = _device, QuietPeriod = TimeSpan.FromMilliseconds(100),
            });
        await _daemon.StartAsync(CancellationToken.None);
    }

    public async Task DisposeAsync()
    {
        await _daemon.DisposeAsync();
        await _factory.DisposeAsync();
        Directory.Delete(_root, recursive: true);
    }

    private string Link => Path.Combine(_root, "link");

    private Task AttachAsync(string? path = null) => _daemon.AttachAsync(_mount.Id.ToString(), path ?? Link, null, CancellationToken.None);

    private int Attached => _daemon.GetStatus(null, null).Mounts.Count;

    [Fact]
    public async Task Detaching_removes_the_domain_and_the_link_and_forgets_the_mount()
    {
        await AttachAsync();
        Assert.Equal(_system.DomainPath, new FileInfo(Link).LinkTarget);

        await _daemon.DetachAsync("m", CancellationToken.None);

        Assert.False(File.Exists(Link) || Directory.Exists(Link) || new FileInfo(Link).LinkTarget is not null);
        Assert.Equal(["m"], _system.DomainsRemoved);
        Assert.Equal(0, Attached);
        Assert.False(Directory.Exists(Path.Combine(_root, "s", "mounts", _mount.Id.ToString())));
        Assert.True(Directory.Exists(_system.DomainPath));
    }

    [Fact]
    public async Task Detaching_returns_where_the_system_kept_changes_it_had_not_uploaded()
    {
        await AttachAsync();
        _system.PreservedPath = "/kept/by/the/system";

        var result = await _daemon.DetachAsync("m", CancellationToken.None);

        Assert.Equal("/kept/by/the/system", result.PreservedPath);
    }

    [Fact]
    public async Task Detaching_with_nothing_unsynced_returns_no_path()
    {
        await AttachAsync();

        var result = await _daemon.DetachAsync("m", CancellationToken.None);

        Assert.Null(result.PreservedPath);
    }

    [Fact]
    public async Task A_later_attach_lists_the_server_again_instead_of_uploading_anything()
    {
        await _server.SeedFileAsync(_mount.Id, "keep.txt", TestDevice.Random(500, 1));
        await AttachAsync();
        await _daemon.DetachAsync("m", CancellationToken.None);
        var commits = _server.Commits;

        await AttachAsync();
        var client = _system.Extension ?? throw new InvalidOperationException();

        Assert.Contains((await client.ListAsync(WireIds.Root)), i => i.Name == "keep.txt");
        Assert.Equal(commits, _server.Commits);
    }

    [Fact]
    public async Task Detaching_leaves_a_link_that_points_elsewhere_alone()
    {
        await AttachAsync();
        File.Delete(Link);
        var elsewhere = Path.Combine(_root, "elsewhere");
        Directory.CreateDirectory(elsewhere);
        Directory.CreateSymbolicLink(Link, elsewhere);

        await _daemon.DetachAsync("m", CancellationToken.None);

        Assert.Equal(elsewhere, new FileInfo(Link).LinkTarget);
        Assert.True(Directory.Exists(elsewhere));
    }

    [Fact]
    public async Task Detaching_with_edits_not_uploaded_is_refused_naming_the_file_until_forced()
    {
        await AttachAsync();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _server.Hook = async (device, call, ct) =>
        {
            if (device == _device && Hooks.IsChunkUpload(call))
            {
                await gate.Task.WaitAsync(ct);
            }
        };
        try
        {
            var content = TestDevice.Random(30_000, 4);
            await File.WriteAllBytesAsync(_system.FullPath("unsent.bin"), content);
            await _system.Extension!.CreateAsync(WireIds.Root, "unsent.bin", content);
            await Wait.UntilAsync(() => _server.IntentsDeclared > 0, "the upload to start");

            var refusal = await Assert.ThrowsAsync<SyncRequestException>(() => _daemon.DetachAsync("m", CancellationToken.None));

            Assert.Contains("unsent.bin", refusal.Message, StringComparison.Ordinal);
            Assert.Contains("--force", refusal.Message, StringComparison.Ordinal);
            Assert.Equal(1, Attached);
            Assert.Empty(_system.DomainsRemoved);

            await _daemon.DetachAsync("m", CancellationToken.None, force: true);
            Assert.Equal(0, Attached);
            Assert.Equal(["m"], _system.DomainsRemoved);
        }
        finally
        {
            gate.TrySetResult();
            _server.Hook = null;
        }
    }

    [Fact]
    public async Task Detaching_looks_at_the_folder_first_so_a_save_the_poll_has_not_seen_still_blocks_it()
    {
        await _server.SeedFileAsync(_mount.Id, "saved.txt", TestDevice.Random(900, 1));
        await AttachAsync();
        await Wait.UntilAsync(async () =>
        {
            await _system.ApplyChangesAsync();
            return File.Exists(_system.FullPath("saved.txt"));
        }, "the placeholder");
        await _system.DownloadAsync(_system.IdOfPath("saved.txt"));
        await Wait.UntilAsync(
            () => _daemon.GetStatus(null, Path.Combine(Link, "saved.txt")).Path?.State == "hot", "saved.txt to be hot");

        // Written straight into the folder, with no poll, event or callback to tell anyone.
        await File.WriteAllBytesAsync(_system.FullPath("saved.txt"), TestDevice.Random(950, 2));
        File.SetLastWriteTimeUtc(_system.FullPath("saved.txt"), DateTime.UtcNow.AddSeconds(5));

        var refusal = await Assert.ThrowsAsync<SyncRequestException>(() => _daemon.DetachAsync("m", CancellationToken.None));

        Assert.Contains("saved.txt", refusal.Message, StringComparison.Ordinal);
        Assert.Equal(1, Attached);
    }

    [Fact]
    public async Task A_failed_attach_over_a_real_folder_leaves_no_row_domain_or_link()
    {
        var path = Path.Combine(_root, "real");
        Directory.CreateDirectory(path);
        File.WriteAllText(Path.Combine(path, "mine.txt"), "mine");

        await Assert.ThrowsAsync<InvalidOperationException>(() => AttachAsync(path));

        Assert.Equal(0, Attached);
        Assert.Empty(_system.DomainsAdded);
        Assert.Equal("mine", File.ReadAllText(Path.Combine(path, "mine.txt")));
        await AttachAsync();
        Assert.Equal(1, Attached);
    }

    [Fact]
    public async Task A_failed_attach_after_the_domain_was_made_removes_it_and_touches_nothing_of_the_users()
    {
        var elsewhere = Path.Combine(_root, "elsewhere");
        Directory.CreateDirectory(elsewhere);
        Directory.CreateSymbolicLink(Link, elsewhere);

        await Assert.ThrowsAsync<InvalidOperationException>(() => AttachAsync());

        Assert.Equal(0, Attached);
        Assert.Equal(["m"], _system.DomainsAdded);
        Assert.Equal(["m"], _system.DomainsRemoved);
        Assert.Equal(elsewhere, new FileInfo(Link).LinkTarget);
    }

    [Fact]
    public async Task No_helper_process_survives_the_bridge_being_disposed()
    {
        var pidFile = Path.Combine(_root, "helper.pid");
        var script = Path.Combine(_root, "helper.sh");
        await File.WriteAllTextAsync(script, $"#!/bin/sh\necho $$ > '{pidFile}'\nexec sleep 300\n");
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var bridge = new HostHelperBridge(new HostHelperOptions { SocketPath = Path.Combine(_system.SocketDirectory, "h.sock"), HostExecutable = script });
        bridge.Start();
        await Wait.UntilAsync(() => File.Exists(pidFile) && new FileInfo(pidFile).Length > 0, "the helper to start");
        var pid = int.Parse((await File.ReadAllTextAsync(pidFile)).Trim());
        Assert.False(Process.GetProcessById(pid).HasExited);

        await bridge.DisposeAsync();

        await Wait.UntilAsync(() => !IsRunning(pid), "the helper to be gone");
        Assert.False(File.Exists(Path.Combine(_system.SocketDirectory, "h.sock")));
    }

    private static bool IsRunning(int pid)
    {
        try
        {
            return !Process.GetProcessById(pid).HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }
}
