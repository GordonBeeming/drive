using Drive.Contracts;
using Drive.Contracts.Mounts;
using Drive.Sync.FileProvider.Wire;
using Drive.Sync.Tests.Fakes;

namespace Drive.Sync.FileProvider.Tests.Support;

/// <summary>
/// One File Provider device (the adapter under test, with a fake macOS around it) and one ordinary device on the
/// engine's in-memory server, both attached to the same mount.
/// </summary>
public sealed class MountFixture : IAsyncLifetime
{
    public const string DomainName = "t";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "fp" + Guid.NewGuid().ToString("N")[..8]);
    private SyncDaemon? _daemon;
    private FileProviderAdapterFactory? _factory;

    public SkewedTimeProvider Clock { get; } = new();

    public FakeDriveServer Server { get; } = new();

    public MountInfo Mount { get; private set; } = null!;

    public DeviceId OurDevice { get; } = DeviceId.New();

    internal FakeSystem System { get; private set; } = null!;

    internal ExtensionClient Extension { get; private set; } = null!;

    public OtherDevice Other { get; private set; } = null!;

    public SyncDaemon Ours => _daemon ?? throw new InvalidOperationException("Not started.");

    public string LinkPath => Path.Combine(_root, "link");

    internal FileProviderAdapter Adapter { get; private set; } = null!;

    internal Action<FileProviderOptions> Tweak { get; set; } = _ => { };

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_root);
        System = new FakeSystem(_root);
        Extension = new ExtensionClient(System.SocketPath, DomainName);
        System.Extension = Extension;
        Mount = Server.CreateMount(DomainName);
        Other = await OtherDevice.StartAsync(Server, Mount);
        await StartOursAsync();
    }

    public async Task StartOursAsync()
    {
        var options = new FileProviderOptions
        {
            DomainIdentifiers = DomainIdentifierSource.MountName,
            GroupContainer = System.SocketDirectory,
            WatchDomainFolder = false,
            PollInterval = TimeSpan.FromMilliseconds(100),
            SignalDelay = TimeSpan.FromMilliseconds(20),
            WatchQuiet = TimeSpan.FromMilliseconds(30),
            CreateSettle = TimeSpan.FromMilliseconds(30),
            ChangesPageSize = 3,
        };
        Tweak(options);
        _factory = FileProviderAdapterFactory.ForTesting(options, System, System, FileLoggerFactory.FromEnvironment());
        _daemon = new SyncDaemon(
            Server.CreateClient(OurDevice),
            _factory,
            new DriveSyncOptions
            {
                StateDirectory = Path.Combine(_root, "s"),
                TimeProvider = Clock,
                DeviceName = "mac",
                DeviceId = OurDevice,
                QuietPeriod = TimeSpan.FromMilliseconds(150),
                BackoffInitial = TimeSpan.FromMilliseconds(40),
                BackoffCap = TimeSpan.FromMilliseconds(400),
                ColdSweepInterval = TimeSpan.FromHours(1),
            },
            FileLoggerFactory.FromEnvironment());
        await _daemon.StartAsync(CancellationToken.None);
        await _daemon.AttachAsync(Mount.Id.ToString(), LinkPath, null, CancellationToken.None);
        Adapter = _factory.LastAdapter ?? throw new InvalidOperationException("No adapter was created.");
    }

    public async Task DisposeAsync()
    {
        if (_daemon is not null)
        {
            await _daemon.DisposeAsync();
        }

        if (_factory is not null)
        {
            await _factory.DisposeAsync();
        }

        await Other.DisposeAsync();
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
            // A handle that is still closing; the OS clears the temp folder.
        }
    }

    public async Task<byte[]> SeedAsync(string path, int length = 4000, int seed = 1)
    {
        var content = TestDevice.Random(length, seed);
        await Server.SeedFileAsync(Mount.Id, path, content);
        return content;
    }

    public long ServerVersion(string path) => Server.Find(Mount.Id, path)?.Version?.Number ?? 0;

    public string ItemId(string path) => System.IdOfPath(path);

    /// <summary>Waits until the engine has shown a path as a placeholder to the extension.</summary>
    public async Task WaitForPlaceholderAsync(string path)
    {
        await Wait.UntilAsync(async () =>
        {
            await System.ApplyChangesAsync();
            return File.Exists(System.FullPath(path));
        }, $"{path} to show up as a placeholder");
    }
}
