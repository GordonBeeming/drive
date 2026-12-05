using System.Security.Cryptography;
using Drive.Api.Tests.Infrastructure;
using Drive.Client;
using Drive.Client.Storage;
using Drive.Contracts;
using Drive.Contracts.Mounts;
using Drive.Sync;
using Drive.Sync.Control;
using Drive.Sync.Folder;
using Drive.Sync.Rules;
using Microsoft.Extensions.Logging;

namespace Drive.EndToEnd.Tests.Harness;

/// <summary>
/// One simulated computer: a real <see cref="SyncDaemon"/> with its own state directory and synced folder,
/// talking to the real API through a real <see cref="DriveApiClient"/> signed in as its own device.
/// </summary>
public sealed class Machine : IAsyncDisposable
{
    private readonly E2EHost _host;
    private readonly ITokenStore _tokens;
    private readonly Action<DriveSyncOptions>? _tweak;
    private DriveApiClient? _client;
    private SyncDaemon? _daemon;

    public Machine(E2EHost host, TestUser user, string name, Action<DriveSyncOptions>? tweak = null)
    {
        _host = host;
        User = user;
        Name = name;
        _tweak = tweak;
        Home = Path.Combine(Path.GetTempPath(), "e2e" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(Root);
        Handler = new CountingHandler(new SocketsHttpHandler());
        _tokens = new InMemoryTokenStore(new StoredTokens(user.Tokens.AccessToken, user.Tokens.RefreshToken, user.Tokens.AccessTokenExpiresAt, host.BaseAddress.GetLeftPart(UriPartial.Authority)));
    }

    public TestUser User { get; }

    public string Name { get; }

    public string Home { get; }

    public CountingHandler Handler { get; }

    public LogCapture Log { get; } = new();

    public DeviceId Id => User.DeviceId;

    public string StateDirectory => Path.Combine(Home, "s");

    public string Root => Path.Combine(Home, "f");

    public SyncDaemon Daemon => _daemon ?? throw new InvalidOperationException("The machine is not running.");

    public DriveApiClient Client => _client ?? throw new InvalidOperationException("The machine is not running.");

    public string Context() => $"[{Name}] daemon log:{Environment.NewLine}{Log.Tail()}";

    public async Task StartAsync()
    {
        var http = new HttpClient(Handler, disposeHandler: false) { BaseAddress = _host.BaseAddress, Timeout = Timeout.InfiniteTimeSpan };
        _client = new DriveApiClient(http, _tokens, new DriveClientOptions { RetryBaseDelay = TimeSpan.FromMilliseconds(100) }, ownsHttpClient: true);

        var options = new DriveSyncOptions
        {
            StateDirectory = StateDirectory,
            DeviceName = Name,
            DeviceId = Id,
            QuietPeriod = TimeSpan.FromMilliseconds(200),
            BackoffInitial = TimeSpan.FromMilliseconds(100),
            BackoffCap = TimeSpan.FromSeconds(1),
            ColdSweepInterval = TimeSpan.FromHours(1),
        };
        _tweak?.Invoke(options);

        var logs = LoggerFactory.Create(b => b.AddProvider(Log));
        _daemon = new SyncDaemon(
            _client,
            new FolderAdapterFactory(new FolderAdapterOptions { ScanInterval = TimeSpan.FromMilliseconds(300) }),
            options,
            logs);
        await _daemon.StartAsync(CancellationToken.None);
    }

    public async Task StopAsync()
    {
        if (_daemon is not null)
        {
            await _daemon.DisposeAsync();
            _daemon = null;
        }

        _client?.Dispose();
        _client = null;
    }

    public async Task RestartAsync()
    {
        await StopAsync();
        await StartAsync();
        await Daemon.WaitUntilReadyAsync(CancellationToken.None);
    }

    public Task AttachAsync(MountInfo mount, RuleSet? rules = null) =>
        Daemon.AttachAsync(mount.Id.ToString(), Root, rules, CancellationToken.None);

    // ---- the folder on disk ----

    public string PathOf(string rel) => Path.Combine(Root, rel.Replace('/', Path.DirectorySeparatorChar));

    public void Write(string rel, byte[] content)
    {
        var full = PathOf(rel);
        Directory.CreateDirectory(Path.GetDirectoryName(full) ?? Root);
        File.WriteAllBytes(full, content);
    }

    public byte[] Read(string rel) => File.ReadAllBytes(PathOf(rel));

    public bool Exists(string rel) => File.Exists(PathOf(rel)) || Directory.Exists(PathOf(rel));

    public long LengthOf(string rel) => new FileInfo(PathOf(rel)).Length;

    // ---- what the daemon says ----

    /// <summary>placeholder, hydrating, hot, dirty, uploading or conflict; "none" while the daemon knows nothing of the path.</summary>
    public string StateOf(string rel)
    {
        try
        {
            return Daemon.GetStatus(null, PathOf(rel)).Path?.State ?? "none";
        }
        catch (Drive.Sync.Engine.SyncRequestException)
        {
            return "none";
        }
    }

    public MountStatus Status() => Daemon.GetStatus(null, null).Mounts.Single();

    public Task PullAsync(string rel, bool wait = true) => Daemon.PullAsync(null, PathOf(rel), wait, CancellationToken.None);

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
        Handler.Dispose();
        try
        {
            Directory.Delete(Home, recursive: true);
        }
        catch (IOException)
        {
            // A handle that is still closing; the OS clears the temp folder.
        }
    }

    public static byte[] Random(int length)
    {
        var data = new byte[length];
        RandomNumberGenerator.Fill(data);
        return data;
    }
}
