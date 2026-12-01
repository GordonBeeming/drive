namespace Drive.Cli;

/// <summary>
/// Stands in on platforms without an installer yet. Every operation fails with the same clear message
/// rather than pretending, so <c>drive service install</c> never half-works.
/// </summary>
internal sealed class UnsupportedServiceInstaller(string platform, string alternative) : IServiceInstaller
{
    public Task InstallAsync(ServiceInstallRequest request, CancellationToken cancellationToken) =>
        Task.FromException(NotSupported());

    public Task<bool> UninstallAsync(CancellationToken cancellationToken) => Task.FromException<bool>(NotSupported());

    public Task StartAsync(CancellationToken cancellationToken) => Task.FromException(NotSupported());

    public Task<bool> StopAsync(CancellationToken cancellationToken) => Task.FromException<bool>(NotSupported());

    public Task<ServiceStatusReport> GetStatusAsync(CancellationToken cancellationToken) =>
        Task.FromException<ServiceStatusReport>(NotSupported());

    private ServiceInstallException NotSupported() =>
        new($"Installing the background service on {platform} is not supported yet. {alternative}");
}
