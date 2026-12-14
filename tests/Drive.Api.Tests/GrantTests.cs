using Drive.Api.Migrator;
using Drive.Api.Tests.Infrastructure;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Drive.Api.Tests;

/// <summary>
/// The grant verb against a real SQL Server. A container can not create <c>TYPE = E</c> users (that needs Entra), so
/// these tests swap the user-creation statement for one that makes a user from a server login carrying the same SID.
/// Everything around it is the production code: the validation, the lookup by SID, the role checks and the transaction.
/// </summary>
public sealed class GrantTests
{
    /// <summary>Creates the user from a login created with the client id as its SID, so the user's SID is the client id.</summary>
    private sealed class LoginBackedForm : IGrantUserForm
    {
        public string CreateUserBatch =>
            "DECLARE @sql nvarchar(max) = N'CREATE USER ' + QUOTENAME(@name) + N' FOR LOGIN ' + QUOTENAME(@name); EXEC sys.sp_executesql @sql;";
    }

    private sealed class Capture : ILogger<GrantCommand>
    {
        public List<string> Lines { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Lines.Add($"{logLevel}: {formatter(state, exception)}");

        public string Text => string.Join('\n', Lines);
    }

    private sealed record Scenario(string Master, string Connection, GrantOptions Options);

    private static async Task<Scenario> StartAsync()
    {
        var containers = await Containers.GetAsync();
        var master = containers.Sql.GetConnectionString();
        var database = "grant_" + Guid.NewGuid().ToString("N");
        await ApiFactory.CreateDatabaseAsync(master, database);
        var connection = new SqlConnectionStringBuilder(master) { InitialCatalog = database }.ConnectionString;
        var suffix = Guid.NewGuid().ToString("N")[..12];
        var options = new GrantOptions
        {
            ApiIdentityName = $"id-drive-api-{suffix}",
            ApiIdentityClientId = Guid.NewGuid().ToString(),
            OpsIdentityName = $"id-drive-ops-{suffix}",
            OpsIdentityClientId = Guid.NewGuid().ToString(),
        };
        return new Scenario(master, connection, options);
    }

    private static async Task ExecAsync(string connection, string sql, params (string Name, object Value)[] parameters)
    {
        await using var c = new SqlConnection(connection);
        await c.OpenAsync();
        await using var command = c.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        await command.ExecuteNonQueryAsync();
    }

    private static async Task<List<string>> QueryAsync(string connection, string sql)
    {
        await using var c = new SqlConnection(connection);
        await c.OpenAsync();
        await using var command = c.CreateCommand();
        command.CommandText = sql;
        var rows = new List<string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            rows.Add(Convert.ToString(reader.GetValue(0), System.Globalization.CultureInfo.InvariantCulture)!);
        }

        return rows;
    }

    /// <summary>A server login whose SID is the client id, ready for the login-backed form to make a user from.</summary>
    private static Task CreateLoginAsync(Scenario s, string name, string clientId) =>
        ExecAsync(
            s.Master,
            """
            DECLARE @sql nvarchar(max) = N'CREATE LOGIN ' + QUOTENAME(@name)
                + N' WITH PASSWORD = N''Gr4nt!Test-' + CONVERT(nvarchar(36), NEWID()) + N''', CHECK_POLICY = OFF, SID = '
                + CONVERT(nvarchar(34), CONVERT(varbinary(16), @clientId), 1);
            EXEC sys.sp_executesql @sql;
            """,
            ("@name", name),
            ("@clientId", Guid.Parse(clientId)));

    private static async Task CreateLoginsAsync(Scenario s)
    {
        await CreateLoginAsync(s, s.Options.ApiIdentityName!, s.Options.ApiIdentityClientId!);
        await CreateLoginAsync(s, s.Options.OpsIdentityName!, s.Options.OpsIdentityClientId!);
    }

    private static async Task<(int Code, Capture Log)> RunAsync(Scenario s, IGrantUserForm? form = null, string? connectionOverride = null)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:drivedb"] = connectionOverride ?? s.Connection })
            .Build();
        var log = new Capture();
        var command = new GrantCommand(Options.Create(s.Options), form ?? new LoginBackedForm(), configuration, log);
        var code = await command.RunAsync(CancellationToken.None);
        return (code, log);
    }

    private static Task<List<string>> RolesOfAsync(Scenario s, string user) =>
        QueryAsync(
            s.Connection,
            $"""
            SELECT r.name FROM sys.database_role_members rm
            JOIN sys.database_principals r ON r.principal_id = rm.role_principal_id
            JOIN sys.database_principals m ON m.principal_id = rm.member_principal_id
            WHERE m.name = N'{user}' ORDER BY r.name
            """);

    private static Task<List<string>> UsersAsync(Scenario s, params string[] names) =>
        QueryAsync(s.Connection, $"SELECT name FROM sys.database_principals WHERE name IN ({string.Join(',', names.Select(n => $"N'{n}'"))}) ORDER BY name");

    [Fact]
    public async Task Creates_both_users_with_exactly_their_roles_and_the_api_can_not_change_the_schema()
    {
        var s = await StartAsync();
        await CreateLoginsAsync(s);

        var (code, log) = await RunAsync(s);

        Assert.Equal(0, code);
        Assert.Equal(new[] { "db_datareader", "db_datawriter" }, await RolesOfAsync(s, s.Options.ApiIdentityName!));
        Assert.Equal(GrantCommand.OpsRoles.Order(StringComparer.Ordinal), await RolesOfAsync(s, s.Options.OpsIdentityName!));
        var api = await RolesOfAsync(s, s.Options.ApiIdentityName!);
        Assert.DoesNotContain("db_ddladmin", api);
        Assert.DoesNotContain("db_owner", api);
        Assert.DoesNotContain("db_owner", await RolesOfAsync(s, s.Options.OpsIdentityName!));
        Assert.Contains($"Created user {s.Options.ApiIdentityName}", log.Text, StringComparison.Ordinal);
        Assert.Contains($"Created user {s.Options.OpsIdentityName}", log.Text, StringComparison.Ordinal);
        Assert.Equal(GrantCommand.ApiRoles.Order(StringComparer.Ordinal), api);
    }

    [Fact]
    public async Task A_second_run_changes_nothing_and_says_so()
    {
        var s = await StartAsync();
        await CreateLoginsAsync(s);
        Assert.Equal(0, (await RunAsync(s)).Code);
        var before = await QueryAsync(s.Connection, "SELECT CONCAT(name, ':', principal_id, ':', CONVERT(varchar(100), sid, 1)) FROM sys.database_principals WHERE name LIKE N'id-drive-%' ORDER BY name");

        var (code, log) = await RunAsync(s);

        Assert.Equal(0, code);
        Assert.DoesNotContain("Created user", log.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("Added user", log.Text, StringComparison.Ordinal);
        Assert.Contains("already exists", log.Text, StringComparison.Ordinal);
        Assert.Contains("is already in db_datawriter", log.Text, StringComparison.Ordinal);
        var after = await QueryAsync(s.Connection, "SELECT CONCAT(name, ':', principal_id, ':', CONVERT(varchar(100), sid, 1)) FROM sys.database_principals WHERE name LIKE N'id-drive-%' ORDER BY name");
        Assert.Equal(before, after);
        Assert.Equal(2, (await UsersAsync(s, s.Options.ApiIdentityName!, s.Options.OpsIdentityName!)).Count);
    }

    [Fact]
    public async Task Completes_a_half_finished_run_by_adding_only_what_is_missing()
    {
        var s = await StartAsync();
        await CreateLoginsAsync(s);
        await ExecAsync(s.Connection, $"CREATE USER [{s.Options.ApiIdentityName}] FOR LOGIN [{s.Options.ApiIdentityName}]; ALTER ROLE db_datareader ADD MEMBER [{s.Options.ApiIdentityName}];");

        var (code, log) = await RunAsync(s);

        Assert.Equal(0, code);
        Assert.Equal(new[] { "db_datareader", "db_datawriter" }, await RolesOfAsync(s, s.Options.ApiIdentityName!));
        Assert.Contains($"User {s.Options.ApiIdentityName} is already in db_datareader", log.Text, StringComparison.Ordinal);
        Assert.Contains($"Added user {s.Options.ApiIdentityName} to db_datawriter", log.Text, StringComparison.Ordinal);
        Assert.Contains($"Created user {s.Options.OpsIdentityName}", log.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Refuses_a_user_with_the_right_name_and_a_different_sid_and_grants_nothing()
    {
        var s = await StartAsync();
        await CreateLoginsAsync(s);

        // The ops user exists but belongs to another principal. The API user, processed first, must not survive the run.
        var other = Guid.NewGuid().ToString();
        var otherLogin = "other-" + Guid.NewGuid().ToString("N")[..12];
        await CreateLoginAsync(s, otherLogin, other);
        await ExecAsync(s.Connection, $"CREATE USER [{s.Options.OpsIdentityName}] FOR LOGIN [{otherLogin}];");

        var (code, log) = await RunAsync(s);

        Assert.NotEqual(0, code);
        Assert.Contains("different SID", log.Text, StringComparison.Ordinal);
        Assert.Contains(s.Options.OpsIdentityName!, log.Text, StringComparison.Ordinal);
        Assert.Empty(await RolesOfAsync(s, s.Options.OpsIdentityName!));
        Assert.Empty(await UsersAsync(s, s.Options.ApiIdentityName!));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("id with space")]
    [InlineData("id]; DROP USER x; --")]
    [InlineData("id'quote")]
    [InlineData("-leading-dash")]
    public async Task Rejects_an_identity_name_that_is_not_a_plain_name_before_any_sql(string name)
    {
        var s = await StartAsync();
        s.Options.ApiIdentityName = name;

        // An unreachable server: a run that tried SQL would fail on the connection, not on the validation message.
        var (code, log) = await RunAsync(s, connectionOverride: "Server=tcp:127.0.0.1,1;Database=x;Connect Timeout=1;User Id=u;Password=p");

        Assert.Equal(1, code);
        Assert.Contains("Drive:Grant:ApiIdentityName must be a plain identity name", log.Text, StringComparison.Ordinal);
        Assert.Empty(await UsersAsync(s, s.Options.OpsIdentityName!));
    }

    [Fact]
    public async Task Rejects_a_name_longer_than_a_sql_identifier()
    {
        var s = await StartAsync();
        s.Options.OpsIdentityName = new string('a', 129);

        var (code, log) = await RunAsync(s, connectionOverride: "Server=tcp:127.0.0.1,1;Database=x;Connect Timeout=1;User Id=u;Password=p");

        Assert.Equal(1, code);
        Assert.Contains("Drive:Grant:OpsIdentityName", log.Text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not-a-guid")]
    [InlineData("00000000-0000-0000-0000-000000000000")]
    [InlineData("{6F9619FF-8B86-D011-B42D-00C04FC964FF}")]
    [InlineData("6F9619FF-8B86-D011-B42D-00C04FC964FF'; DROP")]
    public async Task Rejects_a_client_id_that_is_not_a_guid_before_any_sql(string? clientId)
    {
        var s = await StartAsync();
        s.Options.OpsIdentityClientId = clientId;

        var (code, log) = await RunAsync(s, connectionOverride: "Server=tcp:127.0.0.1,1;Database=x;Connect Timeout=1;User Id=u;Password=p");

        Assert.Equal(1, code);
        Assert.Contains("Drive:Grant:OpsIdentityClientId must be a client id", log.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Rejects_two_identities_that_share_a_name_or_a_client_id()
    {
        var s = await StartAsync();
        s.Options.OpsIdentityName = s.Options.ApiIdentityName!.ToUpperInvariant();
        Assert.Equal(1, (await RunAsync(s)).Code);

        s.Options.OpsIdentityName = "id-drive-ops-" + Guid.NewGuid().ToString("N")[..12];
        s.Options.OpsIdentityClientId = s.Options.ApiIdentityClientId;
        var (code, log) = await RunAsync(s);

        Assert.Equal(1, code);
        Assert.Contains("must differ", log.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Fails_when_the_database_can_not_be_reached()
    {
        var s = await StartAsync();
        var missing = new SqlConnectionStringBuilder(s.Connection) { InitialCatalog = "no_such_" + Guid.NewGuid().ToString("N"), ConnectTimeout = 5 }.ConnectionString;

        await Assert.ThrowsAsync<SqlException>(() => RunAsync(s, connectionOverride: missing));
    }

    [Fact]
    public async Task The_verb_through_the_runner_fails_with_the_marker_when_its_settings_are_missing()
    {
        var s = await StartAsync();
        var error = new StringWriter();

        var code = await OpsRunner.RunAsync(
            [OpsHost.GrantVerb],
            error,
            CancellationToken.None,
            builder => builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:drivedb"] = s.Connection }));

        Assert.Equal(1, code);
        Assert.StartsWith($"{OpsConsole.FailureMarker}: {OpsHost.GrantVerb} ", error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void The_deployed_form_creates_the_user_from_the_client_id_as_its_sid_with_a_quoted_name()
    {
        // The one thing a SQL Server container can not run. This pins the shape: SID from the client id, TYPE = E, the name quoted by SQL.
        var batch = new EntraGrantUserForm().CreateUserBatch;

        Assert.Contains("QUOTENAME(@name)", batch, StringComparison.Ordinal);
        Assert.Contains("CONVERT(varbinary(16), @clientId)", batch, StringComparison.Ordinal);
        Assert.Contains("TYPE = E", batch, StringComparison.Ordinal);
        Assert.DoesNotContain("FROM EXTERNAL PROVIDER", batch, StringComparison.Ordinal);
    }

    [Fact]
    public void The_role_sets_are_the_agreed_ones()
    {
        Assert.Equal(new[] { "db_datareader", "db_datawriter" }, GrantCommand.ApiRoles.Order(StringComparer.Ordinal));
        Assert.Equal(new[] { "db_datareader", "db_datawriter", "db_ddladmin" }, GrantCommand.OpsRoles.Order(StringComparer.Ordinal));
        Assert.DoesNotContain("db_owner", GrantCommand.ApiRoles.Concat(GrantCommand.OpsRoles));
    }
}
