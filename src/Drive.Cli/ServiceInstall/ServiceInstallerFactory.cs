using Drive.Client.Storage;

namespace Drive.Cli;

internal static class ServiceInstallerFactory
{
    public static IServiceInstaller CreateDefault(DrivePaths paths) =>
        Create(
            paths.Platform,
            paths,
            Environment.GetEnvironmentVariable(ServiceDefaults.LabelEnvironmentVariable) is { Length: > 0 } label ? label : ServiceDefaults.Label,
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            new ProcessRunner());

    public static IServiceInstaller Create(
        HostPlatform platform,
        DrivePaths paths,
        string label,
        string homeDirectory,
        IProcessRunner runner) => platform switch
    {
        HostPlatform.MacOs => new MacOsServiceInstaller(new MacOsServiceOptions(label, homeDirectory, paths, MacOsServiceInstaller.CurrentUserId()), runner),
        HostPlatform.Linux => new UnsupportedServiceInstaller(
            "Linux (a systemd user unit)",
            "Run 'drive service run' under your own process supervisor for now."),
        _ => new UnsupportedServiceInstaller(
            "Windows",
            "Run 'drive service run' in a terminal or a scheduled task for now."),
    };
}
