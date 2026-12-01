using Drive.Contracts;
using Drive.Contracts.Mounts;
using Drive.Sync.FileProvider.Tests.Support;
using Drive.Sync.FileProvider.Wire;
using Drive.Sync.Tests.Fakes;

namespace Drive.Sync.FileProvider.Tests;

/// <summary>
/// The other device takes a file while this one holds an edit that was never uploaded: the edit must survive as a
/// conflict copy with its own item, uploaded as a new file, and the original goes back to being a placeholder.
/// </summary>
public sealed class ConflictTests : IAsyncLifetime
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "fc" + Guid.NewGuid().ToString("N")[..8]);
    private readonly FakeDriveServer _server = new();
    private readonly DeviceId _device = DeviceId.New();
    private FakeSystem _system = null!;
    private FileProviderAdapterFactory _factory = null!;
    private SyncDaemon _daemon = null!;
    private MountInfo _mount = null!;
    private OtherDevice _other = null!;
    private FileProviderAdapter _adapter = null!;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_root);
        _system = new FakeSystem(_root);
        _system.Extension = new ExtensionClient(_system.SocketPath, "m");
        _mount = _server.CreateMount("m");
        _other = await OtherDevice.StartAsync(_server, _mount);
        await StartAsync();
    }

    private async Task StartAsync()
    {
        _factory = FileProviderAdapterFactory.ForTesting(
            new FileProviderOptions
            {
                DomainIdentifiers = DomainIdentifierSource.MountName, GroupContainer = _system.SocketDirectory, WatchDomainFolder = false, PollInterval = TimeSpan.FromMilliseconds(100),
                SignalDelay = TimeSpan.FromMilliseconds(20), CreateSettle = TimeSpan.FromMilliseconds(30), ChangesPageSize = 50,
            },
            _system, _system);
        _daemon = new SyncDaemon(
            _server.CreateClient(_device), _factory,
            new DriveSyncOptions
            {
                StateDirectory = Path.Combine(_root, "s"), DeviceName = "mac", DeviceId = _device, QuietPeriod = TimeSpan.FromMilliseconds(1500),
                BackoffInitial = TimeSpan.FromMilliseconds(40), BackoffCap = TimeSpan.FromMilliseconds(400),
            });
        await _daemon.StartAsync(CancellationToken.None);

        // A restarted daemon finds the mount attached already and starts its adapter itself.
        if (_daemon.GetStatus(null, null).Mounts.Count == 0)
        {
            await _daemon.AttachAsync(_mount.Id.ToString(), Path.Combine(_root, "link"), null, CancellationToken.None);
        }
        else
        {
            await _daemon.WaitUntilReadyAsync(CancellationToken.None);
        }

        _adapter = _factory.LastAdapter ?? throw new InvalidOperationException("No adapter.");
    }

    private async Task StopAsync()
    {
        await _daemon.DisposeAsync();
        await _factory.DisposeAsync();
    }

    public async Task DisposeAsync()
    {
        await StopAsync();
        await _other.DisposeAsync();
        Directory.Delete(_root, recursive: true);
    }

    private async Task<string> HydrateAsync(string name)
    {
        await _system.ApplyChangesAsync();
        await TestDevice.EventuallyAsync(async () =>
        {
            await _system.ApplyChangesAsync();
            return File.Exists(_system.FullPath(name));
        }, $"{name} as a placeholder");
        var id = _system.IdOfPath(name);
        await _system.DownloadAsync(id);
        return id;
    }

    private async Task<string?> ConflictNameAsync() =>
        (await _system.Extension!.ListAsync(WireIds.Root)).Select(i => i.Name).FirstOrDefault(n => n.Contains("conflict", StringComparison.Ordinal));

    /// <summary>The edit is in the folder, the engine has been told, and the other device then takes the file.</summary>
    private async Task<byte[]> LoseTheLeaseWithAnEditAsync(string name)
    {
        var edited = TestDevice.Random(3300, 22);
        await File.WriteAllBytesAsync(_system.FullPath(name), edited);
        await _adapter.PollNowAsync();
        await _other.Daemon.PullAsync(null, _other.PathOf(name), true, CancellationToken.None);
        return edited;
    }

    private async Task AssertConflictInFolderAsync(string name, byte[] edited)
    {
        string? conflict = null;
        await TestDevice.EventuallyAsync(async () =>
        {
            await _system.ApplyChangesAsync();
            conflict = await ConflictNameAsync();
            return conflict is not null && File.Exists(_system.FullPath(conflict));
        }, "the conflict copy in the folder");
        Assert.Equal(edited, await File.ReadAllBytesAsync(_system.FullPath(conflict!)));
        Assert.False(_system.IsDataless(conflict!));
        await TestDevice.EventuallyAsync(async () =>
        {
            await _system.ApplyChangesAsync();
            return _system.IsDataless(name);
        }, "the original to be a placeholder again");
    }

    [Fact]
    public async Task A_lost_lease_with_an_edit_keeps_the_edit_as_a_conflict_copy_and_restores_the_original()
    {
        var original = TestDevice.Random(3000, 21);
        await _server.SeedFileAsync(_mount.Id, "doc.txt", original);
        await HydrateAsync("doc.txt");

        var edited = await LoseTheLeaseWithAnEditAsync("doc.txt");

        await AssertConflictInFolderAsync("doc.txt", edited);
        var conflict = (await ConflictNameAsync()) ?? throw new InvalidOperationException("No conflict copy.");
        await TestDevice.EventuallyAsync(
            () => _server.Find(_mount.Id, conflict)?.Version is not null && _server.ReadFile(_mount.Id, conflict)?.AsSpan().SequenceEqual(edited) == true,
            "the conflict copy on the server as a new file");
        Assert.Equal(original, _server.ReadFile(_mount.Id, "doc.txt"));
        Assert.NotEqual(_system.IdOfPath("doc.txt"), _system.IdOfPath(conflict));
    }

    [Fact]
    public async Task The_conflict_copy_survives_a_daemon_restart_before_it_is_uploaded_and_uploads_afterwards()
    {
        await _server.SeedFileAsync(_mount.Id, "restart.txt", TestDevice.Random(3000, 23));
        await HydrateAsync("restart.txt");
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _server.Hook = async (device, call, ct) =>
        {
            if (device == _device && call == "UploadChunksAsync")
            {
                await gate.Task.WaitAsync(ct);
            }
        };
        try
        {
            var edited = await LoseTheLeaseWithAnEditAsync("restart.txt");
            await AssertConflictInFolderAsync("restart.txt", edited);
            var conflict = (await ConflictNameAsync()) ?? throw new InvalidOperationException("No conflict copy.");

            await StopAsync();
            gate.TrySetResult();
            _server.Hook = null;
            await StartAsync();

            await TestDevice.EventuallyAsync(
                () => _server.ReadFile(_mount.Id, conflict)?.AsSpan().SequenceEqual(edited) == true, "the conflict copy on the server after the restart");
            Assert.Equal(edited, await File.ReadAllBytesAsync(_system.FullPath(conflict)));
            Assert.True(_system.IsDataless("restart.txt"));
        }
        finally
        {
            gate.TrySetResult();
            _server.Hook = null;
        }
    }

    [Fact]
    public async Task The_edit_is_kept_even_when_the_system_has_not_renamed_its_copy_yet()
    {
        await _server.SeedFileAsync(_mount.Id, "slow.txt", TestDevice.Random(3000, 24));
        await HydrateAsync("slow.txt");
        var edited = await LoseTheLeaseWithAnEditAsync("slow.txt");

        // The system has not applied the rename: the file in the folder is still at the original name.
        await TestDevice.EventuallyAsync(async () => await ConflictNameAsync() is not null, "the conflict item in the catalog");
        var conflict = (await ConflictNameAsync()) ?? throw new InvalidOperationException("No conflict copy.");
        var state = await _adapter.GetStateAsync(conflict, CancellationToken.None);
        using var stream = await _adapter.OpenReadAsync(conflict, CancellationToken.None);
        using var copy = new MemoryStream();
        await stream.CopyToAsync(copy);

        Assert.True(state.IsMaterialized);
        Assert.Equal(edited, copy.ToArray());
    }
}
