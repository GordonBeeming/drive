using Drive.Contracts.Client;
using Drive.Sync.Platform;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Drive.Sync;

/// <summary>Registers the sync daemon with a generic host.</summary>
public static class DriveSyncServiceCollectionExtensions
{
    /// <summary>
    /// Adds the sync daemon and the hosted service that runs it: it starts with the host and stops with it.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="api">The API client, signed in as this device.</param>
    /// <param name="adapters">Builds the platform adapter for each attached mount.</param>
    /// <param name="configure">Sets the state directory, the device name and the optional limits.</param>
    public static IServiceCollection AddDriveSync(
        this IServiceCollection services,
        IDriveApi api,
        IPlatformAdapterFactory adapters,
        Action<DriveSyncOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(api);
        ArgumentNullException.ThrowIfNull(adapters);
        ArgumentNullException.ThrowIfNull(configure);

        var options = new DriveSyncOptions();
        configure(options);
        options.Validate();

        services.AddSingleton(options);
        services.AddSingleton(sp => new SyncDaemon(api, adapters, options, sp.GetService<ILoggerFactory>()));
        services.AddHostedService<SyncHostedService>();
        return services;
    }
}

/// <summary>Runs the <see cref="SyncDaemon"/> for the life of the host.</summary>
internal sealed class SyncHostedService(SyncDaemon daemon) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken) => daemon.StartAsync(cancellationToken);

    public Task StopAsync(CancellationToken cancellationToken) => daemon.StopAsync();
}
