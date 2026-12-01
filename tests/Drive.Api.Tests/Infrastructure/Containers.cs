using Testcontainers.Azurite;
using Testcontainers.MsSql;

namespace Drive.Api.Tests.Infrastructure;

/// <summary>One SQL Server and one Azurite for the whole test run; each test class gets its own database and blob container.</summary>
public sealed class Containers
{
    private static readonly Lazy<Task<Containers>> Instance = new(StartAsync);

    private Containers(MsSqlContainer sql, AzuriteContainer azurite)
    {
        Sql = sql;
        Azurite = azurite;
    }

    public MsSqlContainer Sql { get; }

    public AzuriteContainer Azurite { get; }

    public static Task<Containers> GetAsync() => Instance.Value;

    private static async Task<Containers> StartAsync()
    {
        // SQL Server occasionally exits at start-up when the machine is busy; a second attempt is enough.
        for (var attempt = 1; ; attempt++)
        {
            var sql = new MsSqlBuilder("mcr.microsoft.com/mssql/server:2022-latest").Build();
            var azurite = new AzuriteBuilder("mcr.microsoft.com/azure-storage/azurite:latest")
                .WithCommand("--skipApiVersionCheck")
                .Build();
            try
            {
                await Task.WhenAll(sql.StartAsync(), azurite.StartAsync()).ConfigureAwait(false);
                return new Containers(sql, azurite);
            }
            catch (Exception) when (attempt < 3)
            {
                await Task.WhenAll(sql.DisposeAsync().AsTask(), azurite.DisposeAsync().AsTask()).ConfigureAwait(false);
            }
        }
    }
}
