using Drive.Client.Storage;
using Drive.Contracts.Client;

namespace Drive.Cli.Tests.Support;

public sealed class TestConsole : IConsoleIO
{
    private readonly Queue<string> _secrets = new();
    private readonly Queue<string> _prompts = new();

    public StringWriter OutWriter { get; } = new();

    public StringWriter ErrorWriter { get; } = new();

    public TextWriter Out => OutWriter;

    public TextWriter Error => ErrorWriter;

    public bool IsInputInteractive { get; set; }

    public string StdOut => OutWriter.ToString();

    public string StdErr => ErrorWriter.ToString();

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
        Tokens = new InMemoryTokenStore(signedIn ? new StoredTokens("access", "refresh", Samples.Now.AddHours(1)) : null);
        Config = new ConfigStore(Paths.ConfigFile);
        if (apiUrlInConfig is not null)
        {
            Config.Save(new DriveConfig(apiUrlInConfig, null, "test-mac"));
        }
    }

    public FakeDriveApi Api { get; }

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
        CreateApi = (address, store) =>
        {
            ApiRequests.Add((address, store));
            return Api;
        },
        CreateServiceInstaller = () => Installer,
        MachineName = "test-mac",
        PlatformName = "macos",
        TimeZone = TimeZoneInfo.Utc,
    };

    public async Task<int> RunAsync(params string[] args) => await DriveCli.RunAsync(args, Context, CancellationToken.None);

    public void Dispose() => _state.Dispose();
}
