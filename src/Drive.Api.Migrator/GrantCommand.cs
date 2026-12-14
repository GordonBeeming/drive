using System.Data;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Drive.Api.Migrator;

/// <summary>The two identities the grant verb creates database users for, from <c>Drive:Grant</c>. Bicep passes all four.</summary>
public sealed class GrantOptions
{
    public const string SectionName = "Drive:Grant";

    public string? ApiIdentityName { get; set; }

    public string? ApiIdentityClientId { get; set; }

    public string? OpsIdentityName { get; set; }

    public string? OpsIdentityClientId { get; set; }
}

/// <summary>How a database user is created from an identity's client id. A seam so the logic around it runs against a plain SQL Server.</summary>
public interface IGrantUserForm
{
    /// <summary>
    /// A batch that creates the user named by <c>@name</c> for the client id in <c>@clientId</c> (a uniqueidentifier).
    /// It runs only after the user was found missing.
    /// </summary>
    string CreateUserBatch { get; }
}

/// <summary>
/// The form used in deployments: the user's SID is the client id, so SQL does not look the identity up in
/// Microsoft Graph and the server needs no Graph permissions. Azure SQL only; a SQL Server container rejects <c>TYPE = E</c>.
/// </summary>
public sealed class EntraGrantUserForm : IGrantUserForm
{
    public string CreateUserBatch =>
        """
        DECLARE @sql nvarchar(max) = N'CREATE USER ' + QUOTENAME(@name)
            + N' WITH SID = ' + CONVERT(nvarchar(34), CONVERT(varbinary(16), @clientId), 1)
            + N', TYPE = E;';
        EXEC sys.sp_executesql @sql;
        """;
}

/// <summary>
/// The grant verb: makes the API and ops identities database users with their roles, from configuration alone, and
/// changes nothing when that is already so. It runs as the SQL server's Entra admin, the only principal that can create
/// these users, and is the only thing that does.
/// <para>
/// Safe to run twice and to interrupt: every step checks first and one transaction covers the lot. A user that exists
/// with a different SID is refused, never adopted, because roles granted to it would belong to some other principal.
/// </para>
/// </summary>
public sealed partial class GrantCommand(
    IOptions<GrantOptions> options,
    IGrantUserForm userForm,
    IConfiguration configuration,
    ILogger<GrantCommand> logger)
{
    public const string DataReader = "db_datareader";
    public const string DataWriter = "db_datawriter";
    public const string DdlAdmin = "db_ddladmin";

    /// <summary>The API reads and writes rows and never changes the schema.</summary>
    public static IReadOnlyList<string> ApiRoles { get; } = [DataReader, DataWriter];

    /// <summary>The ops identity runs the migrations (schema) and the sweep (rows).</summary>
    public static IReadOnlyList<string> OpsRoles { get; } = [DdlAdmin, DataReader, DataWriter];

    // A managed identity's name: letters, digits and . _ - only, so it is never anything but an identifier.
    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._-]{0,127}$")]
    private static partial Regex NamePattern();

    private sealed record Grant(string Name, Guid ClientId, IReadOnlyList<string> Roles);

    public async Task<int> RunAsync(CancellationToken ct)
    {
        var plan = Validate(options.Value);
        if (plan is null)
        {
            return 1;
        }

        var connectionString = configuration.GetConnectionString("drivedb");
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            logger.LogError("The drivedb connection string is not configured.");
            return 1;
        }

        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(ct).ConfigureAwait(false);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(ct).ConfigureAwait(false);

        foreach (var grant in plan)
        {
            if (!await EnsureUserAsync(connection, transaction, grant, ct).ConfigureAwait(false))
            {
                // Nothing is committed: disposing the transaction rolls back users created earlier in this run.
                return 1;
            }

            foreach (var role in grant.Roles)
            {
                await EnsureMemberAsync(connection, transaction, grant.Name, role, ct).ConfigureAwait(false);
            }
        }

        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return 0;
    }

    /// <summary>Checks every value before any SQL is built; logs each problem by setting name and returns null if there is one.</summary>
    private List<Grant>? Validate(GrantOptions o)
    {
        var problems = 0;

        Guid Client(string setting, string? value)
        {
            if (!Guid.TryParseExact(value, "D", out var id) || id == Guid.Empty)
            {
                logger.LogError("{Setting} must be a client id (a GUID).", $"{GrantOptions.SectionName}:{setting}");
                problems++;
            }

            return id;
        }

        string Name(string setting, string? value)
        {
            if (value is null || !NamePattern().IsMatch(value))
            {
                logger.LogError(
                    "{Setting} must be a plain identity name (letters, digits, '.', '_' and '-', at most 128 characters).",
                    $"{GrantOptions.SectionName}:{setting}");
                problems++;
                return string.Empty;
            }

            return value;
        }

        var api = new Grant(Name(nameof(o.ApiIdentityName), o.ApiIdentityName), Client(nameof(o.ApiIdentityClientId), o.ApiIdentityClientId), ApiRoles);
        var ops = new Grant(Name(nameof(o.OpsIdentityName), o.OpsIdentityName), Client(nameof(o.OpsIdentityClientId), o.OpsIdentityClientId), OpsRoles);

        // Two principals sharing a name or a SID would be one user holding both role sets.
        if (problems == 0 && (string.Equals(api.Name, ops.Name, StringComparison.OrdinalIgnoreCase) || api.ClientId == ops.ClientId))
        {
            logger.LogError("The API and ops identities must differ in both name and client id.");
            problems++;
        }

        return problems == 0 ? [api, ops] : null;
    }

    private async Task<bool> EnsureUserAsync(SqlConnection connection, SqlTransaction transaction, Grant grant, CancellationToken ct)
    {
        await using var lookup = Command(
            connection,
            transaction,
            "SELECT CASE WHEN sid = CONVERT(varbinary(16), @clientId) THEN 1 ELSE 0 END FROM sys.database_principals WHERE name = @name;",
            grant.Name);
        lookup.Parameters.Add(new SqlParameter("@clientId", SqlDbType.UniqueIdentifier) { Value = grant.ClientId });
        var existing = await lookup.ExecuteScalarAsync(ct).ConfigureAwait(false);

        if (existing is int sameSid)
        {
            if (sameSid == 1)
            {
                logger.LogInformation("User {User} already exists.", grant.Name);
                return true;
            }

            logger.LogError(
                "User {User} already exists with a different SID than client id {ClientId}. It was not changed and no role was granted; drop the user or fix the identity so they match.",
                grant.Name,
                grant.ClientId);
            return false;
        }

        await using var create = Command(connection, transaction, userForm.CreateUserBatch, grant.Name);
        create.Parameters.Add(new SqlParameter("@clientId", SqlDbType.UniqueIdentifier) { Value = grant.ClientId });
        await create.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        logger.LogInformation("Created user {User} for client id {ClientId}.", grant.Name, grant.ClientId);
        return true;
    }

    private async Task EnsureMemberAsync(SqlConnection connection, SqlTransaction transaction, string user, string role, CancellationToken ct)
    {
        await using var check = Command(connection, transaction, "SELECT IS_ROLEMEMBER(@role, @name);", user);
        check.Parameters.Add(new SqlParameter("@role", SqlDbType.NVarChar, 128) { Value = role });
        if (await check.ExecuteScalarAsync(ct).ConfigureAwait(false) is int member && member == 1)
        {
            logger.LogInformation("User {User} is already in {Role}.", user, role);
            return;
        }

        await using var add = Command(
            connection,
            transaction,
            "DECLARE @sql nvarchar(max) = N'ALTER ROLE ' + QUOTENAME(@role) + N' ADD MEMBER ' + QUOTENAME(@name) + N';'; EXEC sys.sp_executesql @sql;",
            user);
        add.Parameters.Add(new SqlParameter("@role", SqlDbType.NVarChar, 128) { Value = role });
        await add.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        logger.LogInformation("Added user {User} to {Role}.", user, role);
    }

    private static SqlCommand Command(SqlConnection connection, SqlTransaction transaction, string text, string name)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = text;
        command.Parameters.Add(new SqlParameter("@name", SqlDbType.NVarChar, 128) { Value = name });
        return command;
    }
}
