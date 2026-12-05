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
/// <para>
/// The change that keys node names runs in two deployments so an API revision that does not know the key keeps working
/// throughout. <see cref="RunAsync"/> expands the schema and fills keys, leaving every old writer valid. <see cref="CutoverAsync"/>
/// makes the key unique and drops the old index, and is run only once the revision that writes keys is serving and the old
/// one is gone.
/// </para>
/// </summary>
public sealed class MigrateCommand(
    DriveDbContext db,
    UserManager<AppUser> users,
    IConfiguration configuration,
    TimeProvider clock,
    ILogger<MigrateCommand> logger)
{
    /// <summary>How recent a node without a key must be to show that an old writer is still creating nodes.</summary>
    private static readonly TimeSpan ActiveWriterWindow = TimeSpan.FromSeconds(60);

    /// <summary>
    /// The migrate verb: every pending migration except the cutover, then the first admin. <paramref name="cutover"/> also
    /// runs the cutover straight away, for an environment that has no old writer to wait for (a first install, local runs).
    /// </summary>
    public async Task<int> RunAsync(CancellationToken ct, bool cutover = false)
    {
        await EnsureSnapshotReadsAsync(ct).ConfigureAwait(false);
        await ApplyMigrationsAsync(ct).ConfigureAwait(false);
        await RecordMakersAsync((await db.Database.GetAppliedMigrationsAsync(ct).ConfigureAwait(false)).ToHashSet(StringComparer.Ordinal), ct)
            .ConfigureAwait(false);
        if (cutover && await CutoverAsync(ct, skipWriterCheck: true).ConfigureAwait(false) != 0)
        {
            return 1;
        }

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

    private const string CutoverSuffix = "_NodeNameKeyCutover";

    private const string MakerMigrationSuffix = "_NodeCreatedByDevice";

    /// <summary>Records the maker of files with no version that lack one, once the column that holds it exists.</summary>
    private async Task RecordMakersAsync(IReadOnlySet<string> applied, CancellationToken ct)
    {
        if (!applied.Any(m => m.EndsWith(MakerMigrationSuffix, StringComparison.Ordinal)))
        {
            return;
        }

        var recorded = await MakerBackfill.RunAsync(db, ct).ConfigureAwait(false);
        logger.LogInformation("Recorded the maker of {Count} file(s) with no version.", recorded);
    }

    /// <summary>
    /// Applies pending migrations except the cutover, then fills any node name key still empty. The backfill is idempotent
    /// and resumable (a row with a key is never visited again), so a run that stops anywhere is finished by running the
    /// verb again, and an API revision that predates the key keeps working because nothing it relies on has changed.
    /// Migrations newer than the cutover are expand steps too: they are applied here whether or not the cutover has run,
    /// so the API revision this verb prepares for finds its schema before it serves.
    /// </summary>
    private async Task ApplyMigrationsAsync(CancellationToken ct)
    {
        var all = db.Database.GetMigrations().ToList();
        var applied = (await db.Database.GetAppliedMigrationsAsync(ct).ConfigureAwait(false)).ToHashSet(StringComparer.Ordinal);
        var cutoverId = all.SingleOrDefault(m => m.EndsWith(CutoverSuffix, StringComparison.Ordinal));
        var pending = all.Where(m => !applied.Contains(m)).ToList();

        if (cutoverId is null || applied.Contains(cutoverId))
        {
            await db.Database.MigrateAsync(ct).ConfigureAwait(false);
        }
        else
        {
            var target = all.TakeWhile(m => m != cutoverId).LastOrDefault();
            if (target is not null && !applied.Contains(target))
            {
                await db.GetService<IMigrator>().MigrateAsync(target, ct).ConfigureAwait(false);
            }

            var later = all.SkipWhile(m => m != cutoverId).Skip(1).Where(m => !applied.Contains(m)).ToList();
            if (later.Count > 0)
            {
                await ApplyPastCutoverAsync(cutoverId, later[^1], ct).ConfigureAwait(false);
            }

            var filled = await NameKeyBackfill.RunAsync(db, 1000, ct).ConfigureAwait(false);
            logger.LogInformation("Filled {Count} node name key(s).", filled);
        }

        logger.LogInformation(
            "Applied {Count} migration(s): {Migrations}",
            pending.Count(m => m != cutoverId),
            string.Join(", ", pending.Where(m => m != cutoverId)));
    }

    /// <summary>
    /// Applies the migrations after the cutover up to <paramref name="last"/> while leaving the cutover itself pending.
    /// EF applies migrations only in order up to a target, so these run from a generated script instead: idempotent, so a
    /// migration already recorded is skipped, and in one transaction, so a failure leaves none of them half applied.
    /// </summary>
    private async Task ApplyPastCutoverAsync(string cutoverId, string last, CancellationToken ct)
    {
        var script = db.GetService<IMigrator>().GenerateScript(
            cutoverId, last, MigrationsSqlGenerationOptions.Idempotent | MigrationsSqlGenerationOptions.NoTransactions);
        await using var transaction = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        foreach (var batch in SplitBatches(script))
        {
            await db.Database.ExecuteSqlRawAsync(batch, ct).ConfigureAwait(false);
        }

        await transaction.CommitAsync(ct).ConfigureAwait(false);
    }

    /// <summary>The batches of a SQL Server script: the text between lines that hold only the <c>GO</c> separator.</summary>
    private static IEnumerable<string> SplitBatches(string script)
    {
        var batch = new System.Text.StringBuilder();
        foreach (var line in script.Split('\n'))
        {
            if (string.Equals(line.Trim(), "GO", StringComparison.OrdinalIgnoreCase))
            {
                if (batch.ToString().Trim().Length > 0)
                {
                    yield return batch.ToString();
                }

                batch.Clear();
                continue;
            }

            batch.Append(line).Append('\n');
        }

        if (batch.ToString().Trim().Length > 0)
        {
            yield return batch.ToString();
        }
    }

    /// <summary>
    /// The cutover verb: fills keys written since, then makes the key unique and drops the old name index. Refuses
    /// (exit 1, nothing changed) while a node without a key was created in the last minute, which means a writer that
    /// does not know the key is still serving; run it again once the old API revision is gone.
    /// </summary>
    public async Task<int> CutoverAsync(CancellationToken ct, bool skipWriterCheck = false)
    {
        var all = db.Database.GetMigrations().ToList();
        var applied = (await db.Database.GetAppliedMigrationsAsync(ct).ConfigureAwait(false)).ToHashSet(StringComparer.Ordinal);
        var cutoverId = all.SingleOrDefault(m => m.EndsWith(CutoverSuffix, StringComparison.Ordinal));

        // The cutover runs once the old API revision has stopped, so files it made after the migrate verb ran, which it
        // gave no maker, are recorded now and none is made after. This runs on every cutover, applied before or not.
        await RecordMakersAsync(applied, ct).ConfigureAwait(false);
        if (cutoverId is null || applied.Contains(cutoverId))
        {
            logger.LogInformation("The cutover is already applied; nothing more to do.");
            return 0;
        }

        if (all.TakeWhile(m => m != cutoverId).Any(m => !applied.Contains(m)))
        {
            logger.LogError("Migrations before the cutover are not applied. Run the migrate verb first.");
            return 1;
        }

        if (!skipWriterCheck)
        {
            var since = clock.GetUtcNow() - ActiveWriterWindow;
            var recent = await db.Nodes.CountAsync(n => n.NameKey == "" && n.DeletedAt == null && n.CreatedAt > since, ct).ConfigureAwait(false);
            if (recent > 0)
            {
                logger.LogError(
                    "{Count} node(s) without a name key were created in the last {Seconds} s, so a writer that does not set it is still serving. Nothing was changed; run the cutover again once the old API revision has stopped.",
                    recent,
                    (int)ActiveWriterWindow.TotalSeconds);
                return 1;
            }
        }

        var filled = await NameKeyBackfill.RunAsync(db, 1000, ct).ConfigureAwait(false);
        logger.LogInformation("Filled {Count} node name key(s) before the cutover.", filled);

        // An old revision that renamed a node left the key of its old name; every key is made the key of its current name.
        var reconciled = await NameKeyBackfill.ReconcileAsync(db, 1000, clock.GetUtcNow() - ActiveWriterWindow, ct).ConfigureAwait(false);
        logger.LogInformation("Corrected {Count} node name key(s) that no longer matched their name.", reconciled.Corrected);
        if (!skipWriterCheck && reconciled.RecentlyChanged > 0)
        {
            logger.LogError(
                "{Count} node(s) were renamed in the last {Seconds} s by a writer that does not maintain name keys, so an old API revision is still serving. Their keys are corrected, but the cutover was not applied; run it again once the old revision has stopped.",
                reconciled.RecentlyChanged,
                (int)ActiveWriterWindow.TotalSeconds);
            return 1;
        }

        await db.Database.MigrateAsync(ct).ConfigureAwait(false);
        logger.LogInformation("Applied the cutover {Migration}.", cutoverId);
        return 0;
    }
}
