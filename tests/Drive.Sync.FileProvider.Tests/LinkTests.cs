using Drive.Contracts;
using Drive.Sync.FileProvider.Tests.Support;
using Drive.Sync.Tests.Fakes;

namespace Drive.Sync.FileProvider.Tests;

public sealed class LinkTests : IAsyncLifetime
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "fl" + Guid.NewGuid().ToString("N")[..8]);
    private readonly FakeDriveServer _server = new();
    private readonly FakeSystem _system;

    public LinkTests()
    {
        Directory.CreateDirectory(_root);
        _system = new FakeSystem(_root);
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public Task DisposeAsync()
    {
        Directory.Delete(_root, recursive: true);
        return Task.CompletedTask;
    }

    private async Task<Exception> AttachAtAsync(string path)
    {
        var mount = _server.CreateMount("m");
        var factory = FileProviderAdapterFactory.ForTesting(
            new FileProviderOptions { GroupContainer = _system.SocketDirectory, WatchDomainFolder = false }, _system, _system);
        await using var daemon = new SyncDaemon(
            _server.CreateClient(DeviceId.New()), factory,
            new DriveSyncOptions { StateDirectory = Path.Combine(_root, "s"), DeviceName = "mac", DeviceId = DeviceId.New() });
        await daemon.StartAsync(CancellationToken.None);
        try
        {
            await daemon.AttachAsync(mount.Id.ToString(), path, null, CancellationToken.None);
            return new InvalidOperationException("The attach succeeded.");
        }
        catch (Exception ex)
        {
            return ex;
        }
        finally
        {
            await factory.DisposeAsync();
        }
    }

    [Fact]
    public async Task Attaching_makes_a_link_to_the_domain_folder()
    {
        var path = Path.Combine(_root, "work", "drive");
        var mount = _server.CreateMount("m");
        var factory = FileProviderAdapterFactory.ForTesting(
            new FileProviderOptions { GroupContainer = _system.SocketDirectory, WatchDomainFolder = false }, _system, _system);
        await using var daemon = new SyncDaemon(
            _server.CreateClient(DeviceId.New()), factory,
            new DriveSyncOptions { StateDirectory = Path.Combine(_root, "s"), DeviceName = "mac", DeviceId = DeviceId.New() });
        await daemon.StartAsync(CancellationToken.None);

        await daemon.AttachAsync(mount.Id.ToString(), path, null, CancellationToken.None);

        Assert.Equal(_system.DomainPath, new FileInfo(path).LinkTarget);
        await factory.DisposeAsync();
    }

    [Fact]
    public async Task An_existing_folder_at_the_path_is_refused_and_left_alone()
    {
        var path = Path.Combine(_root, "existing");
        Directory.CreateDirectory(path);
        File.WriteAllText(Path.Combine(path, "keep.txt"), "mine");

        var error = await AttachAtAsync(path);

        Assert.Contains("not supported yet", error.Message, StringComparison.Ordinal);
        Assert.Equal("mine", File.ReadAllText(Path.Combine(path, "keep.txt")));
        Assert.Null(new FileInfo(path).LinkTarget);
    }

    [Fact]
    public async Task A_link_to_somewhere_else_is_refused()
    {
        var path = Path.Combine(_root, "elsewhere");
        Directory.CreateSymbolicLink(path, _root);

        var error = await AttachAtAsync(path);

        Assert.Contains("not to the Drive folder", error.Message, StringComparison.Ordinal);
    }
}
