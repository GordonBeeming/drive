using Microsoft.EntityFrameworkCore;

namespace Drive.Api.Data;

public static class DataSetup
{
    /// <summary>
    /// Registers the database. The API retries transient failures; the migrator turns that off because it
    /// holds a SQL application lock on one connection for the length of a sweep.
    /// </summary>
    public static IServiceCollection AddDriveDatabase(this IServiceCollection services, bool retryOnFailure, int commandTimeoutSeconds)
    {
        services.AddDbContext<DriveDbContext>((provider, options) =>
        {
            var connection = provider.GetRequiredService<IConfiguration>().GetConnectionString("drivedb")
                ?? throw new InvalidOperationException("The drivedb connection string is not configured.");
            options.UseSqlServer(connection, sql =>
            {
                if (retryOnFailure)
                {
                    sql.EnableRetryOnFailure(maxRetryCount: 3, maxRetryDelay: TimeSpan.FromSeconds(5), errorNumbersToAdd: null);
                }

                sql.CommandTimeout(commandTimeoutSeconds);

                // No MaxBatchSize override: measured against SQL Server, 500 made a 500-item commit about four times slower
                // than the provider default.
            });
            options.UseQueryTrackingBehavior(QueryTrackingBehavior.NoTracking);
            options.AddInterceptors(new CommandCountingInterceptor());
        });
        return services;
    }
}
