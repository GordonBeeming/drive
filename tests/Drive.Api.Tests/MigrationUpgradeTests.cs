using Drive.Api.Data;
using Drive.Api.Migrator;
using Drive.Api.Tests.Infrastructure;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Drive.Api.Tests;

/// <summary>
/// The migrate verb against a database that already holds data from the schema before the name-key change, which is
/// the state a real upgrade starts from.
/// </summary>
public sealed class MigrationUpgradeTests
{
    private sealed record Db(string Connection, DriveDbContext Context, Guid MountId, Guid RootId) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => Context.DisposeAsync();
    }

    private static string PreviousSchema(DriveDbContext db) =>
        db.Database.GetMigrations().Single(m => m.EndsWith("_PendingBlobDeletes", StringComparison.Ordinal));

    private static async Task<Db> StartAtPreviousSchemaAsync()
    {
        var containers = await Containers.GetAsync();
        var name = "upg_" + Guid.NewGuid().ToString("N");
        await ApiFactory.CreateDatabaseAsync(containers.Sql.GetConnectionString(), name);
        var connection = new SqlConnectionStringBuilder(containers.Sql.GetConnectionString()) { InitialCatalog = name }.ConnectionString;
        var db = new DriveDbContext(new DbContextOptionsBuilder<DriveDbContext>().UseSqlServer(connection).Options);
        await db.GetService<IMigrator>().MigrateAsync(PreviousSchema(db));

        var user = Guid.NewGuid();
        var mount = Guid.NewGuid();
        var root = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO Users (Id, IsAdmin, CreatedAt, UserName, NormalizedUserName, Email, NormalizedEmail, EmailConfirmed, SecurityStamp, ConcurrencyStamp, PhoneNumberConfirmed, TwoFactorEnabled, LockoutEnabled, AccessFailedCount)
            VALUES ({user}, 0, {now}, N'u@test.local', N'U@TEST.LOCAL', N'u@test.local', N'U@TEST.LOCAL', 1, N's', N'c', 0, 0, 0, 0)
            """);
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO Mounts (Id, Name, RootNodeId, CreatedByUserId, CreatedAt, HeadSeq, PrunedThroughSeq)
            VALUES ({mount}, N'm', {root}, {user}, {now}, 0, 0)
            """);
        await InsertOldNodeAsync(db, mount, null, root, "/", now);
        return new Db(connection, db, mount, root);
    }

    private static Task<int> InsertOldNodeAsync(DriveDbContext db, Guid mount, Guid? parent, Guid id, string name, DateTimeOffset now) =>
        db.Database.ExecuteSqlAsync($"""
            INSERT INTO Nodes (Id, MountId, ParentId, Name, Kind, CurrentVersionNumber, CreatedAt, UpdatedAt)
            VALUES ({id}, {mount}, {parent}, {name}, {(name == "/" ? 1 : 0)}, 0, {now}, {now})
            """);

    private static async Task<int> MigrateVerbAsync(string connection)
    {
        var builder = OpsHost.CreateBuilder([]);
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:drivedb"] = connection });
        using var host = builder.Build();
        return await host.Services.GetRequiredService<MigrateCommand>().RunAsync(CancellationToken.None);
    }

    [Fact]
    public async Task A_database_at_the_previous_schema_with_data_upgrades_and_a_second_run_changes_nothing()
    {
        await using var old = await StartAtPreviousSchemaAsync();
        var now = DateTimeOffset.UtcNow;
        var names = new[] { "Dup.txt", "dup.txt", "Other.txt", "Straße.txt", "STRASSE.txt" };
        foreach (var name in names)
        {
            await InsertOldNodeAsync(old.Context, old.MountId, old.RootId, Guid.NewGuid(), name, now);
        }

        Assert.Equal(0, await MigrateVerbAsync(old.Connection));

        await using var after = new DriveDbContext(new DbContextOptionsBuilder<DriveDbContext>().UseSqlServer(old.Connection).Options);
        Assert.Empty(await after.Database.GetPendingMigrationsAsync());
        Assert.Equal(names.Length + 1, await after.Nodes.CountAsync());
        Assert.Equal(0, await after.Nodes.CountAsync(n => n.NameKey == ""));
        var children = await after.Nodes.Where(n => n.ParentId == old.RootId).ToListAsync();
        Assert.Equal(names.Length, children.Select(c => c.NameKey).Distinct().Count());
        Assert.Equal(names.Length, children.Count);

        var applied = (await after.Database.GetAppliedMigrationsAsync()).ToList();
        Assert.Equal(0, await MigrateVerbAsync(old.Connection));
        Assert.Equal(applied, (await after.Database.GetAppliedMigrationsAsync()).ToList());
        Assert.Equal(names.Length + 1, await after.Nodes.CountAsync());
    }

    [Fact]
    public async Task Rows_an_old_writer_adds_after_the_expand_step_are_keyed_by_the_next_run()
    {
        await using var old = await StartAtPreviousSchemaAsync();
        var expand = old.Context.Database.GetMigrations().Single(m => m.EndsWith("_ExpandNameKeyAndLeases", StringComparison.Ordinal));
        await old.Context.GetService<IMigrator>().MigrateAsync(expand);

        // An older API revision still running between the steps knows no NameKey column.
        var now = DateTimeOffset.UtcNow;
        foreach (var name in new[] { "A.txt", "a.txt" })
        {
            await InsertOldNodeAsync(old.Context, old.MountId, old.RootId, Guid.NewGuid(), name, now);
        }

        Assert.Equal(0, await MigrateVerbAsync(old.Connection));

        Assert.Empty(await old.Context.Database.GetPendingMigrationsAsync());
        var keys = await old.Context.Nodes.Where(n => n.ParentId == old.RootId).Select(n => n.NameKey).ToListAsync();
        Assert.Equal(2, keys.Distinct().Count());
        Assert.DoesNotContain("", keys);
    }

    [Fact]
    public async Task A_run_that_stopped_part_way_through_the_backfill_is_finished_by_the_next_one()
    {
        await using var old = await StartAtPreviousSchemaAsync();
        var expand = old.Context.Database.GetMigrations().Single(m => m.EndsWith("_ExpandNameKeyAndLeases", StringComparison.Ordinal));
        await old.Context.GetService<IMigrator>().MigrateAsync(expand);
        var now = DateTimeOffset.UtcNow;
        for (var i = 0; i < 25; i++)
        {
            await InsertOldNodeAsync(old.Context, old.MountId, old.RootId, Guid.NewGuid(), $"File{i}.TXT", now);
        }

        // Cancelled after the first batch, the way a killed run leaves the table: some rows keyed, the rest not.
        using var stop = new CancellationTokenSource();
        var interrupted = new InterruptAfterFirstBatchInterceptor(stop);
        await using (var killed = new DriveDbContext(new DbContextOptionsBuilder<DriveDbContext>()
            .UseSqlServer(old.Connection).AddInterceptors(interrupted).Options))
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => NameKeyBackfill.RunAsync(killed, 10, stop.Token));
        }

        var keyed = await old.Context.Nodes.CountAsync(n => n.NameKey != "");
        Assert.InRange(keyed, 1, 25);
        Assert.True(await old.Context.Nodes.AnyAsync(n => n.NameKey == "" && n.ParentId == old.RootId));

        Assert.Equal(0, await MigrateVerbAsync(old.Connection));
        Assert.Empty(await old.Context.Database.GetPendingMigrationsAsync());
        Assert.Equal(0, await old.Context.Nodes.CountAsync(n => n.NameKey == ""));
    }

    private sealed class InterruptAfterFirstBatchInterceptor(CancellationTokenSource stop) : Microsoft.EntityFrameworkCore.Diagnostics.DbCommandInterceptor
    {
        public override ValueTask<int> NonQueryExecutedAsync(
            System.Data.Common.DbCommand command,
            Microsoft.EntityFrameworkCore.Diagnostics.CommandExecutedEventData eventData,
            int result,
            CancellationToken cancellationToken = default)
        {
            stop.Cancel();
            return ValueTask.FromResult(result);
        }
    }
}
