namespace Drive.Cli;

/// <summary>Registers the daemon with the operating system's per-user service manager.</summary>
internal interface IServiceInstaller
{
    /// <summary>Writes the service definition and loads it, replacing any earlier one. Starts at once on platforms that run at load.</summary>
    Task InstallAsync(ServiceInstallRequest request, CancellationToken cancellationToken);

    /// <summary>Stops the service and removes its definition. Succeeds when it was never installed.</summary>
    Task<bool> UninstallAsync(CancellationToken cancellationToken);

    /// <summary>Starts an installed service. A no-op when it is already running.</summary>
    Task StartAsync(CancellationToken cancellationToken);

    /// <summary>Stops the service until the next start or login. The definition stays installed.</summary>
    Task<bool> StopAsync(CancellationToken cancellationToken);

    Task<ServiceStatusReport> GetStatusAsync(CancellationToken cancellationToken);
}

/// <param name="BinaryPath">Absolute path of the <c>drive</c> binary the service runs.</param>
/// <param name="StateDirectoryOverride">The <c>DRIVE_STATE_DIR</c> in effect at install time, so the service uses the same state as the shell that installed it.</param>
/// <param name="HomebrewHandoff">The pending setup identifier. A manual install has none.</param>
internal sealed record ServiceInstallRequest(string BinaryPath, string? StateDirectoryOverride, string? HomebrewHandoff = null);

/// <summary>What the service manager says about the service, for <c>drive service status</c>.</summary>
internal sealed record ServiceStatusReport(
    string Label,
    bool Installed,
    bool Loaded,
    bool Running,
    int? Pid,
    int? LastExitCode,
    string DefinitionPath,
    string LogFile,
    string? BinaryPath = null,
    bool BinaryExists = true);

/// <summary>A service operation failed or is not available on this platform. The message is for the user.</summary>
internal sealed class ServiceInstallException : Exception
{
    public ServiceInstallException(string message)
        : base(message)
    {
    }

    public ServiceInstallException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
