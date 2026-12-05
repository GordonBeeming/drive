using Drive.Client;
using Drive.Client.Storage;
using Drive.Contracts.Client;

namespace Drive.Cli;

/// <summary>Builds an API client for an address that reads and refreshes tokens through the given store.</summary>
/// <param name="address">API base address.</param>
/// <param name="tokens">Where the client finds and saves tokens.</param>
/// <param name="sessionObserver">Told when the session is signed out, expired or active again; null for one-shot commands.</param>
internal delegate IDriveApi ApiFactory(Uri address, ITokenStore tokens, Action<SessionState, string?>? sessionObserver);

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
    public required ApiFactory CreateApi { get; init; }

    /// <summary>Connects to the running daemon's control socket in the given state directory.</summary>
    public required Func<string, CancellationToken, Task<IDaemonClient>> ConnectDaemon { get; init; }

    public required Func<IServiceInstaller> CreateServiceInstaller { get; init; }

    /// <summary>
    /// How long <c>drive status</c> keeps trying while the service's socket exists but nothing accepts on it,
    /// which is how a service looks for the first moments after it starts or restarts.
    /// </summary>
    public TimeSpan ConnectRetryWindow { get; init; } = TimeSpan.FromSeconds(2);

    public required string MachineName { get; init; }

    public required string PlatformName { get; init; }

    public TimeProvider Clock { get; init; } = TimeProvider.System;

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
            CreateApi = static (baseAddress, tokens, observer) =>
                DriveApiClient.Create(baseAddress, tokens, new DriveClientOptions { SessionObserver = observer }),
            ConnectDaemon = DaemonConnection.ConnectAsync,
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
