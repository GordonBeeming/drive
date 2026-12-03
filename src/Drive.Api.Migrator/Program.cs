using Drive.Api.Migrator;

// An explicit entry class keeps this assembly from also exporting a top-level `Program`, which
// the API's integration tests need to name unambiguously.
internal static class MigratorEntry
{
    private static async Task<int> Main(string[] args)
    {
        using var cancellation = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cancellation.Cancel();
        };

        return await OpsRunner.RunAsync(args, Console.Error, cancellation.Token);
    }
}
