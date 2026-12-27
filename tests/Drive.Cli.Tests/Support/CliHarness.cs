using Drive.Client.Storage;
using Drive.Contracts.Client;
using Drive.Sync.Control;
using Drive.Sync.Platform;
using Drive.Sync.Rules;

namespace Drive.Cli.Tests.Support;

public sealed class TestConsole : IConsoleIO
{
    private readonly Queue<string> _secrets = new();
    private readonly Queue<string> _prompts = new();

    private readonly TextWriter _out;
    private readonly TextWriter _error;

    public TestConsole()
    {
        // A following command writes from its own task while the test reads what was written.
        _out = TextWriter.Synchronized(OutWriter);
        _error = TextWriter.Synchronized(ErrorWriter);
    }

    public StringWriter OutWriter { get; } = new();

    public StringWriter ErrorWriter { get; } = new();

    public TextWriter Out => _out;

    public TextWriter Error => _error;

    public MemoryStream RawOut { get; } = new();

    public Stream OpenStandardOutput() => new NonClosingStream(RawOut);

    public bool IsInputInteractive { get; set; }

    public string StdOut
    {
        get
        {
            lock (_out)
            {
                return OutWriter.ToString();
            }
        }
    }

    public string StdErr
    {
        get
        {
            lock (_error)
            {
                return ErrorWriter.ToString();
            }
        }
    }

    public TestConsole WithSecrets(params string[] secrets)
    {
        foreach (var secret in secrets)
        {
            _secrets.Enqueue(secret);
        }

        return this;
    }

    public TestConsole WithPrompts(params string[] answers)
    {
        foreach (var answer in answers)
        {
            _prompts.Enqueue(answer);
        }

        return this;
    }

    public string? Prompt(string prompt) => _prompts.Count > 0 ? _prompts.Dequeue() : null;

    public string? ReadSecret(string prompt) => _secrets.Count > 0 ? _secrets.Dequeue() : null;
}

internal sealed class RecordingInstaller : IServiceInstaller
{
    public List<string> Calls { get; } = [];

    public ServiceInstallRequest? Request { get; private set; }

    public Task InstallAsync(ServiceInstallRequest request, CancellationToken cancellationToken)
    {
        Calls.Add("install");
        Request = request;
        return Task.CompletedTask;
    }

    public Task<bool> UninstallAsync(CancellationToken cancellationToken)
    {
        Calls.Add("uninstall");
        return Task.FromResult(true);
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        Calls.Add("start");
        return Task.CompletedTask;
    }

    public Task<bool> StopAsync(CancellationToken cancellationToken)
    {
        Calls.Add("stop");
        return Task.FromResult(true);
    }

    public Task<ServiceStatusReport> GetStatusAsync(CancellationToken cancellationToken)
    {
        Calls.Add("status");
        return Task.FromResult(new ServiceStatusReport("test.label", true, true, true, 4242, 0, "/tmp/test.plist", "/tmp/service.log"));
    }
}

/// <summary>A CLI wired to fakes and a temporary state directory, so a test runs a real command line end to end.</summary>
internal sealed class CliHarness : IDisposable
{
    private readonly TempDirectory _state = new();

    public CliHarness(string? apiUrlInConfig = "http://localhost:5000", bool signedIn = true)
    {
        Api = new FakeDriveApi();
        Installer = new RecordingInstaller();
        Console = new TestConsole();
        Paths = new DrivePaths(HostPlatform.Linux, _state.Root, name => name == "DRIVE_STATE_DIR" ? _state.Root : null);
        Tokens = new InMemoryTokenStore(signedIn ? new StoredTokens("access", "refresh", Samples.Now.AddHours(1), Samples.ApiUrl) : null);
        Config = new ConfigStore(Paths.ConfigFile);
        if (apiUrlInConfig is not null)
        {
            Config.Save(new DriveConfig(apiUrlInConfig, null, "test-mac"));
        }
    }

    public FakeDriveApi Api { get; }

    public FakeDaemonClient Daemon { get; } = new();

    /// <summary>Set to make every connection attempt fail as if the service were not running.</summary>
    public DaemonNotRunningException? DaemonDown { get; set; }

    /// <summary>When set, this many connection attempts fail with <see cref="DaemonDown"/> before the daemon answers.</summary>
    public int FailuresBeforeDaemonUp { get; set; }

    public int ConnectAttempts { get; private set; }

    public RecordingInstaller Installer { get; }

    public TestConsole Console { get; }

    public DrivePaths Paths { get; }

    public InMemoryTokenStore Tokens { get; }

    public ConfigStore Config { get; }

    public Dictionary<string, string> Environment { get; } = [];

    public List<(Uri Address, ITokenStore Store)> ApiRequests { get; } = [];

    public CliContext Context => new()
    {
        Console = Console,
        Paths = Paths,
        Tokens = Tokens,
        Config = Config,
        Environment = name => Environment.GetValueOrDefault(name),
        CreateApi = (address, store, _) =>
        {
            ApiRequests.Add((address, store));
            return Api;
        },
        CreateServiceInstaller = () => Installer,
        ConnectDaemon = (_, _) =>
        {
            ConnectAttempts++;
            return DaemonDown is { } down && (FailuresBeforeDaemonUp == 0 || ConnectAttempts <= FailuresBeforeDaemonUp)
                ? Task.FromException<IDaemonClient>(down)
                : Task.FromResult<IDaemonClient>(Daemon);
        },
        ConnectRetryWindow = TimeSpan.FromMilliseconds(600),
        MachineName = "test-mac",
        PlatformName = "macos",
        TimeZone = TimeZoneInfo.Utc,
    };

    /// <summary>The same context with credentials kept in another store, such as a file shared with a second client.</summary>
    public CliContext ContextWith(ITokenStore tokens)
    {
        var c = Context;
        return new CliContext
        {
            Console = c.Console,
            Paths = c.Paths,
            Tokens = tokens,
            Config = c.Config,
            Environment = c.Environment,
            CreateApi = c.CreateApi,
            ConnectDaemon = c.ConnectDaemon,
            CreateServiceInstaller = c.CreateServiceInstaller,
            MachineName = c.MachineName,
            PlatformName = c.PlatformName,
            TimeZone = c.TimeZone,
        };
    }

    public async Task<int> RunAsync(params string[] args) => await DriveCli.RunAsync(args, Context, CancellationToken.None);

    public void Dispose() => _state.Dispose();
}

/// <summary>A daemon that records what it was asked and answers from settable values.</summary>
internal sealed class FakeDaemonClient : IDaemonClient
{
    public List<string> Calls { get; } = [];

    public DaemonStatus Status { get; set; } = new("test-mac", null, [], null);

    public RuleSet Rules { get; set; } = RuleSet.Defaults;

    public PullResult PullResult { get; set; } = new("p", true, 3, 1);

    public EvictResult EvictResult { get; set; } = new(2, 1);

    public Exception? FailWith { get; set; }

    public bool Disposed { get; private set; }

    private Task<T> Answer<T>(string call, T value)
    {
        Calls.Add(call);
        return FailWith is null ? Task.FromResult(value) : Task.FromException<T>(FailWith);
    }

    public Task<DaemonStatus> StatusAsync(string? path, string? mount, CancellationToken cancellationToken) =>
        Answer($"status:{mount}:{path}", Status);

    public Task<PullResult> PullAsync(string path, string? mount, bool wait, CancellationToken cancellationToken) =>
        Answer($"pull:{mount}:{path}:{wait}", PullResult);

    public Task<EvictResult> EvictAsync(string path, string? mount, CancellationToken cancellationToken) =>
        Answer($"evict:{mount}:{path}", EvictResult);

    public Task<AttachResult> AttachAsync(string mount, string localPath, RuleSet? rules, CancellationToken cancellationToken) =>
        Answer($"attach:{mount}:{localPath}", new AttachResult(Drive.Contracts.MountId.Parse(mount, null), "attached", localPath));

    /// <summary>What a detach answers; set a preserved path to stand in for a File Provider domain that kept unsynced changes.</summary>
    public DetachResult DetachResult { get; set; } = DetachResult.None;

    public Task<DetachResult> DetachAsync(string mount, bool force, CancellationToken cancellationToken) =>
        Answer(force ? $"detach:{mount}:force" : $"detach:{mount}", DetachResult);

    public Task<RuleSet> GetRulesAsync(string mount, CancellationToken cancellationToken) => Answer($"rules.list:{mount}", Rules);

    public Task<RuleSet> AddRulesAsync(string mount, RuleSet rules, CancellationToken cancellationToken)
    {
        Rules = Rules.Add(rules);
        return Answer($"rules.add:{mount}", Rules);
    }

    public Task<RuleSet> SetRulesAsync(string mount, RuleSet rules, CancellationToken cancellationToken)
    {
        Rules = Rules.Merge(rules);
        return Answer($"rules.set:{mount}:{string.Join('|', rules.RootMarkers ?? [])}:{string.Join('|', rules.IgnoreGlobs ?? [])}:{rules.ColdAfterDays}{(rules.NoPullMarkers is null ? string.Empty : ":" + string.Join('|', rules.NoPullMarkers))}", Rules);
    }

    public Dictionary<string, string> ResetProgress { get; } = [];

    public Task<string?> ResetAsync(string mount, CancellationToken cancellationToken) =>
        Answer($"reset:{mount}", ResetProgress.GetValueOrDefault(mount));

    public Task RetryFailedAsync(string mount, CancellationToken cancellationToken) => Answer($"retry:{mount}", 0);

    public Task<string?> ConfirmDeletesAsync(string mount, string held, CancellationToken cancellationToken) =>
        Answer<string?>($"confirm-deletes:{mount}:{held}", "Deleted 0 files and folders.");

    public ValueTask DisposeAsync()
    {
        Disposed = true;
        return ValueTask.CompletedTask;
    }
}

/// <summary>Lets code dispose its output stream without closing the buffer the test reads afterwards.</summary>
internal sealed class NonClosingStream(Stream inner) : Stream
{
    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() => inner.Flush();
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);
    public override void Write(ReadOnlySpan<byte> buffer) => inner.Write(buffer);
}
