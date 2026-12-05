using Drive.Contracts;
using Drive.Sync.Folder;
using Drive.Sync.Tests.Fakes;

namespace Drive.Sync.FileProvider.Tests.Support;

/// <summary>
/// A second machine on the same mount: a plain-folder daemon that polls instead of watching, so what it does to its
/// folder is driven only by the engine.
/// </summary>
public sealed class OtherDevice : IAsyncDisposable
{
    private readonly string _home = Path.Combine(Path.GetTempPath(), "od" + Guid.NewGuid().ToString("N")[..8]);

    private OtherDevice(FakeDriveServer server)
    {
        Id = DeviceId.New();
        Daemon = new SyncDaemon(
            server.CreateClient(Id),
            new FolderAdapterFactory(new FolderAdapterOptions { UseWatcher = false, ScanInterval = TimeSpan.FromMilliseconds(250) }),
            new DriveSyncOptions
            {
                StateDirectory = Path.Combine(_home, "s"),
                DeviceName = "other",
                DeviceId = Id,
                QuietPeriod = TimeSpan.FromMilliseconds(150),
                BackoffInitial = TimeSpan.FromMilliseconds(40),
                BackoffCap = TimeSpan.FromMilliseconds(400),
                ColdSweepInterval = TimeSpan.FromHours(1),
            },
            FileLoggerFactory.FromEnvironment());
        Directory.CreateDirectory(Root);
    }

    public DeviceId Id { get; }

    public SyncDaemon Daemon { get; }

    public string Root => Path.Combine(_home, "f");

    public static async Task<OtherDevice> StartAsync(FakeDriveServer server, Drive.Contracts.Mounts.MountInfo mount)
    {
        var device = new OtherDevice(server);
        await device.Daemon.StartAsync(CancellationToken.None);
        await device.Daemon.AttachAsync(mount.Id.ToString(), device.Root, null, CancellationToken.None);
        return device;
    }

    /// <summary>Pulls a file once this device's engine has caught up with the server enough to know it.</summary>
    public async Task PullAsync(string rel)
    {
        await Wait.UntilAsync(() =>
        {
            try
            {
                return Daemon.GetStatus(null, PathOf(rel)).Path is not null;
            }
            catch (Drive.Sync.Engine.SyncRequestException)
            {
                return false;
            }
        }, $"the other device to know {rel}");
        await Daemon.PullAsync(null, PathOf(rel), true, CancellationToken.None);
    }

    public string PathOf(string rel) => Path.Combine(Root, rel.Replace('/', Path.DirectorySeparatorChar));

    public void Write(string rel, byte[] content)
    {
        var full = PathOf(rel);
        Directory.CreateDirectory(Path.GetDirectoryName(full) ?? Root);
        File.WriteAllBytes(full, content);
    }

    public async ValueTask DisposeAsync()
    {
        await Daemon.DisposeAsync();
        try
        {
            Directory.Delete(_home, recursive: true);
        }
        catch (IOException)
        {
            // A handle that is still closing; the OS clears the temp folder.
        }
    }
}
