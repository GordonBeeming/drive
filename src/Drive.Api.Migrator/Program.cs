using Drive.Api.Migrator;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

// An explicit entry class keeps this assembly from also exporting a top-level `Program`, which
// the API's integration tests need to name unambiguously.
internal static class MigratorEntry
{
    private static async Task<int> Main(string[] args)
    {
        if (args.Length == 0 || args[0] is not (OpsHost.MigrateVerb or OpsHost.CutoverVerb or OpsHost.SweepVerb))
        {
            await Console.Error.WriteLineAsync($"Usage: Drive.Api.Migrator <{OpsHost.MigrateVerb} [{OpsHost.CutoverFlag}]|{OpsHost.CutoverVerb}|{OpsHost.SweepVerb}>");
            return 2;
        }

        using var cancellation = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cancellation.Cancel();
        };

        var cutoverFlag = args.Skip(1).Contains(OpsHost.CutoverFlag);
        using var host = OpsHost.CreateBuilder(args[1..].Where(a => a != OpsHost.CutoverFlag).ToArray()).Build();
        return args[0] switch
        {
            OpsHost.MigrateVerb => await host.Services.GetRequiredService<MigrateCommand>().RunAsync(cancellation.Token, cutoverFlag),
            OpsHost.CutoverVerb => await host.Services.GetRequiredService<MigrateCommand>().CutoverAsync(cancellation.Token),
            _ => await host.Services.GetRequiredService<SweepCommand>().RunAsync(cancellation.Token),
        };
    }
}
