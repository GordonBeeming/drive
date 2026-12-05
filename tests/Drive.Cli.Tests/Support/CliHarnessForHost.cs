using Drive.Client.Storage;
using Drive.Contracts;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Drive.Cli.Tests.Support;

/// <summary>Runs the real <see cref="DaemonHost"/> against a fake API in a short, private state directory.</summary>
internal sealed class CliHarnessForHost : IDisposable
{
    private readonly string _root;

    public CliHarnessForHost(string root, bool signedIn, string? stateDirectory = null)
    {
        _root = root;
        StateDirectory = stateDirectory ?? Path.Combine(root, "state");
        Directory.CreateDirectory(StateDirectory);
        Paths = new DrivePaths(HostPlatform.Linux, root, name => name == "DRIVE_STATE_DIR" ? StateDirectory : null);
        Tokens = new InMemoryTokenStore();
        Config = new ConfigStore(Paths.ConfigFile);
        Config.Save(new DriveConfig("http://localhost:5000", null, "host-test"));
        if (signedIn)
        {
            SignIn();
        }
    }

    public string StateDirectory { get; }

    public DrivePaths Paths { get; }

    public InMemoryTokenStore Tokens { get; }

    public ConfigStore Config { get; }

    public FakeDriveApi Api { get; } = new();

    public Action<Uri, ITokenStore>? OnCreateApi { get; set; }

    private StubHttpHandler? _realHandler;
    private Action<Drive.Client.DriveApiClient>? _onRealClient;

    /// <summary>Makes the host build real <see cref="Drive.Client.DriveApiClient"/>s over a handler, so a test can count the requests they make.</summary>
    public void UseRealClient(StubHttpHandler handler, Action<Drive.Client.DriveApiClient> created)
    {
        _realHandler = handler;
        _onRealClient = created;
    }

    public DeviceId DeviceId { get; } = DeviceId.New();

    public void SignIn()
    {
        Config.Save(Config.Load() with { DeviceId = DeviceId });
        Tokens.Save(new StoredTokens("a", "r", Samples.Now.AddYears(10), Samples.ApiUrl));
    }

    public SessionStatus? ReadSession() => new SessionStatusFile(Path.Combine(StateDirectory, "session.json")).Read();

    public ILoggerFactory LoggerFactory { get; set; } = NullLoggerFactory.Instance;

    public RunningHost Start()
    {
        var context = new CliContext
        {
            Console = new TestConsole(),
            Paths = Paths,
            Tokens = Tokens,
            Config = Config,
            Environment = _ => null,
            CreateApi = (address, store, observer) =>
            {
                OnCreateApi?.Invoke(address, store);
                if (_realHandler is not null)
                {
                    var http = new HttpClient(_realHandler) { BaseAddress = address };
                    var real = new Drive.Client.DriveApiClient(http, store, new Drive.Client.DriveClientOptions { SessionObserver = observer });
                    _onRealClient?.Invoke(real);
                    return real;
                }

                observer?.Invoke(Tokens.Load() is null ? Drive.Client.SessionState.SignedOut : Drive.Client.SessionState.Active, null);
                return Api;
            },
            ConnectDaemon = DaemonConnection.ConnectAsync,
            CreateServiceInstaller = () => new RecordingInstaller(),
            MachineName = "host-test",
            PlatformName = "linux",
        };
        var host = new DaemonHost(context, LoggerFactory) { RetryDelay = TimeSpan.FromMilliseconds(100) };
        host.StartAsync(CancellationToken.None).GetAwaiter().GetResult();
        return new RunningHost(host);
    }

    public async Task WaitForAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("The service did not reach the expected state in time.");
            }

            await Task.Delay(50);
        }
    }

    public void Dispose()
    {
    }

    internal sealed class RunningHost(DaemonHost host) : IAsyncDisposable
    {
        public string Mode => host.Mode;

        public async ValueTask DisposeAsync()
        {
            await host.StopAsync(CancellationToken.None);
            host.Dispose();
        }
    }
}
