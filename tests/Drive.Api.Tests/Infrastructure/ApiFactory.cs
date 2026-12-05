using Drive.Api.Migrator;
using Drive.Contracts;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Time.Testing;

namespace Drive.Api.Tests.Infrastructure;

/// <summary>
/// The API hosted in memory against a fresh database and blob container. The clock is fake so intent
/// and lease expiry can be tested without waiting, and the schema comes from the real migrator.
/// </summary>
public sealed class ApiFactory : WebApplicationFactory<Program>, IAsyncLifetime
{
    public const string AdminEmail = "admin@test.local";
    public const string AdminPassword = "TestAdmin123!";
    public const string CurrentKey = "current-signing-key-for-tests-0123456789abcdef";
    public const string PreviousKey = "previous-signing-key-for-tests-0123456789abcdef";

    private readonly Dictionary<string, string?> _settings;
    private readonly bool _systemClock;

    public ApiFactory()
        : this(null)
    {
    }

    internal ApiFactory(Dictionary<string, string?>? overrides, bool systemClock = false)
    {
        _systemClock = systemClock;
        _settings = new Dictionary<string, string?>
        {
            ["Drive:Auth:SigningKey"] = CurrentKey,
            ["Drive:Auth:PreviousSigningKey"] = PreviousKey,
            ["Logging:LogLevel:Microsoft.AspNetCore.Authentication"] = "Information",
            ["Logging:LogLevel:Drive.Api.Infrastructure.RequestScopeMiddleware"] = "Warning",
            ["Drive:RateLimit:PermitPerMinute"] = "100000",
            ["Drive:RateLimit:AnonymousPermitPerMinute"] = "100000",
            ["Drive:LongPollSeconds"] = "3",
            ["Drive:LongPollRecheckMilliseconds"] = "200",
            [Drive.Contracts.DriveEnvironment.BootstrapAdminEmail] = AdminEmail,
            [Drive.Contracts.DriveEnvironment.BootstrapAdminPassword] = AdminPassword,
        };
        foreach (var (key, value) in overrides ?? [])
        {
            _settings[key] = value;
        }
    }

    public FakeTimeProvider Clock { get; } = new(DateTimeOffset.UtcNow);

    /// <summary>The clock the API and the ops console actually use: the fake one, or real time for end-to-end runs.</summary>
    public TimeProvider EffectiveClock => _systemClock ? TimeProvider.System : Clock;

    public string DatabaseName { get; } = "drive_" + Guid.NewGuid().ToString("N");

    public string ContainerName { get; } = "t" + Guid.NewGuid().ToString("N");

    public string ConnectionString { get; private set; } = string.Empty;

    public string BlobConnectionString { get; private set; } = string.Empty;

    public async ValueTask InitializeAsyncCore()
    {
        var containers = await Containers.GetAsync();

        await CreateDatabaseAsync(containers.Sql.GetConnectionString(), DatabaseName);

        ConnectionString = new SqlConnectionStringBuilder(containers.Sql.GetConnectionString())
        {
            InitialCatalog = DatabaseName,
        }.ConnectionString;
        BlobConnectionString = containers.Azurite.GetConnectionString();

        _settings["ConnectionStrings:drivedb"] = ConnectionString;
        _settings.TryAdd("ConnectionStrings:blobs", BlobConnectionString);
        _settings["Drive:Storage:Container"] = ContainerName;

        var migrate = BuildOps();
        using var host = migrate.Build();
        var exit = await host.Services.GetRequiredService<MigrateCommand>().RunAsync(CancellationToken.None, cutover: true);
        Assert.Equal(0, exit);
    }

    // SQL Server takes an exclusive lock on its `model` database for every CREATE DATABASE, so concurrent creates
    // fail with error 1807. Creation is serialised across the whole test run, and still retried in case another
    // process (another test project against the same container) holds the lock.
    private static readonly SemaphoreSlim CreateLock = new(1, 1);

    internal static async Task CreateDatabaseAsync(string masterConnectionString, string name)
    {
        await CreateLock.WaitAsync();
        try
        {
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    await using var master = new SqlConnection(masterConnectionString);
                    await master.OpenAsync();
                    await using var create = master.CreateCommand();
                    create.CommandText = $"CREATE DATABASE [{name}]";
                    await create.ExecuteNonQueryAsync();

                    // As in Azure SQL, where it is the default; the API's locking assumes it.
                    create.CommandText = $"ALTER DATABASE [{name}] SET READ_COMMITTED_SNAPSHOT ON";
                    await create.ExecuteNonQueryAsync();
                    return;
                }
                catch (SqlException ex) when (ex.Number == 1807 && attempt < 8)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(200 * attempt));
                }
                catch (SqlException ex)
                {
                    throw new InvalidOperationException($"The test database '{name}' could not be created (SQL error {ex.Number}): {ex.Message}", ex);
                }
            }
        }
        finally
        {
            CreateLock.Release();
        }
    }

    async Task IAsyncLifetime.InitializeAsync() => await InitializeAsyncCore();

    async Task IAsyncLifetime.DisposeAsync() => await base.DisposeAsync();

    /// <summary>A migrator host over the same database, storage and clock, for running a verb in a test.</summary>
    public Microsoft.Extensions.Hosting.HostApplicationBuilder BuildOps(Action<SweepOptions>? sweep = null)
    {
        var builder = OpsHost.CreateBuilder([]);
        builder.Configuration.AddInMemoryCollection(_settings);
        builder.Services.AddSingleton(EffectiveClock);
        if (sweep is not null)
        {
            builder.Services.Configure(sweep);
        }

        return builder;
    }

    public async Task<SweepReport> SweepAsync(Action<SweepOptions>? configure = null)
    {
        using var host = BuildOps(configure).Build();
        return await host.Services.GetRequiredService<SweepCommand>().RunReportAsync(CancellationToken.None);
    }

    /// <summary>Moves the clock and renews each user's access token, which the move would otherwise expire.</summary>
    public async Task AdvanceAsync(TimeSpan by, params TestUser[] users)
    {
        Clock.Advance(by);
        foreach (var user in users)
        {
            await user.RenewAsync();
        }
    }

    /// <summary>Runs a statement directly, for setting up states the API itself never produces.</summary>
    public async Task ExecuteAsync(string sql)
    {
        await using var connection = new SqlConnection(ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    public async Task<bool> BlobExistsAsync(MountId mount, ContentHash hash)
    {
        var container = new Azure.Storage.Blobs.BlobContainerClient(BlobConnectionString, ContainerName);
        return await container.GetBlobClient($"chunks/{mount}/{hash.Hex}").ExistsAsync();
    }

    public T WithDb<T>(Func<Drive.Api.Data.DriveDbContext, T> read)
    {
        using var scope = Services.CreateScope();
        return read(scope.ServiceProvider.GetRequiredService<Drive.Api.Data.DriveDbContext>());
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        foreach (var (key, value) in _settings)
        {
            builder.UseSetting(key, value);
        }

        builder.ConfigureServices(services =>
        {
            services.RemoveAll<TimeProvider>();
            services.AddSingleton(EffectiveClock);
        });
    }
}
