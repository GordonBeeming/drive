using Drive.Cli.Tests.Support;
using Drive.Client.Storage;

namespace Drive.Cli.Tests.ServiceInstall;

public sealed class LaunchAgentTests
{
    [Fact]
    public void Plist_matches_the_golden_text()
    {
        var plist = LaunchAgentPlist.Render(
            "dev.drivesync.service",
            ["/opt/homebrew/bin/drive", "service", "run"],
            "/Users/u/Library/Application Support/drive/logs/service.log",
            "/Users/u",
            new Dictionary<string, string>());

        const string expected = """
            <?xml version="1.0" encoding="UTF-8"?>
            <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
            <plist version="1.0">
            <dict>
              <key>Label</key>
              <string>dev.drivesync.service</string>
              <key>ProgramArguments</key>
              <array>
                <string>/opt/homebrew/bin/drive</string>
                <string>service</string>
                <string>run</string>
              </array>
              <key>RunAtLoad</key>
              <true/>
              <key>KeepAlive</key>
              <true/>
              <key>ThrottleInterval</key>
              <integer>10</integer>
              <key>WorkingDirectory</key>
              <string>/Users/u</string>
              <key>StandardOutPath</key>
              <string>/Users/u/Library/Application Support/drive/logs/service.log</string>
              <key>StandardErrorPath</key>
              <string>/Users/u/Library/Application Support/drive/logs/service.log</string>
            </dict>
            </plist>

            """;
        Assert.Equal(expected.ReplaceLineEndings("\n"), plist);
    }

    [Fact]
    public void Plist_includes_environment_sorted_and_escapes_xml()
    {
        var plist = LaunchAgentPlist.Render(
            "dev.drivesync.service",
            ["/tmp/a&b/drive", "service", "run"],
            "/tmp/log",
            "/tmp",
            new Dictionary<string, string> { ["ZED"] = "<z>", ["DRIVE_STATE_DIR"] = "/tmp/state" });

        Assert.Contains("<string>/tmp/a&amp;b/drive</string>", plist);
        Assert.Contains(
            "  <key>EnvironmentVariables</key>\n  <dict>\n    <key>DRIVE_STATE_DIR</key>\n    <string>/tmp/state</string>\n    <key>ZED</key>\n    <string>&lt;z&gt;</string>\n  </dict>\n",
            plist);
    }

    [Fact]
    public void The_default_label_is_the_neutral_reverse_dns_name()
    {
        Assert.Equal("dev.drivesync.service", ServiceDefaults.Label);
    }

    private const string RunningPrint = """
        gui/501/dev.drivesync.service = {
        	active count = 1
        	path = /Users/u/Library/LaunchAgents/dev.drivesync.service.plist
        	type = LaunchAgent
        	state = running

        	program = /opt/homebrew/bin/drive
        	arguments = {
        		/opt/homebrew/bin/drive
        		service
        		run
        	}

        	environment = {
        		state = inherited
        	}

        	pid = 4242
        	immediate reason = inefficient
        	last exit code = 0
        }
        """;

    [Fact]
    public void Parses_state_pid_and_exit_code_from_launchctl_print_ignoring_nested_blocks()
    {
        var state = LaunchctlPrint.Parse(RunningPrint);

        Assert.True(state.Running);
        Assert.Equal(4242, state.Pid);
        Assert.Equal(0, state.LastExitCode);
    }

    [Fact]
    public void A_loaded_but_waiting_service_is_not_running()
    {
        var state = LaunchctlPrint.Parse("gui/501/x = {\n\tstate = waiting\n\tlast exit code = 78\n}\n");

        Assert.False(state.Running);
        Assert.Null(state.Pid);
        Assert.Equal(78, state.LastExitCode);
    }

    private sealed class ScriptedRunner : IProcessRunner
    {
        private readonly Dictionary<string, Queue<ProcessResult>> _scripts = [];

        public List<string> Calls { get; } = [];

        public ScriptedRunner Script(string verb, params ProcessResult[] results)
        {
            _scripts[verb] = new Queue<ProcessResult>(results);
            return this;
        }

        public Task<ProcessResult> RunAsync(string fileName, IReadOnlyList<string> arguments, CancellationToken cancellationToken)
        {
            Assert.Equal("launchctl", fileName);
            Calls.Add(string.Join(' ', arguments));
            var queue = _scripts[arguments[0]];
            return Task.FromResult(queue.Count > 1 ? queue.Dequeue() : queue.Peek());
        }
    }

    private static readonly ProcessResult Ok = new(0, string.Empty, string.Empty);
    private static readonly ProcessResult NotLoaded = new(113, string.Empty, "Could not find service");
    private static readonly ProcessResult Loaded = new(0, RunningPrint, string.Empty);

    private static (MacOsServiceInstaller Installer, MacOsServiceOptions Options) Create(TempDirectory home, ScriptedRunner runner)
    {
        var paths = new DrivePaths(HostPlatform.MacOs, home.Root, name => name == "DRIVE_STATE_DIR" ? home.Combine("state") : null);
        var options = new MacOsServiceOptions("dev.drivesync.test", home.Root, paths, 501);
        return (new MacOsServiceInstaller(options, runner), options);
    }

    [Fact]
    public async Task Install_writes_the_plist_and_bootstraps_it_into_the_gui_domain()
    {
        using var home = new TempDirectory();
        var runner = new ScriptedRunner().Script("print", NotLoaded).Script("bootstrap", Ok);
        var (installer, options) = Create(home, runner);

        await installer.InstallAsync(new ServiceInstallRequest("/opt/drive", home.Combine("state")), CancellationToken.None);

        Assert.Equal(
            ["print gui/501/dev.drivesync.test", $"bootstrap gui/501 {options.PlistPath}"],
            runner.Calls);
        var plist = await File.ReadAllTextAsync(options.PlistPath);
        Assert.Contains("<string>dev.drivesync.test</string>", plist);
        Assert.Contains("<string>/opt/drive</string>", plist);
        Assert.Contains($"<key>DRIVE_STATE_DIR</key>\n    <string>{home.Combine("state")}</string>", plist);
        Assert.True(Directory.Exists(home.Combine("state", "logs")));
    }

    [Fact]
    public async Task Reinstall_boots_the_old_job_out_first_so_the_new_plist_takes_effect()
    {
        using var home = new TempDirectory();
        var runner = new ScriptedRunner().Script("print", Loaded).Script("bootout", Ok).Script("bootstrap", Ok);
        var (installer, _) = Create(home, runner);

        await installer.InstallAsync(new ServiceInstallRequest("/opt/drive", null), CancellationToken.None);

        Assert.Equal(["print", "bootout", "bootstrap"], runner.Calls.Select(c => c.Split(' ')[0]));
        Assert.DoesNotContain("DRIVE_STATE_DIR", await File.ReadAllTextAsync(Path.Combine(home.Root, "Library", "LaunchAgents", "dev.drivesync.test.plist")));
    }

    [Fact]
    public async Task Install_reports_what_launchctl_said_when_it_cannot_load_the_job()
    {
        using var home = new TempDirectory();
        var runner = new ScriptedRunner().Script("print", NotLoaded).Script("bootstrap", new ProcessResult(5, string.Empty, "Bootstrap failed: 5: Input/output error"));
        var (installer, _) = Create(home, runner);

        var ex = await Assert.ThrowsAsync<ServiceInstallException>(
            () => installer.InstallAsync(new ServiceInstallRequest("/opt/drive", null), CancellationToken.None));

        Assert.Contains("Input/output error", ex.Message);
        Assert.Equal(3, runner.Calls.Count(c => c.StartsWith("bootstrap", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Uninstall_boots_out_and_deletes_the_plist_and_is_safe_to_repeat()
    {
        using var home = new TempDirectory();
        var runner = new ScriptedRunner().Script("print", Loaded, NotLoaded).Script("bootout", Ok).Script("bootstrap", Ok);
        var (installer, options) = Create(home, runner);
        Directory.CreateDirectory(options.LaunchAgentsDirectory);
        await File.WriteAllTextAsync(options.PlistPath, "x");

        Assert.True(await installer.UninstallAsync(CancellationToken.None));
        Assert.False(File.Exists(options.PlistPath));
        Assert.Contains($"bootout gui/501/dev.drivesync.test", runner.Calls);

        Assert.False(await installer.UninstallAsync(CancellationToken.None));
    }

    [Fact]
    public async Task Start_needs_an_installed_plist_then_kickstarts_a_loaded_job_or_bootstraps_an_unloaded_one()
    {
        using var home = new TempDirectory();
        var runner = new ScriptedRunner().Script("print", Loaded, NotLoaded).Script("kickstart", Ok).Script("bootstrap", Ok);
        var (installer, options) = Create(home, runner);

        await Assert.ThrowsAsync<ServiceInstallException>(() => installer.StartAsync(CancellationToken.None));
        Assert.Empty(runner.Calls);

        Directory.CreateDirectory(options.LaunchAgentsDirectory);
        await File.WriteAllTextAsync(options.PlistPath, "x");

        await installer.StartAsync(CancellationToken.None);
        Assert.Equal("kickstart gui/501/dev.drivesync.test", runner.Calls[^1]);

        await installer.StartAsync(CancellationToken.None);
        Assert.Equal($"bootstrap gui/501 {options.PlistPath}", runner.Calls[^1]);
    }

    [Fact]
    public async Task Stop_unloads_a_loaded_job_and_leaves_the_plist_in_place()
    {
        using var home = new TempDirectory();
        var runner = new ScriptedRunner().Script("print", Loaded, NotLoaded).Script("bootout", Ok);
        var (installer, options) = Create(home, runner);
        Directory.CreateDirectory(options.LaunchAgentsDirectory);
        await File.WriteAllTextAsync(options.PlistPath, "x");

        Assert.True(await installer.StopAsync(CancellationToken.None));
        Assert.True(File.Exists(options.PlistPath));
        Assert.False(await installer.StopAsync(CancellationToken.None));
    }

    [Fact]
    public async Task Status_combines_the_plist_and_launchctl_print()
    {
        using var home = new TempDirectory();
        var runner = new ScriptedRunner().Script("print", Loaded);
        var (installer, options) = Create(home, runner);
        Directory.CreateDirectory(options.LaunchAgentsDirectory);
        await File.WriteAllTextAsync(options.PlistPath, "x");

        var report = await installer.GetStatusAsync(CancellationToken.None);

        Assert.Equal(new ServiceStatusReport("dev.drivesync.test", true, true, true, 4242, 0, options.PlistPath, options.Paths.ServiceLogFile), report);

        var stopped = await new MacOsServiceInstaller(options, new ScriptedRunner().Script("print", NotLoaded)).GetStatusAsync(CancellationToken.None);
        Assert.True(stopped.Installed);
        Assert.False(stopped.Loaded);
        Assert.False(stopped.Running);
    }

    [Fact]
    public async Task Install_rotates_an_oversized_log_before_the_service_starts()
    {
        using var home = new TempDirectory();
        var runner = new ScriptedRunner().Script("print", NotLoaded).Script("bootstrap", Ok);
        var (installer, options) = Create(home, runner);
        Directory.CreateDirectory(options.Paths.LogsDirectory);
        await File.WriteAllBytesAsync(options.Paths.ServiceLogFile, new byte[LogRotation.DefaultMaxBytes]);

        await installer.InstallAsync(new ServiceInstallRequest("/opt/drive", null), CancellationToken.None);

        Assert.False(File.Exists(options.Paths.ServiceLogFile));
        Assert.True(File.Exists(options.Paths.ServiceLogFile + ".1"));
    }

    [Fact]
    public void Log_rotation_shifts_generations_and_drops_the_oldest()
    {
        using var dir = new TempDirectory();
        var log = dir.Combine("service.log");
        File.WriteAllText(log, new string('x', 100));
        File.WriteAllText(log + ".1", "one");
        File.WriteAllText(log + ".2", "two");
        File.WriteAllText(log + ".3", "three");

        Assert.True(LogRotation.RotateIfNeeded(log, maxBytes: 100, keep: 3));

        Assert.False(File.Exists(log));
        Assert.Equal(new string('x', 100), File.ReadAllText(log + ".1"));
        Assert.Equal("one", File.ReadAllText(log + ".2"));
        Assert.Equal("two", File.ReadAllText(log + ".3"));
        Assert.False(File.Exists(log + ".4"));
    }

    [Fact]
    public void Log_rotation_leaves_a_small_or_missing_log_alone()
    {
        using var dir = new TempDirectory();
        var log = dir.Combine("service.log");

        Assert.False(LogRotation.RotateIfNeeded(log, maxBytes: 100));
        File.WriteAllText(log, "short");
        Assert.False(LogRotation.RotateIfNeeded(log, maxBytes: 100));
        Assert.True(File.Exists(log));
    }

    [Fact]
    public void Binary_locator_uses_the_process_path_and_rejects_the_dotnet_host()
    {
        using var dir = new TempDirectory();
        var drive = dir.Combine("drive");
        File.WriteAllText(drive, "#!/bin/sh");
        var dotnet = dir.Combine("dotnet");
        File.WriteAllText(dotnet, "x");

        Assert.Equal(drive, BinaryLocator.Resolve(null, drive, stableLinks: []));
        Assert.Equal(drive, BinaryLocator.Resolve(drive, dotnet, stableLinks: []));
        Assert.Throws<ServiceInstallException>(() => BinaryLocator.Resolve(null, dotnet, stableLinks: []));
        Assert.Throws<ServiceInstallException>(() => BinaryLocator.Resolve(dir.Combine("missing"), drive));
        Assert.Throws<ServiceInstallException>(() => BinaryLocator.Resolve(null, null));
    }

    [UnixFact]
    public void Binary_locator_prefers_a_stable_symlink_that_points_at_the_same_file()
    {
        using var dir = new TempDirectory();
        var real = dir.Combine("Drive.app", "Contents", "MacOS", "drive");
        Directory.CreateDirectory(Path.GetDirectoryName(real)!);
        File.WriteAllText(real, "x");
        var link = dir.Combine("bin-drive");
        File.CreateSymbolicLink(link, real);
        var other = dir.Combine("other-drive");
        File.WriteAllText(other, "y");
        var unrelated = dir.Combine("unrelated-link");
        File.CreateSymbolicLink(unrelated, other);

        Assert.Equal(link, BinaryLocator.Resolve(null, real, stableLinks: [unrelated, link]));
        Assert.Equal(real, BinaryLocator.Resolve(real, real, stableLinks: [link]));
        Assert.Equal(real, BinaryLocator.Resolve(null, real, stableLinks: [unrelated]));
    }

    [Fact]
    public async Task The_factory_returns_clear_not_supported_installers_off_macos()
    {
        using var home = new TempDirectory();
        var linux = new DrivePaths(HostPlatform.Linux, home.Root, _ => null);
        var windows = new DrivePaths(HostPlatform.Windows, home.Root, _ => null);

        var linuxInstaller = ServiceInstallerFactory.Create(HostPlatform.Linux, linux, "x", home.Root, new ScriptedRunner());
        var windowsInstaller = ServiceInstallerFactory.Create(HostPlatform.Windows, windows, "x", home.Root, new ScriptedRunner());

        var linuxError = await Assert.ThrowsAsync<ServiceInstallException>(() => linuxInstaller.InstallAsync(new ServiceInstallRequest("/x", null), CancellationToken.None));
        Assert.Contains("not supported yet", linuxError.Message);
        Assert.Contains("Linux", linuxError.Message);
        var windowsError = await Assert.ThrowsAsync<ServiceInstallException>(() => windowsInstaller.GetStatusAsync(CancellationToken.None));
        Assert.Contains("not supported yet", windowsError.Message);
        Assert.Contains("Windows", windowsError.Message);
        Assert.IsType<MacOsServiceInstaller>(ServiceInstallerFactory.Create(HostPlatform.MacOs, linux, "x", home.Root, new ScriptedRunner()));
    }
}
