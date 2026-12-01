using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

var builder = Host.CreateApplicationBuilder(args);

builder.AddServiceDefaults();
builder.Services.AddHostedService<MigrationWorker>();

await builder.Build().RunAsync();

/// <summary>
/// Applies database migrations, then stops the host so the process exits and the API can start.
/// There is nothing to migrate until the API's model exists.
/// </summary>
internal sealed class MigrationWorker(
    ILogger<MigrationWorker> logger,
    IHostApplicationLifetime lifetime) : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation("No migrations to apply.");
        lifetime.StopApplication();
        return Task.CompletedTask;
    }
}
