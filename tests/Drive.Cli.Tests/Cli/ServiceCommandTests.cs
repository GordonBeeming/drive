using Drive.Cli.Commands;
using Drive.Cli.Tests.Support;
using Drive.Client.Storage;

namespace Drive.Cli.Tests.Cli;

public sealed class ServiceCommandTests
{
    [Fact]
    public async Task Each_service_verb_calls_the_installer_and_exits_0()
    {
        using var cli = new CliHarness();

        foreach (var verb in new[] { "uninstall", "start", "stop", "status" })
        {
            Assert.Equal(0, await cli.RunAsync("service", verb));
        }

        Assert.Equal(["uninstall", "start", "stop", "status"], cli.Installer.Calls);
        Assert.Contains("running (pid 4242)", cli.Console.StdOut);
    }

    [Fact]
    public async Task Install_passes_the_explicit_binary_and_the_state_dir_override_through()
    {
        using var cli = new CliHarness();
        var binary = Path.Combine(cli.Paths.StateDirectory, "my-drive");
        await File.WriteAllTextAsync(binary, "x");

        Assert.Equal(0, await cli.RunAsync("service", "install", "--binary", binary));

        Assert.Equal(binary, cli.Installer.Request?.BinaryPath);
        Assert.Equal(cli.Paths.StateDirectory, cli.Installer.Request?.StateDirectoryOverride);
    }

    [Fact]
    public async Task Install_with_a_missing_binary_fails_with_exit_1()
    {
        using var cli = new CliHarness();

        Assert.Equal(ExitCodes.Failure, await cli.RunAsync("service", "install", "--binary", "/definitely/not/here"));
        Assert.Empty(cli.Installer.Calls);
        Assert.Contains("does not exist", cli.Console.StdErr);
    }

    [Fact]
    public async Task Status_json_is_machine_readable()
    {
        using var cli = new CliHarness();

        Assert.Equal(0, await cli.RunAsync("service", "status", "--json"));
        Assert.Contains("\"running\": true", cli.Console.StdOut);
        Assert.Contains("\"pid\": 4242", cli.Console.StdOut);
    }

    [Fact]
    public async Task A_platform_without_an_installer_exits_1_with_the_not_supported_message()
    {
        using var cli = new CliHarness();
        var context = cli.Context;
        var unsupported = new UnsupportedServiceInstaller("Windows", "Run it in a terminal.");

        var code = await DriveCli.RunAsync(
            ["service", "status"],
            new CliContext
            {
                Console = context.Console,
                Paths = context.Paths,
                Tokens = context.Tokens,
                Config = context.Config,
                Environment = context.Environment,
                CreateApi = context.CreateApi,
                ConnectDaemon = context.ConnectDaemon,
                CreateServiceInstaller = () => unsupported,
                MachineName = context.MachineName,
                PlatformName = context.PlatformName,
            },
            CancellationToken.None);

        Assert.Equal(ExitCodes.Failure, code);
        Assert.Contains("not supported yet", cli.Console.StdErr);
    }

    [Fact]
    public async Task Check_opens_a_real_state_database_and_leaves_nothing_behind()
    {
        using var cli = new CliHarness();

        Assert.Equal(0, await cli.RunAsync("service", "check"));

        Assert.Contains("can run", cli.Console.StdOut);
        Assert.Empty(cli.Console.StdErr);
    }

    [Fact]
    public void Check_removes_its_temp_directory_whether_or_not_it_passes()
    {
        using var cli = new CliHarness();
        var seen = new List<string>();

        Assert.Equal(0, ServiceCommand.Check(cli.Context, path =>
        {
            seen.Add(Path.GetDirectoryName(path)!);
        }));
        Assert.Throws<CommandFailedException>(() => ServiceCommand.Check(cli.Context, path =>
        {
            seen.Add(Path.GetDirectoryName(path)!);
            throw new DllNotFoundException("Unable to load shared library 'e_sqlite3'");
        }));

        Assert.Equal(2, seen.Count);
        Assert.All(seen, directory => Assert.False(Directory.Exists(directory)));
    }

    [Fact]
    public async Task Check_names_the_cause_and_exits_1_when_the_sqlite_library_is_missing()
    {
        using var cli = new CliHarness();
        var run = () => CommandRunner.RunAsync(cli.Context, () => Task.FromResult(ServiceCommand.Check(
            cli.Context, _ => throw new DllNotFoundException("Unable to load shared library 'e_sqlite3'"))));

        Assert.Equal(ExitCodes.Failure, await run());

        Assert.Contains("SQLite library", cli.Console.StdErr);
        Assert.Contains("e_sqlite3", cli.Console.StdErr);
        Assert.DoesNotContain("   at ", cli.Console.StdErr);
        Assert.Empty(cli.Console.StdOut);
    }

    [Fact]
    public async Task Check_shows_the_cause_inside_a_failed_type_initializer()
    {
        using var cli = new CliHarness();

        var code = await CommandRunner.RunAsync(cli.Context, () => Task.FromResult(ServiceCommand.Check(
            cli.Context, _ => throw new TypeInitializationException("SQLitePCL.raw", new DllNotFoundException("Unable to load shared library 'e_sqlite3'")))));

        Assert.Equal(ExitCodes.Failure, code);
        Assert.Contains("SQLite library", cli.Console.StdErr);
        Assert.Contains("e_sqlite3", cli.Console.StdErr);
        Assert.DoesNotContain("type initializer", cli.Console.StdErr);
    }

    [Fact]
    public async Task Check_reports_a_database_that_cannot_be_opened()
    {
        using var cli = new CliHarness();

        var code = await CommandRunner.RunAsync(cli.Context, () => Task.FromResult(ServiceCommand.Check(
            cli.Context, _ => throw new IOException("disk full"))));

        Assert.Equal(ExitCodes.Failure, code);
        Assert.Contains("state database", cli.Console.StdErr);
        Assert.Contains("disk full", cli.Console.StdErr);
    }

    [Fact]
    public async Task Logs_prints_the_tail_and_says_so_when_there_is_no_log()
    {
        using var cli = new CliHarness();
        Assert.Equal(0, await cli.RunAsync("service", "logs"));
        Assert.Contains("No log yet", cli.Console.StdErr);

        Directory.CreateDirectory(cli.Paths.LogsDirectory);
        await File.WriteAllLinesAsync(cli.Paths.ServiceLogFile, Enumerable.Range(1, 10).Select(i => $"line {i}"));

        Assert.Equal(0, await cli.RunAsync("service", "logs", "-n", "3"));
        Assert.Equal("line 8\nline 9\nline 10\n", cli.Console.StdOut.ReplaceLineEndings("\n"));
    }

    [Fact]
    public async Task Logs_follow_prints_new_lines_until_cancelled()
    {
        using var cli = new CliHarness();
        Directory.CreateDirectory(cli.Paths.LogsDirectory);
        await File.WriteAllTextAsync(cli.Paths.ServiceLogFile, "first\n");
        using var cts = new CancellationTokenSource();

        var run = ServiceCommand.LogsAsync(cli.Context, follow: true, lines: 10, cts.Token);
        await File.AppendAllTextAsync(cli.Paths.ServiceLogFile, "second\n");

        // Cancelled once the appended line has been printed, however long the follower took to get to it, and in every
        // case before the test ends, so a failed check never leaves the follower polling a deleted folder.
        int exitCode;
        try
        {
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
            while (!cli.Console.StdOut.Contains("second", StringComparison.Ordinal))
            {
                Assert.True(DateTime.UtcNow < deadline, $"The appended line was not printed; got: {cli.Console.StdOut}");
                Assert.False(run.IsCompleted, "Following stopped before it was cancelled.");
                await Task.Delay(20);
            }
        }
        finally
        {
            await cts.CancelAsync();
            exitCode = await run;
        }

        Assert.Equal(0, exitCode);
        Assert.Equal("first\nsecond\n", cli.Console.StdOut.ReplaceLineEndings("\n"));
    }

    [Fact]
    public void Tail_keeps_the_last_lines_and_a_missing_final_newline()
    {
        using var dir = new TempDirectory();
        var path = dir.Combine("log");
        File.WriteAllText(path, "a\nb\nc");

        var (text, end) = ServiceCommand.ReadTail(path, 2);

        Assert.Equal("b\nc", text);
        Assert.Equal(5, end);
        File.WriteAllText(path, string.Empty);
        Assert.Equal(string.Empty, ServiceCommand.ReadTail(path, 5).Text);
    }

    [Fact]
    public async Task Service_run_stays_a_command_so_the_installed_arguments_resolve()
    {
        using var cli = new CliHarness();

        var root = DriveCli.Build(cli.Context);
        var parse = root.Parse(["service", "run"]);

        Assert.Empty(parse.Errors);
        Assert.Equal("run", parse.CommandResult.Command.Name);
        await Task.CompletedTask;
    }
}
