using Drive.Api.Auth;
using Drive.Api.Data;
using Drive.Api.Infrastructure;
using Drive.Contracts;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Drive.Api.Migrator;

/// <summary>
/// Applies pending migrations, then creates the first admin from configuration if no admin exists.
/// Safe to run twice: a second run applies nothing and finds the admin already there.
/// </summary>
public sealed class MigrateCommand(
    DriveDbContext db,
    UserManager<AppUser> users,
    IConfiguration configuration,
    TimeProvider clock,
    ILogger<MigrateCommand> logger)
{
    public async Task<int> RunAsync(CancellationToken ct)
    {
        var pending = (await db.Database.GetPendingMigrationsAsync(ct).ConfigureAwait(false)).ToList();
        await db.Database.MigrateAsync(ct).ConfigureAwait(false);
        if (pending.Any(m => m.EndsWith("_NodeNameKeys", StringComparison.Ordinal)))
        {
            await RekeyNonAsciiNamesAsync(ct).ConfigureAwait(false);
        }

        logger.LogInformation("Applied {Count} migration(s): {Migrations}", pending.Count, string.Join(", ", pending));

        if (await db.Users.AnyAsync(u => u.IsAdmin, ct).ConfigureAwait(false))
        {
            logger.LogInformation("An admin already exists; none created.");
            return 0;
        }

        var email = configuration[DriveEnvironment.BootstrapAdminEmail];
        var password = configuration[DriveEnvironment.BootstrapAdminPassword];
        if (string.IsNullOrWhiteSpace(email) || string.IsNullOrWhiteSpace(password))
        {
            logger.LogWarning(
                "No admin exists and {Email} / {Password} are not set, so nobody can sign in yet.",
                DriveEnvironment.BootstrapAdminEmail,
                DriveEnvironment.BootstrapAdminPassword);
            return 0;
        }

        var (user, error, _) = await IdentitySetup.CreateUserAsync(users, email, password, isAdmin: true, clock).ConfigureAwait(false);
        if (user is null)
        {
            logger.LogError("The bootstrap admin was refused: {Reason}", error);
            return 1;
        }

        logger.LogInformation("Created the bootstrap admin {UserId}.", user.Id);
        return 0;
    }

    private sealed class NameRow
    {
        public Guid Id { get; set; }

        public string Name { get; set; } = string.Empty;

        public string NameKey { get; set; } = string.Empty;
    }

    /// <summary>
    /// The migration keys existing names with <c>LOWER</c>, which is right for ASCII. Names with other characters need
    /// the full folding, so they are keyed here, once, in batches. A name whose proper key is already taken by a
    /// live sibling keeps its interim key rather than failing the migration.
    /// </summary>
    private async Task RekeyNonAsciiNamesAsync(CancellationToken ct)
    {
        var last = Guid.Empty;
        var changed = 0;
        while (true)
        {
            var batch = await db.Database.SqlQuery<NameRow>($"""
                SELECT TOP (1000) Id, Name, NameKey FROM Nodes
                WHERE Id > {last} AND PATINDEX('%[^ -~]%', Name COLLATE Latin1_General_100_BIN2) > 0
                ORDER BY Id
                """).ToListAsync(ct).ConfigureAwait(false);
            if (batch.Count == 0)
            {
                break;
            }

            foreach (var row in batch)
            {
                var key = Infrastructure.NodeNames.Key(row.Name);
                if (key == row.NameKey)
                {
                    continue;
                }

                try
                {
                    changed += await db.Database.ExecuteSqlAsync($"UPDATE Nodes SET NameKey = {key} WHERE Id = {row.Id}", ct).ConfigureAwait(false);
                }
                catch (Microsoft.Data.SqlClient.SqlException ex) when (ex.Number is 2601 or 2627)
                {
                    logger.LogWarning("The name key of node {NodeId} collides with a sibling; it keeps its interim key.", row.Id);
                }
            }

            last = batch[^1].Id;
        }

        logger.LogInformation("Re-keyed {Count} node name(s) with non-ASCII characters.", changed);
    }
}
