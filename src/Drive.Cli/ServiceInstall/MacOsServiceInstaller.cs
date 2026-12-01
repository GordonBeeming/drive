using System.Globalization;
using System.Runtime.InteropServices;
using Drive.Client.Storage;
using Drive.Contracts;

namespace Drive.Cli;

internal sealed record MacOsServiceOptions(string Label, string HomeDirectory, DrivePaths Paths, uint UserId)
{
    public string LaunchAgentsDirectory => Path.Combine(HomeDirectory, "Library", "LaunchAgents");

    public string PlistPath => Path.Combine(LaunchAgentsDirectory, $"{Label}.plist");

    /// <summary>The domain of the logged-in GUI session, where per-user agents live.</summary>
    public string Domain => $"gui/{UserId.ToString(CultureInfo.InvariantCulture)}";

    public string Target => $"{Domain}/{Label}";
}

/// <summary>
/// A per-user LaunchAgent managed with <c>launchctl</c>'s modern verbs: <c>bootstrap</c> to load,
/// <c>bootout</c> to unload, <c>kickstart</c> to start and <c>print</c> to read state. The agent lives in
/// the user's GUI domain so it can reach the Keychain, which a system daemon cannot.
/// </summary>
internal sealed partial class MacOsServiceInstaller(MacOsServiceOptions options, IProcessRunner runner) : IServiceInstaller
{
    private const string Launchctl = "launchctl";
    private const int BootstrapAttempts = 3;

    public async Task InstallAsync(ServiceInstallRequest request, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(options.LaunchAgentsDirectory);
        Directory.CreateDirectory(options.Paths.LogsDirectory);
        LogRotation.RotateIfNeeded(options.Paths.ServiceLogFile);

        var environment = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!string.IsNullOrEmpty(request.StateDirectoryOverride))
        {
            environment[DriveEnvironment.StateDirectory] = request.StateDirectoryOverride;
        }

        var plist = LaunchAgentPlist.Render(
            options.Label,
            [request.BinaryPath, "service", "run"],
            options.Paths.ServiceLogFile,
            options.HomeDirectory,
            environment);
        await File.WriteAllTextAsync(options.PlistPath, plist, cancellationToken).ConfigureAwait(false);

        // Re-installing must pick up the new plist, and launchd keeps serving the old one until it is unloaded.
        if (await IsLoadedAsync(cancellationToken).ConfigureAwait(false))
        {
            await BootoutAsync(cancellationToken).ConfigureAwait(false);
        }

        await BootstrapAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<bool> UninstallAsync(CancellationToken cancellationToken)
    {
        var removedAnything = false;
        if (await IsLoadedAsync(cancellationToken).ConfigureAwait(false))
        {
            await BootoutAsync(cancellationToken).ConfigureAwait(false);
            removedAnything = true;
        }

        if (File.Exists(options.PlistPath))
        {
            File.Delete(options.PlistPath);
            removedAnything = true;
        }

        return removedAnything;
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(options.PlistPath))
        {
            throw new ServiceInstallException("The service is not installed. Run 'drive service install' first.");
        }

        LogRotation.RotateIfNeeded(options.Paths.ServiceLogFile);

        if (!await IsLoadedAsync(cancellationToken).ConfigureAwait(false))
        {
            await BootstrapAsync(cancellationToken).ConfigureAwait(false);
            return;
        }

        // Without -k, kickstart leaves a running service alone and starts one that is loaded but not running.
        await RunAsync(["kickstart", options.Target], "start the service", cancellationToken).ConfigureAwait(false);
    }

    public async Task<bool> StopAsync(CancellationToken cancellationToken)
    {
        if (!await IsLoadedAsync(cancellationToken).ConfigureAwait(false))
        {
            return false;
        }

        // KeepAlive restarts a killed service, so stopping means unloading it.
        await BootoutAsync(cancellationToken).ConfigureAwait(false);
        return true;
    }

    public async Task<ServiceStatusReport> GetStatusAsync(CancellationToken cancellationToken)
    {
        var installed = File.Exists(options.PlistPath);
        var print = await runner.RunAsync(Launchctl, ["print", options.Target], cancellationToken).ConfigureAwait(false);
        var state = print.Succeeded ? LaunchctlPrint.Parse(print.StandardOutput) : null;

        return new ServiceStatusReport(
            options.Label,
            installed,
            Loaded: print.Succeeded,
            Running: state?.Running ?? false,
            state?.Pid,
            state?.LastExitCode,
            options.PlistPath,
            options.Paths.ServiceLogFile);
    }

    /// <summary>The numeric id of the user running this process, which names their launchd GUI domain.</summary>
    public static uint CurrentUserId() => OperatingSystem.IsMacOS() ? GetUserId() : 0;

    [LibraryImport("/usr/lib/libSystem.B.dylib", EntryPoint = "getuid")]
    private static partial uint GetUserId();

    private async Task<bool> IsLoadedAsync(CancellationToken cancellationToken) =>
        (await runner.RunAsync(Launchctl, ["print", options.Target], cancellationToken).ConfigureAwait(false)).Succeeded;

    private Task BootoutAsync(CancellationToken cancellationToken) =>
        RunAsync(["bootout", options.Target], "unload the service", cancellationToken);

    private async Task BootstrapAsync(CancellationToken cancellationToken)
    {
        // Loading right after an unload can fail with an I/O error while launchd finishes tearing the
        // old job down, so retry briefly before reporting it.
        ProcessResult? last = null;
        for (var attempt = 1; attempt <= BootstrapAttempts; attempt++)
        {
            last = await runner.RunAsync(Launchctl, ["bootstrap", options.Domain, options.PlistPath], cancellationToken).ConfigureAwait(false);
            if (last.Succeeded)
            {
                return;
            }

            if (attempt < BootstrapAttempts)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(400), cancellationToken).ConfigureAwait(false);
            }
        }

        throw new ServiceInstallException($"launchctl could not load the service: {last?.Summary}");
    }

    private async Task RunAsync(IReadOnlyList<string> arguments, string purpose, CancellationToken cancellationToken)
    {
        var result = await runner.RunAsync(Launchctl, arguments, cancellationToken).ConfigureAwait(false);
        if (!result.Succeeded)
        {
            throw new ServiceInstallException($"launchctl could not {purpose}: {result.Summary}");
        }
    }
}

/// <summary>Reads the few fields <c>drive service status</c> needs out of <c>launchctl print</c>.</summary>
internal sealed record LaunchctlPrint(bool Running, int? Pid, int? LastExitCode)
{
    public static LaunchctlPrint Parse(string output)
    {
        string? state = null;
        int? pid = null;
        int? lastExit = null;

        foreach (var raw in output.Split('\n'))
        {
            var line = raw.Trim();

            // Only the service's own top-level fields count; nested blocks repeat some of these names.
            if (raw.Length == 0 || raw[0] != '\t' || (raw.Length > 1 && raw[1] == '\t'))
            {
                continue;
            }

            if (TryValue(line, "state", out var value))
            {
                state = value;
            }
            else if (TryValue(line, "pid", out value) && int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedPid))
            {
                pid = parsedPid;
            }
            else if ((TryValue(line, "last exit code", out value) || TryValue(line, "last exit status", out value))
                && int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedExit))
            {
                lastExit = parsedExit;
            }
        }

        return new LaunchctlPrint(string.Equals(state, "running", StringComparison.Ordinal), pid, lastExit);
    }

    private static bool TryValue(string line, string key, out string value)
    {
        var prefix = $"{key} = ";
        if (line.StartsWith(prefix, StringComparison.Ordinal))
        {
            value = line[prefix.Length..].Trim();
            return true;
        }

        value = string.Empty;
        return false;
    }
}
