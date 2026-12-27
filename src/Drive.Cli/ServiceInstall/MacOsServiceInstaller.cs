using System.Globalization;
using System.Xml.Linq;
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

    private string SetupDirectory => Path.Combine(options.HomeDirectory, "Library", "Application Support", "drive");
    private string HandoffPath => Path.Combine(SetupDirectory, ".homebrew-handoff");

    // Install and explicit removal must agree on the last user decision, including across CLI processes.
    private async ValueTask<IAsyncDisposable> LockServiceAsync(CancellationToken ct)
    {
        try
        {
            return await AtomicFile.LockAsync(Path.Combine(SetupDirectory, ".service.lock"), TimeSpan.FromSeconds(10), ct)
                .ConfigureAwait(false);
        }
        catch (TimeoutException ex)
        {
            throw new ServiceInstallException("Drive service setup is busy. Try the command again when it finishes.", ex);
        }
    }

    private void ClearHandoff()
    {
        if (options.Label == ServiceDefaults.Label && File.Exists(HandoffPath) && new DirectoryInfo(SetupDirectory).LinkTarget is null)
        {
            File.Delete(HandoffPath);
        }
    }

    private bool HasMatchingHandoff(ServiceInstallRequest request)
    {
        if (options.Label != ServiceDefaults.Label || !Guid.TryParseExact(request.HomebrewHandoff, "D", out _)
            || !File.Exists(HandoffPath) || new FileInfo(HandoffPath).LinkTarget is not null
            || new DirectoryInfo(SetupDirectory).LinkTarget is not null)
        {
            return false;
        }

        // The installer writes uid, version, attempt id, decision, state folder and reinstall receipt.
        var fields = File.ReadAllLines(HandoffPath);
        return fields.Length == 6 && fields[0] == options.UserId.ToString(CultureInfo.InvariantCulture)
            && fields[2] == request.HomebrewHandoff && fields[3] == "present"
            && fields[4] == (request.StateDirectoryOverride ?? string.Empty);
    }

    public async Task InstallAsync(ServiceInstallRequest request, CancellationToken cancellationToken)
    {
        await using var serviceLock = await LockServiceAsync(cancellationToken).ConfigureAwait(false);
        if (request.HomebrewHandoff is not null && !HasMatchingHandoff(request))
        {
            throw new ServiceInstallException("The Homebrew setup request was withdrawn or replaced. The service was left unchanged.");
        }

        Directory.CreateDirectory(options.LaunchAgentsDirectory);
        PrepareLog(rotate: true);

        var environment = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!string.IsNullOrEmpty(request.StateDirectoryOverride))
        {
            environment[DriveEnvironment.StateDirectory] = request.StateDirectoryOverride;
        }

        if (BinaryLocator.HostAppFor(request.BinaryPath) is { } hostApp)
        {
            environment[Drive.Sync.FileProvider.FileProviderOptions.HostAppVariable] = hostApp;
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
        // A successful manual install also supersedes a worker waiting with older state settings.
        if (request.HomebrewHandoff is null || HasMatchingHandoff(request))
        {
            ClearHandoff();
        }
    }

    public async Task<bool> UninstallAsync(CancellationToken cancellationToken)
    {
        await using var serviceLock = await LockServiceAsync(cancellationToken).ConfigureAwait(false);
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

        // Explicit removal supersedes a failed Homebrew upgrade, even if it left no plist.
        // The cask keeps its handoff under the default home regardless of DRIVE_STATE_DIR.
        ClearHandoff();

        return removedAnything;
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(options.PlistPath))
        {
            throw new ServiceInstallException("The service is not installed. Run 'drive service install' first.");
        }

        // A plist that names a binary which has since moved (an upgrade, a removed app) would be loaded and then
        // fail to launch every ten seconds with nothing on screen, so say so here instead.
        if (InstalledBinary() is { } binary && !File.Exists(binary))
        {
            throw new ServiceInstallException(
                $"The service is set to run '{binary}', which no longer exists (moved or upgraded). Run 'drive service install' to point it at this install.");
        }

        var loaded = await IsLoadedAsync(cancellationToken).ConfigureAwait(false);

        // Renaming a log launchd has open would send the running service's output to the renamed file. A loaded
        // job is rotated by the service itself (copy and truncate); only an unloaded one is rotated here.
        PrepareLog(rotate: !loaded);

        if (!loaded)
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

        var binary = installed ? InstalledBinary() : null;
        return new ServiceStatusReport(
            options.Label,
            installed,
            Loaded: print.Succeeded,
            Running: state?.Running ?? false,
            state?.Pid,
            state?.LastExitCode,
            options.PlistPath,
            options.Paths.ServiceLogFile,
            binary,
            binary is null || File.Exists(binary));
    }

    /// <summary>The binary the installed plist runs, read back from the file launchd will use. Null when unreadable.</summary>
    internal string? InstalledBinary()
    {
        try
        {
            // A plist begins with Apple's DOCTYPE and its public DTD address. The DOCTYPE is skipped and no resolver is
            // set, so reading this file can never fetch anything or expand an entity, whatever the file contains.
            var settings = new System.Xml.XmlReaderSettings { DtdProcessing = System.Xml.DtdProcessing.Ignore, XmlResolver = null };
            using var reader = System.Xml.XmlReader.Create(options.PlistPath, settings);
            var plist = XDocument.Load(reader);
            var keys = plist.Descendants("key");
            var arguments = keys.FirstOrDefault(k => k.Value == "ProgramArguments")?.ElementsAfterSelf().FirstOrDefault();
            return arguments?.Elements("string").FirstOrDefault()?.Value;
        }
        catch (Exception ex) when (ex is IOException or System.Xml.XmlException)
        {
            // A missing or damaged plist is reported by status as not installed or not loadable; this is only a hint.
            return null;
        }
    }

    /// <summary>
    /// Rotates the log if it is large, then makes sure the folder and file are readable by this user only.
    /// launchd creates a missing log with the default mode, which would let other users read file names and
    /// errors from the sync service, so the file exists first with the right mode.
    /// </summary>
    private void PrepareLog(bool rotate)
    {
        var logs = options.Paths.LogsDirectory;
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(logs);
            if (rotate)
            {
                LogRotation.RotateIfNeeded(options.Paths.ServiceLogFile);
            }

            return;
        }

        const UnixFileMode folderMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        Directory.CreateDirectory(logs, folderMode);
        File.SetUnixFileMode(logs, folderMode);
        if (rotate)
        {
            LogRotation.RotateIfNeeded(options.Paths.ServiceLogFile);
        }

        var file = options.Paths.ServiceLogFile;
        if (!File.Exists(file))
        {
            using var created = new FileStream(
                file,
                new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.ReadWrite, UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite });
        }

        File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite);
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
