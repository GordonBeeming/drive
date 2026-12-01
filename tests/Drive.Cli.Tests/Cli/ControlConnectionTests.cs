using Drive.Cli.Tests.Support;
using Drive.Contracts;
using Microsoft.Extensions.Logging;

namespace Drive.Cli.Tests.Cli;

[CollectionDefinition("TMPDIR", DisableParallelization = true)]
public sealed class TempEnvironmentCollection;

/// <summary>Swaps TMPDIR for a path too long for any Unix socket, then puts it back.</summary>
internal sealed class LongTempDirectory : IDisposable
{
    private readonly string? _previous = Environment.GetEnvironmentVariable("TMPDIR");

    public LongTempDirectory() =>
        Environment.SetEnvironmentVariable("TMPDIR", "/tmp/" + new string('t', 110) + "/");

    public void Dispose() => Environment.SetEnvironmentVariable("TMPDIR", _previous);
}

[Collection("TMPDIR")]
public sealed class ControlConnectionTests
{
    private static string LongStateDirectory(string root) => Path.Combine(root, new string('s', 60), new string('d', 60));

    [Fact]
    public async Task Nothing_listening_is_the_friendly_service_not_running_error()
    {
        using var dir = new TempDirectory();

        var ex = await Assert.ThrowsAsync<DaemonNotRunningException>(() => DaemonConnection.ConnectAsync(dir.Root, CancellationToken.None));

        Assert.Contains("The sync service is not running", ex.Message);
    }

    [Fact]
    public async Task Status_with_no_service_running_prints_the_friendly_message_and_exits_1_through_the_real_connector()
    {
        using var cli = new CliHarness();
        var context = cli.Context;
        var real = new CliContext
        {
            Console = context.Console,
            Paths = context.Paths,
            Tokens = context.Tokens,
            Config = context.Config,
            Environment = context.Environment,
            CreateApi = context.CreateApi,
            ConnectDaemon = DaemonConnection.ConnectAsync,
            CreateServiceInstaller = context.CreateServiceInstaller,
            MachineName = context.MachineName,
            PlatformName = context.PlatformName,
        };

        var code = await DriveCli.RunAsync(["status"], real, CancellationToken.None);

        Assert.Equal(ExitCodes.Failure, code);
        Assert.Contains("The sync service is not running. Start it with 'drive service start'", cli.Console.StdErr);
    }

    [Fact]
    public async Task A_state_directory_too_long_for_any_socket_gets_its_own_message_with_the_fix()
    {
        using var dir = new TempDirectory();
        using var longTemp = new LongTempDirectory();

        var ex = await Assert.ThrowsAsync<CommandFailedException>(
            () => DaemonConnection.ConnectAsync(LongStateDirectory(dir.Root), CancellationToken.None));

        Assert.Contains("too long", ex.Message);
        Assert.Contains("DRIVE_STATE_DIR", ex.Message);
        Assert.IsAssignableFrom<Drive.Sync.Control.ControlSocketPathException>(ex.InnerException);
    }

    [Fact]
    public async Task The_service_logs_an_unusable_socket_path_once_and_does_not_keep_retrying()
    {
        var root = Path.Combine("/tmp", "dl-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(root);
        try
        {
            using var longTemp = new LongTempDirectory();
            using var harness = new CliHarnessForHost(root, signedIn: false, LongStateDirectory(root));
            var logs = new CapturingLoggerFactory();
            harness.LoggerFactory = logs;
            var created = 0;
            harness.OnCreateApi = (_, _) => Interlocked.Increment(ref created);

            await using var host = harness.Start();
            await harness.WaitForAsync(() => logs.Errors.Count > 0);
            await Task.Delay(700);

            Assert.Single(logs.Errors);
            Assert.Contains("shorter DRIVE_STATE_DIR", logs.Errors[0]);
            Assert.Equal(1, created);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private sealed class CapturingLoggerFactory : ILoggerFactory
    {
        public List<string> Errors { get; } = [];

        public ILogger CreateLogger(string categoryName) => new Capture(this);

        public void AddProvider(ILoggerProvider provider)
        {
        }

        public void Dispose()
        {
        }

        private sealed class Capture(CapturingLoggerFactory owner) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                if (logLevel >= LogLevel.Error)
                {
                    lock (owner.Errors)
                    {
                        owner.Errors.Add(formatter(state, exception));
                    }
                }
            }
        }
    }
}
