using Drive.Contracts;
using Drive.Sync.FileProvider.Tests.Support;
using Drive.Sync.FileProvider.Wire;
using Drive.Sync.Tests.Fakes;

namespace Drive.Sync.FileProvider.Tests;

public sealed class ShutdownTests : IAsyncLifetime
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "fs" + Guid.NewGuid().ToString("N")[..8]);
    private readonly FakeDriveServer _server = new();
    private readonly DeviceId _device = DeviceId.New();
    private FakeSystem _system = null!;
    private FileProviderAdapterFactory _factory = null!;
    private SyncDaemon _daemon = null!;
    private Drive.Contracts.Mounts.MountInfo _mount = null!;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_root);
        _system = new FakeSystem(_root);
        _mount = _server.CreateMount("m");
        _system.Extension = new ExtensionClient(_system.SocketPath, _mount.Id.ToString());
        _factory = FileProviderAdapterFactory.ForTesting(
            new FileProviderOptions { GroupContainer = _system.SocketDirectory, WatchDomainFolder = false, PollInterval = TimeSpan.FromHours(1) },
            _system, _system);
        _daemon = new SyncDaemon(
            _server.CreateClient(_device), _factory,
            new DriveSyncOptions { StateDirectory = Path.Combine(_root, "s"), DeviceName = "mac", DeviceId = _device });
        await _daemon.StartAsync(CancellationToken.None);
        await _daemon.AttachAsync(_mount.Id.ToString(), Path.Combine(_root, "link"), null, CancellationToken.None);
    }

    public async Task DisposeAsync()
    {
        await _factory.DisposeAsync();
        Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task A_request_still_being_served_when_the_mount_stops_finishes_before_the_catalog_closes()
    {
        await _server.SeedFileAsync(_mount.Id, "slow.bin", TestDevice.Random(4000, 1));
        await Wait.UntilAsync(async () =>
        {
            await _system.ApplyChangesAsync();
            return File.Exists(_system.FullPath("slow.bin"));
        }, "the placeholder");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _server.Hook = async (device, call, ct) =>
        {
            if (device == _device && call == "GetVersionChunksAsync")
            {
                entered.TrySetResult();
                await release.Task.WaitAsync(ct);
            }
        };

        var fetch = _system.Extension!.SendAsync(new WireRequest { Op = WireOps.Fetch, Item = _system.IdOfPath("slow.bin") });
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(Wait.Seconds));
        var stopping = _daemon.DisposeAsync().AsTask();
        release.TrySetResult();

        await stopping;
        var (reply, _) = await fetch;
        Assert.True(reply.Ok || reply.Error?.Code == WireErrorCodes.Unavailable, reply.Error?.Message);
        await _factory.DisposeAsync();
    }

    [Fact]
    public async Task A_request_that_arrives_after_the_mount_stopped_is_told_it_is_stopping()
    {
        var adapter = _factory.LastAdapter ?? throw new InvalidOperationException("No adapter.");
        await _daemon.DisposeAsync();

        var reply = await adapter.HandleAsync(new WireRequest { Op = WireOps.Hello }, Stream.Null, CancellationToken.None);

        Assert.False(reply.Header.Ok);
        Assert.Equal(WireErrorCodes.Unavailable, reply.Header.Error?.Code);
    }
}
