using Drive.Client;
using Drive.Client.Storage;
using Drive.Contracts.Client;

namespace Drive.Cli;

/// <summary>
/// Everything the commands touch outside the process: the terminal, the stores, the API and the service
/// manager. The real binary builds one with <see cref="CreateDefault"/>; tests build one from fakes.
/// </summary>
internal sealed class CliContext
{
    public required IConsoleIO Console { get; init; }

    public required DrivePaths Paths { get; init; }

    public required ITokenStore Tokens { get; init; }

    public required ConfigStore Config { get; init; }

    public required Func<string, string?> Environment { get; init; }

    /// <summary>Builds a client for an API address that reads and refreshes tokens through the given store.</summary>
    public required Func<Uri, ITokenStore, IDriveApi> CreateApi { get; init; }

    public required Func<IServiceInstaller> CreateServiceInstaller { get; init; }

    public required string MachineName { get; init; }

    public required string PlatformName { get; init; }

    public TimeZoneInfo TimeZone { get; init; } = TimeZoneInfo.Local;

    public static CliContext CreateDefault()
    {
        var paths = DrivePaths.ForCurrentUser();
        return new CliContext
        {
            Console = new SystemConsoleIO(),
            Paths = paths,
            Tokens = TokenStoreFactory.Create(paths),
            Config = new ConfigStore(paths.ConfigFile),
            Environment = System.Environment.GetEnvironmentVariable,
            CreateApi = static (baseAddress, tokens) => DriveApiClient.Create(baseAddress, tokens),
            CreateServiceInstaller = () => ServiceInstallerFactory.CreateDefault(paths),
            MachineName = System.Environment.MachineName,
            PlatformName = paths.Platform switch
            {
                HostPlatform.MacOs => "macos",
                HostPlatform.Windows => "windows",
                _ => "linux",
            },
        };
    }
}
