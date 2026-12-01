using Drive.Contracts;

namespace Drive.Client.Storage;

public enum HostPlatform
{
    MacOs,
    Linux,
    Windows,
}

/// <summary>
/// Where the CLI and daemon keep config, state, logs and tokens. <c>DRIVE_STATE_DIR</c> moves all of it
/// into one directory, which is how the Aspire development devices and the tests stay out of the real one.
/// </summary>
public sealed class DrivePaths
{
    private const string AppDirectoryName = "drive";

    public DrivePaths(HostPlatform platform, string homeDirectory, Func<string, string?> getEnvironmentVariable)
    {
        ArgumentException.ThrowIfNullOrEmpty(homeDirectory);
        ArgumentNullException.ThrowIfNull(getEnvironmentVariable);

        Platform = platform;
        var overrideDirectory = getEnvironmentVariable(DriveEnvironment.StateDirectory);
        StateDirectoryOverridden = !string.IsNullOrWhiteSpace(overrideDirectory);

        if (StateDirectoryOverridden)
        {
            ConfigDirectory = StateDirectory = Path.GetFullPath(overrideDirectory!);
            return;
        }

        switch (platform)
        {
            case HostPlatform.MacOs:
                ConfigDirectory = StateDirectory = Path.Combine(homeDirectory, "Library", "Application Support", AppDirectoryName);
                break;
            case HostPlatform.Windows:
                ConfigDirectory = StateDirectory = Path.Combine(
                    getEnvironmentVariable("LOCALAPPDATA") is { Length: > 0 } local ? local : Path.Combine(homeDirectory, "AppData", "Local"),
                    AppDirectoryName);
                break;
            default:
                ConfigDirectory = Path.Combine(XdgDirectory(getEnvironmentVariable, "XDG_CONFIG_HOME", homeDirectory, ".config"), AppDirectoryName);
                StateDirectory = Path.Combine(XdgDirectory(getEnvironmentVariable, "XDG_STATE_HOME", homeDirectory, ".local/state"), AppDirectoryName);
                break;
        }
    }

    public HostPlatform Platform { get; }

    /// <summary>True when <c>DRIVE_STATE_DIR</c> picked the directory.</summary>
    public bool StateDirectoryOverridden { get; }

    public string ConfigDirectory { get; }

    public string StateDirectory { get; }

    public string ConfigFile => Path.Combine(ConfigDirectory, "config.json");

    public string TokenFile => Path.Combine(StateDirectory, "tokens.json");

    public string LogsDirectory => Path.Combine(StateDirectory, "logs");

    public string ServiceLogFile => Path.Combine(LogsDirectory, "service.log");

    /// <summary>The paths for the user running this process.</summary>
    public static DrivePaths ForCurrentUser() =>
        new(CurrentPlatform(), Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), Environment.GetEnvironmentVariable);

    public static HostPlatform CurrentPlatform()
    {
        if (OperatingSystem.IsMacOS())
        {
            return HostPlatform.MacOs;
        }

        return OperatingSystem.IsWindows() ? HostPlatform.Windows : HostPlatform.Linux;
    }

    private static string XdgDirectory(Func<string, string?> env, string variable, string home, string fallback)
    {
        // The XDG spec says a relative path in these variables must be ignored.
        var value = env(variable);
        return !string.IsNullOrWhiteSpace(value) && Path.IsPathRooted(value) ? value : Path.Combine(home, fallback);
    }
}
