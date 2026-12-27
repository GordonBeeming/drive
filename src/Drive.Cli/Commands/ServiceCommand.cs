using System.CommandLine;
using System.Text;
using Drive.Cli.Output;
using Drive.Contracts;
using Drive.Sync.State;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Hosting;

namespace Drive.Cli.Commands;

/// <summary>The <c>drive service</c> command group.</summary>
internal static class ServiceCommand
{
    private const int DefaultLogLines = 100;
    private const int TailWindowBytes = 1024 * 1024;
    private static readonly TimeSpan FollowPollInterval = TimeSpan.FromMilliseconds(400);

    public static Command Create(CliContext context)
    {
        var service = new Command("service", "Manage the background sync service.");
        service.Subcommands.Add(CreateInstall(context));
        service.Subcommands.Add(CreateUninstall(context));
        service.Subcommands.Add(CreateStart(context));
        service.Subcommands.Add(CreateStop(context));
        service.Subcommands.Add(CreateStatus(context));
        service.Subcommands.Add(CreateLogs(context));
        service.Subcommands.Add(CreateReset(context));
        service.Subcommands.Add(CreateRun(context));
        service.Subcommands.Add(CreateCheck(context));
        return service;
    }

    private static Command CreateInstall(CliContext context)
    {
        var binary = new Option<string?>("--binary") { Description = "Path of the drive binary the service should run. Defaults to this one." };
        var install = new Command("install", "Install the service for your user and start it. Safe to repeat; it replaces the earlier install.") { binary };
        install.SetHandler(context, (parse, ct) => InstallAsync(context, parse.GetValue(binary), ct));
        return install;
    }

    private static Command CreateUninstall(CliContext context)
    {
        var uninstall = new Command("uninstall", "Stop the service and remove it.");
        uninstall.SetHandler(context, (_, ct) => UninstallAsync(context, ct));
        return uninstall;
    }

    private static Command CreateStart(CliContext context)
    {
        var start = new Command("start", "Start the installed service.");
        start.SetHandler(context, (_, ct) => StartAsync(context, ct));
        return start;
    }

    private static Command CreateStop(CliContext context)
    {
        var stop = new Command("stop", "Stop the service until you start it again or log in again. It stays installed.");
        stop.SetHandler(context, (_, ct) => StopAsync(context, ct));
        return stop;
    }

    private static Command CreateStatus(CliContext context)
    {
        var json = CommandHelpers.JsonOption();
        var status = new Command("status", "Show whether the service is installed and running.") { json };
        status.SetHandler(context, (parse, ct) => StatusAsync(context, parse.GetValue(json), ct));
        return status;
    }

    private static Command CreateLogs(CliContext context)
    {
        var follow = new Option<bool>("-f", "--follow") { Description = "Keep running and print new lines as they are written." };
        var lines = new Option<int>("-n", "--lines")
        {
            Description = "How many of the latest lines to show.",
            DefaultValueFactory = _ => DefaultLogLines,
        };
        var logs = new Command("logs", "Show the service log.") { follow, lines };
        logs.SetHandler(context, (parse, ct) => LogsAsync(context, parse.GetValue(follow), parse.GetValue(lines), ct));
        return logs;
    }

    private static Command CreateReset(CliContext context)
    {
        var mount = new Argument<string?>("mount") { Description = "Mount name or id. Every attached mount when omitted.", Arity = ArgumentArity.ZeroOrOne };
        var yes = new Option<bool>("--yes", "-y") { Description = "Do not ask for confirmation." };
        var reset = new Command("reset", "Drop the local sync state and rebuild it from the server. Files in your folders are kept.") { mount, yes };
        reset.SetHandler(context, (parse, ct) => ResetAsync(context, parse.GetValue(mount), parse.GetValue(yes), ct));
        return reset;
    }

    internal static async Task<int> ResetAsync(CliContext context, string? mount, bool yes, CancellationToken cancellationToken)
    {
        if (!yes)
        {
            if (!context.Console.IsInputInteractive)
            {
                throw new UsageException("Resetting needs confirmation. Pass --yes to confirm without a prompt.");
            }

            var answer = context.Console.Prompt(
                $"This forgets the local sync state of {(mount is null ? "every attached mount" : $"'{mount}'")} and rebuilds it from the server. Files in your folders stay. Continue? [y/N] ");
            if (!string.Equals(answer?.Trim(), "y", StringComparison.OrdinalIgnoreCase) && !string.Equals(answer?.Trim(), "yes", StringComparison.OrdinalIgnoreCase))
            {
                context.Console.Out.WriteLine("Nothing was reset.");
                return ExitCodes.Failure;
            }
        }

        await using var daemon = await context.ConnectDaemon(context.Paths.StateDirectory, cancellationToken).ConfigureAwait(false);
        var mounts = await DaemonCommands.MountNamesAsync(daemon, mount, cancellationToken).ConfigureAwait(false);
        foreach (var name in mounts)
        {
            if (await daemon.ResetAsync(name, cancellationToken).ConfigureAwait(false) is { } progress)
            {
                context.Console.Out.WriteLine($"Reset accepted for {name}. Still starting. {progress}");
            }
        }

        context.Console.Out.WriteLine(mounts.Count == 0 ? "No mounts are attached." : $"Reset {string.Join(", ", mounts)}.");
        return ExitCodes.Success;
    }

    private static Command CreateRun(CliContext context)
    {
        var run = new Command("run", "Run the sync service in the foreground until stopped. The installed service runs this.");
        run.SetHandler(context, async (_, cancellationToken) =>
        {
            var builder = Host.CreateApplicationBuilder();
            ServiceEngine.RegisterEngine(builder.Services, context);
            using var host = builder.Build();
            await host.RunAsync(cancellationToken);
            return ExitCodes.Success;
        });

        return run;
    }

    private static Command CreateCheck(CliContext context)
    {
        var check = new Command("check", "Check that this install can run the sync service.");
        check.SetHandler(context, (_, _) => Task.FromResult(Check(context, StateStoreProbe.OpenAndClose)));
        return check;
    }

    /// <summary>
    /// Opens and closes a throwaway state database through <paramref name="open"/>. That is the first thing the service does, and
    /// it is where a missing or unloadable SQLite library shows up, so it proves the install without sign-in, the
    /// keychain or the network.
    /// </summary>
    internal static int Check(CliContext context, Action<string> open)
    {
        string? directory = null;
        try
        {
            directory = Directory.CreateTempSubdirectory("drive-check-").FullName;
            open(Path.Combine(directory, "state.db"));
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException
            or SqliteException or IOException or UnauthorizedAccessException
            or TypeInitializationException or System.Reflection.TargetInvocationException)
        {
            var cause = Unwrap(ex);
            // The loader's message lists every path it tried; the first sentence is the part a person reads.
            var firstLine = cause.Message.Split('\n', 2)[0];
            var sentenceEnd = firstLine.IndexOf(". ", StringComparison.Ordinal);
            var detail = (sentenceEnd > 0 ? firstLine[..(sentenceEnd + 1)] : firstLine).Trim().TrimEnd(':');
            throw new CommandFailedException(
                cause is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException
                    ? $"This install cannot load the SQLite library the sync service needs: {detail}"
                    : $"This install cannot open the sync state database: {detail}",
                ex);
        }
        finally
        {
            if (directory is not null)
            {
                TryDelete(directory);
            }
        }

        context.Console.Out.WriteLine("The sync service can run on this install.");
        return ExitCodes.Success;
    }

    /// <summary>Static initializers and reflection wrap the real cause, which is the part worth showing.</summary>
    private static Exception Unwrap(Exception ex)
    {
        while (ex is TypeInitializationException or System.Reflection.TargetInvocationException && ex.InnerException is { } inner)
        {
            ex = inner;
        }

        return ex;
    }

    private static void TryDelete(string directory)
    {
        try
        {
            Directory.Delete(directory, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A leftover empty temp folder must not turn a passing check into a failure, but it is worth saying.
            Console.Error.WriteLine($"warning: could not remove {directory}: {ex.Message}");
        }
    }

    internal static async Task<int> InstallAsync(CliContext context, string? binaryOption, CancellationToken cancellationToken)
    {
        var binary = BinaryLocator.Resolve(binaryOption, Environment.ProcessPath);
        var installer = context.CreateServiceInstaller();
        await installer.InstallAsync(
            new ServiceInstallRequest(binary, context.Paths.StateDirectoryOverridden ? context.Paths.StateDirectory : null,
                Environment.GetEnvironmentVariable("DRIVE_HOMEBREW_HANDOFF")),
            cancellationToken).ConfigureAwait(false);

        context.Console.Out.WriteLine($"Installed and started the service, running {binary}.");
        context.Console.Out.WriteLine($"Log: {context.Paths.ServiceLogFile}");
        return ExitCodes.Success;
    }

    internal static async Task<int> UninstallAsync(CliContext context, CancellationToken cancellationToken)
    {
        var removed = await context.CreateServiceInstaller().UninstallAsync(cancellationToken).ConfigureAwait(false);
        context.Console.Out.WriteLine(removed ? "Removed the service." : "The service was not installed.");
        return ExitCodes.Success;
    }

    internal static async Task<int> StartAsync(CliContext context, CancellationToken cancellationToken)
    {
        await context.CreateServiceInstaller().StartAsync(cancellationToken).ConfigureAwait(false);
        context.Console.Out.WriteLine("Started the service.");
        return ExitCodes.Success;
    }

    internal static async Task<int> StopAsync(CliContext context, CancellationToken cancellationToken)
    {
        var stopped = await context.CreateServiceInstaller().StopAsync(cancellationToken).ConfigureAwait(false);
        context.Console.Out.WriteLine(stopped ? "Stopped the service." : "The service was not running.");
        return ExitCodes.Success;
    }

    internal static async Task<int> StatusAsync(CliContext context, bool json, CancellationToken cancellationToken)
    {
        var report = await context.CreateServiceInstaller().GetStatusAsync(cancellationToken).ConfigureAwait(false);

        if (json)
        {
            CommandHelpers.WriteJson(context, report, CliJsonContext.Default.ServiceStatusReport);
            return ExitCodes.Success;
        }

        var running = report.Running
            ? $"running (pid {report.Pid?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "unknown"})"
            : report.Loaded ? "loaded but not running" : "stopped";
        context.Console.Out.WriteLine($"Label:     {report.Label}");
        context.Console.Out.WriteLine($"Installed: {(report.Installed ? "yes" : "no")}");
        context.Console.Out.WriteLine($"State:     {running}");
        if (report.LastExitCode is { } code and not 0)
        {
            context.Console.Out.WriteLine($"Last exit: {code}");
        }

        if (report.BinaryPath is not null)
        {
            context.Console.Out.WriteLine($"Binary:    {report.BinaryPath}{(report.BinaryExists ? string.Empty : " (missing)")}");
        }

        context.Console.Out.WriteLine($"Log:       {report.LogFile}");
        if (!report.BinaryExists)
        {
            context.Console.Error.WriteLine("warning: the service points at a binary that no longer exists. Run 'drive service install' to repair it.");
        }

        return ExitCodes.Success;
    }

    internal static async Task<int> LogsAsync(CliContext context, bool follow, int lines, CancellationToken cancellationToken)
    {
        if (lines < 1)
        {
            throw new UsageException("--lines must be at least 1.");
        }

        var path = context.Paths.ServiceLogFile;
        long position = 0;
        if (File.Exists(path))
        {
            var (text, end) = ReadTail(path, lines);
            context.Console.Out.Write(text);
            position = end;
        }
        else if (!follow)
        {
            context.Console.Error.WriteLine($"No log yet at {path}.");
            return ExitCodes.Success;
        }

        if (!follow)
        {
            return ExitCodes.Success;
        }

        try
        {
            while (true)
            {
                await Task.Delay(FollowPollInterval, cancellationToken).ConfigureAwait(false);
                position = ReadAppended(context.Console.Out, path, position);
            }
        }
        catch (OperationCanceledException)
        {
            // Ctrl-C is how following ends, so it is a normal exit rather than an error.
            return ExitCodes.Success;
        }
    }

    /// <summary>The last <paramref name="lines"/> lines of the file and the offset they end at.</summary>
    internal static (string Text, long End) ReadTail(string path, int lines)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var length = stream.Length;
        var start = Math.Max(0, length - TailWindowBytes);
        stream.Seek(start, SeekOrigin.Begin);

        var buffer = new byte[length - start];
        stream.ReadExactly(buffer);
        var text = Encoding.UTF8.GetString(buffer);

        if (start > 0)
        {
            // The window began mid-line; drop the fragment.
            var firstBreak = text.IndexOf('\n', StringComparison.Ordinal);
            text = firstBreak < 0 ? string.Empty : text[(firstBreak + 1)..];
        }

        var all = text.Split('\n');
        var hasTrailingNewline = text.EndsWith('\n');
        var content = hasTrailingNewline ? all[..^1] : all;
        var tail = content.Length > lines ? content[^lines..] : content;
        var joined = string.Join('\n', tail);
        return (tail.Length == 0 ? string.Empty : joined + (hasTrailingNewline ? "\n" : string.Empty), length);
    }

    /// <summary>Writes whatever was appended after <paramref name="position"/>. A shorter file means it was rotated, so it is read from the start.</summary>
    private static long ReadAppended(TextWriter output, string path, long position)
    {
        if (!File.Exists(path))
        {
            return 0;
        }

        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (stream.Length < position)
        {
            position = 0;
        }

        if (stream.Length == position)
        {
            return position;
        }

        stream.Seek(position, SeekOrigin.Begin);
        var buffer = new byte[stream.Length - position];
        stream.ReadExactly(buffer);
        output.Write(Encoding.UTF8.GetString(buffer));
        output.Flush();
        return stream.Length;
    }
}
