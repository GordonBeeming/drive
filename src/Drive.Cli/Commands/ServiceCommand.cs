using System.CommandLine;
using Drive.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Drive.Cli.Commands;

/// <summary>The <c>drive service</c> command group.</summary>
internal static class ServiceCommand
{
    public static Command Create()
    {
        var service = new Command("service", "Manage the background sync service.");
        service.Subcommands.Add(CreateRun());
        return service;
    }

    private static Command CreateRun()
    {
        var run = new Command("run", "Run the sync service in the foreground until stopped.");
        run.SetAction(async (_, cancellationToken) =>
        {
            var builder = Host.CreateApplicationBuilder();
            builder.Services.AddHostedService<IdleService>();
            using var host = builder.Build();
            await host.RunAsync(cancellationToken);
            return 0;
        });

        return run;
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
