using Drive.Api.Auth;
using Drive.Api.Data;
using Drive.Api.Infrastructure;
using Drive.Api.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Drive.Api.Migrator;

/// <summary>The ops console's host: the same database and storage setup as the API, plus its two commands.</summary>
public static class OpsHost
{
    public const string MigrateVerb = "migrate";
    public const string CutoverVerb = "cutover";
    public const string SweepVerb = "sweep";

    /// <summary>Makes <c>migrate</c> run the cutover as well, for an environment with no old writer to wait for.</summary>
    public const string CutoverFlag = "--cutover";

    public static HostApplicationBuilder CreateBuilder(string[] args)
    {
        var builder = Host.CreateApplicationBuilder(args);
        builder.AddServiceDefaults();

        // Statement-level SQL is noise for a job that runs once; warnings and errors still show.
        builder.Logging.AddFilter("Microsoft.EntityFrameworkCore", LogLevel.Warning);

        builder.Services.Configure<DriveOptions>(builder.Configuration.GetSection(DriveOptions.SectionName));
        builder.Services.Configure<SweepOptions>(builder.Configuration.GetSection("Drive:Sweep"));
        builder.Services.AddSingleton(TimeProvider.System);

        // No retry strategy: the sweep keeps one connection open for its SQL application lock.
        builder.Services.AddDriveDatabase(retryOnFailure: false, commandTimeoutSeconds: 120);
        builder.Services.AddDriveIdentity();
        builder.Services.AddBlobChunkStore();

        builder.Services.AddTransient<MigrateCommand>();
        builder.Services.AddTransient<SweepCommand>();
        return builder;
    }
}

/// <summary>Retention and batching for the sweep. Every value has a default; config only overrides.</summary>
public sealed class SweepOptions
{
    public int BatchSize { get; set; } = 1000;

    public int ChangeRetentionDays { get; set; } = 30;

    public int VersionsToKeep { get; set; } = 10;

    public int VersionRetentionDays { get; set; } = 30;

    public int DeletedNodeRetentionDays { get; set; } = 30;

    public int FinishedSessionRetentionDays { get; set; } = 7;

    /// <summary>A chunk younger than this is never removed, so one uploaded for a commit still in flight survives.</summary>
    public int MinChunkAgeHours { get; set; } = 48;
}
