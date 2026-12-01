using Drive.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Drive.Cli.Commands;

/// <summary>
/// The single place the sync engine joins the <c>drive service run</c> host. Until the engine exists it
/// registers <see cref="IdleService"/>, which only reports its configuration and waits to be stopped.
/// </summary>
internal static class ServiceEngine
{
    public static IServiceCollection RegisterEngine(IServiceCollection services)
    {
        services.AddHostedService<IdleService>();
        return services;
    }
}

/// <summary>Stands in for the daemon until the sync engine lands: reports its configuration and waits to be stopped.</summary>
internal sealed class IdleService(ILogger<IdleService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation(
            "Service running. Api={ApiUrl} State={StateDirectory} Sync={SyncFolder} Device={DeviceName}",
            Environment.GetEnvironmentVariable(DriveEnvironment.ApiUrl),
            Environment.GetEnvironmentVariable(DriveEnvironment.StateDirectory),
            Environment.GetEnvironmentVariable(DriveEnvironment.SyncFolder),
            Environment.GetEnvironmentVariable(DriveEnvironment.DeviceName));

        try
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            logger.LogInformation("Service stopping.");
        }
    }
}
