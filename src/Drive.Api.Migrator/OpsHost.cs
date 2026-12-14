using Drive.Api.Auth;
using Drive.Api.Data;
using Drive.Api.Infrastructure;
using Drive.Api.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Drive.Api.Migrator;

/// <summary>The lines the ops console prints that alerts and queries key on.</summary>
public static class OpsConsole
{
    /// <summary>Starts the line printed on stderr whenever a verb exits non-zero or throws.</summary>
    public const string FailureMarker = "Job failed";

    /// <summary>Starts the log line a finished sweep writes.</summary>
    public const string SweepDoneMarker = "Sweep done";
}

/// <summary>Runs one verb and reports a failure in a form the job's alerts can match.</summary>
public static class OpsRunner
{
    public static async Task<int> RunAsync(string[] args, TextWriter error, CancellationToken ct, Action<HostApplicationBuilder>? configure = null)
    {
        if (args.Length == 0 || args[0] is not (OpsHost.MigrateVerb or OpsHost.CutoverVerb or OpsHost.SweepVerb or OpsHost.GrantVerb))
        {
            await error.WriteLineAsync($"{OpsConsole.FailureMarker}: usage: Drive.Api.Migrator <{OpsHost.MigrateVerb} [{OpsHost.CutoverFlag}]|{OpsHost.CutoverVerb}|{OpsHost.SweepVerb}|{OpsHost.GrantVerb}>").ConfigureAwait(false);
            return 2;
        }

        var verb = args[0];
        try
        {
            var cutoverFlag = args.Skip(1).Contains(OpsHost.CutoverFlag);
            var builder = OpsHost.CreateBuilder(args[1..].Where(a => a != OpsHost.CutoverFlag).ToArray());
            configure?.Invoke(builder);
            using var host = builder.Build();
            var code = verb switch
            {
                OpsHost.MigrateVerb => await host.Services.GetRequiredService<MigrateCommand>().RunAsync(ct, cutoverFlag).ConfigureAwait(false),
                OpsHost.CutoverVerb => await host.Services.GetRequiredService<MigrateCommand>().CutoverAsync(ct).ConfigureAwait(false),
                OpsHost.GrantVerb => await host.Services.GetRequiredService<GrantCommand>().RunAsync(ct).ConfigureAwait(false),
                _ => await host.Services.GetRequiredService<SweepCommand>().RunAsync(ct).ConfigureAwait(false),
            };
            if (code != 0)
            {
                await error.WriteLineAsync($"{OpsConsole.FailureMarker}: {verb} exited with code {code}; the lines above say why.").ConfigureAwait(false);
            }

            return code;
        }
        catch (Exception ex)
        {
            // The top of a one-shot job: whatever went wrong is reported once, in full, and the exit code carries it on.
            await error.WriteLineAsync($"{OpsConsole.FailureMarker}: {verb} threw {ex.GetType().Name}: {ex.Message}").ConfigureAwait(false);
            await error.WriteLineAsync(ex.ToString()).ConfigureAwait(false);
            return 1;
        }
    }
}

/// <summary>The ops console's host: the same database and storage setup as the API, plus its two commands.</summary>
public static class OpsHost
{
    public const string MigrateVerb = "migrate";
    public const string CutoverVerb = "cutover";
    public const string SweepVerb = "sweep";
    public const string GrantVerb = "grant";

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
        builder.Services.Configure<GrantOptions>(builder.Configuration.GetSection(GrantOptions.SectionName));
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddSingleton<IGrantUserForm, EntraGrantUserForm>();

        // No retry strategy: the sweep keeps one connection open for its SQL application lock.
        builder.Services.AddDriveDatabase(retryOnFailure: false, commandTimeoutSeconds: 120);
        builder.Services.AddDriveIdentity();
        builder.Services.AddBlobChunkStore();

        builder.Services.AddTransient<MigrateCommand>();
        builder.Services.AddTransient<SweepCommand>();
        builder.Services.AddTransient<GrantCommand>();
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
