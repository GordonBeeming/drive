using Drive.Api.Auth;
using Drive.Api.Data;
using Drive.Contracts;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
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
        await EnsureSnapshotReadsAsync(ct).ConfigureAwait(false);
        await ApplyMigrationsAsync(ct).ConfigureAwait(false);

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

    /// <summary>
    /// Azure SQL reads committed data from a snapshot by default; a local SQL Server blocks readers behind writers.
    /// The API is written for the first, so the setting is made the same everywhere. Writers still exclude each other
    /// through their update locks, which snapshot reads do not affect.
    /// </summary>
    private async Task EnsureSnapshotReadsAsync(CancellationToken ct)
    {
        try
        {
            var on = (await db.Database
                .SqlQuery<int>($"SELECT CAST(is_read_committed_snapshot_on AS int) AS Value FROM sys.databases WHERE name = DB_NAME()")
                .ToListAsync(ct)
                .ConfigureAwait(false)).SingleOrDefault();
            if (on == 0)
            {
                await db.Database.ExecuteSqlRawAsync("ALTER DATABASE CURRENT SET READ_COMMITTED_SNAPSHOT ON WITH ROLLBACK IMMEDIATE", ct).ConfigureAwait(false);
                logger.LogInformation("Turned read committed snapshot on for the database.");
            }
        }
        catch (Microsoft.Data.SqlClient.SqlException ex)
        {
            logger.LogWarning(ex, "Could not check or set read committed snapshot; the database keeps its current setting.");
        }
    }

    private const string ExpandSuffix = "_ExpandNameKeyAndLeases";
    private const string CutoverSuffix = "_NodeNameKeyCutover";

    /// <summary>
    /// Applies pending migrations in the order the name-key change needs: schema up to the expand step, then the
    /// backfill, then everything after it, including the cutover that makes the key unique. The backfill is
    /// idempotent and resumable, so a run that stops anywhere is finished by running the verb again.
    /// </summary>
    private async Task ApplyMigrationsAsync(CancellationToken ct)
    {
        var pending = (await db.Database.GetPendingMigrationsAsync(ct).ConfigureAwait(false)).ToList();
        var migrator = db.GetService<IMigrator>();

        if (pending.FirstOrDefault(m => m.EndsWith(ExpandSuffix, StringComparison.Ordinal)) is { } expand)
        {
            await migrator.MigrateAsync(expand, ct).ConfigureAwait(false);
        }

        if (pending.Any(m => m.EndsWith(CutoverSuffix, StringComparison.Ordinal)))
        {
            var filled = await NameKeyBackfill.RunAsync(db, 1000, ct).ConfigureAwait(false);
            logger.LogInformation("Filled {Count} node name key(s) before the cutover.", filled);
        }

        await db.Database.MigrateAsync(ct).ConfigureAwait(false);
        logger.LogInformation("Applied {Count} migration(s): {Migrations}", pending.Count, string.Join(", ", pending));
    }
}
