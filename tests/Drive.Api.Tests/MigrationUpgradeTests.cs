using Drive.Api.Data;
using Drive.Api.Infrastructure;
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

    private static async Task<int> CutoverVerbAsync(string connection)
    {
        var builder = OpsHost.CreateBuilder([]);
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:drivedb"] = connection });
        using var host = builder.Build();
        return await host.Services.GetRequiredService<MigrateCommand>().CutoverAsync(CancellationToken.None);
    }

    private static async Task<List<string>> IndexesAsync(DriveDbContext db) =>
        await db.Database.SqlQuery<string>($"SELECT name AS Value FROM sys.indexes WHERE object_id = OBJECT_ID('Nodes') AND name LIKE 'IX_Nodes_%'").ToListAsync();

    private static bool CutoverPending(DriveDbContext db) =>
        db.Database.GetPendingMigrations().Any(m => m.EndsWith("_NodeNameKeyCutover", StringComparison.Ordinal));

    [Fact]
    public async Task Migrate_expands_and_keys_the_rows_and_leaves_the_old_index_so_an_old_writer_keeps_working_until_the_cutover()
    {
        await using var old = await StartAtPreviousSchemaAsync();
        var now = DateTimeOffset.UtcNow;
        var names = new[] { "Dup.txt", "dup.txt", "Other.txt", "Straße.txt", "STRASSE.txt" };
        foreach (var name in names)
        {
            await InsertOldNodeAsync(old.Context, old.MountId, old.RootId, Guid.NewGuid(), name, now.AddMinutes(-10));
        }

        Assert.Equal(0, await MigrateVerbAsync(old.Connection));

        await using var after = new DriveDbContext(new DbContextOptionsBuilder<DriveDbContext>().UseSqlServer(old.Connection).Options);
        Assert.True(CutoverPending(after));
        Assert.Single(await after.Database.GetPendingMigrationsAsync());
        Assert.Equal(0, await after.Nodes.CountAsync(n => n.NameKey == ""));
        Assert.Equal(names.Length + 1, await after.Nodes.CountAsync());
        var indexes = await IndexesAsync(after);
        Assert.Contains("IX_Nodes_MountId_ParentId_Name", indexes);
        Assert.DoesNotContain("IX_Nodes_MountId_ParentId_NameKey", indexes);

        // The old API revision, still serving: it names no NameKey, and two siblings it creates are both accepted.
        await InsertOldNodeAsync(after, old.MountId, old.RootId, Guid.NewGuid(), "late-one.txt", now);
        await InsertOldNodeAsync(after, old.MountId, old.RootId, Guid.NewGuid(), "late-two.txt", now);

        // Running migrate again changes nothing about the schema and keys what the old writer added.
        var applied = (await after.Database.GetAppliedMigrationsAsync()).ToList();
        Assert.Equal(0, await MigrateVerbAsync(old.Connection));
        Assert.Equal(applied, (await after.Database.GetAppliedMigrationsAsync()).ToList());
        Assert.Equal(0, await after.Nodes.CountAsync(n => n.NameKey == ""));
    }

    [Fact]
    public async Task Migrate_records_who_made_each_file_without_a_version_before_the_cutover_runs()
    {
        await using var old = await StartAtPreviousSchemaAsync();
        var now = DateTimeOffset.UtcNow;
        var file = Guid.NewGuid();
        var unknown = Guid.NewGuid();
        var maker = Guid.NewGuid();
        await InsertOldNodeAsync(old.Context, old.MountId, old.RootId, file, "made.txt", now);
        await InsertOldNodeAsync(old.Context, old.MountId, old.RootId, unknown, "unknown.txt", now);
        await old.Context.Database.ExecuteSqlAsync($"""
            INSERT INTO Changes (MountId, Seq, Kind, NodeId, ParentId, Name, NodeKind, OriginDeviceId, At)
            VALUES ({old.MountId}, 1, 0, {file}, {old.RootId}, N'made.txt', 0, {maker}, {now})
            """);

        Assert.Equal(0, await MigrateVerbAsync(old.Connection));

        // The API revision this prepares for reads the column, so it is there although the cutover is still to come.
        await using var after = new DriveDbContext(new DbContextOptionsBuilder<DriveDbContext>().UseSqlServer(old.Connection).Options);
        Assert.True(CutoverPending(after));
        Assert.Equal(maker, await after.Nodes.Where(n => n.Id == file).Select(n => n.CreatedByDeviceId).SingleAsync());
        Assert.Null(await after.Nodes.Where(n => n.Id == unknown).Select(n => n.CreatedByDeviceId).SingleAsync());

        // The old revision is still serving after migrate and makes a file without naming its maker.
        var late = Guid.NewGuid();
        var lateMaker = Guid.NewGuid();
        await InsertOldNodeAsync(after, old.MountId, old.RootId, late, "late.txt", now.AddMinutes(-5));
        await after.Database.ExecuteSqlAsync($"""
            INSERT INTO Changes (MountId, Seq, Kind, NodeId, ParentId, Name, NodeKind, OriginDeviceId, At)
            VALUES ({old.MountId}, 2, 0, {late}, {old.RootId}, N'late.txt', 0, {lateMaker}, {now})
            """);

        // The cutover runs once that revision has stopped, and records it.
        Assert.Equal(0, await CutoverVerbAsync(old.Connection));
        Assert.Equal(lateMaker, await after.Nodes.Where(n => n.Id == late).Select(n => n.CreatedByDeviceId).SingleAsync());

        // So does a later deploy's cutover, which finds the name-key cutover already applied.
        var later = Guid.NewGuid();
        var laterMaker = Guid.NewGuid();
        await after.Database.ExecuteSqlAsync($"""
            INSERT INTO Nodes (Id, MountId, ParentId, Name, NameKey, Kind, CurrentVersionNumber, CreatedAt, UpdatedAt)
            VALUES ({later}, {old.MountId}, {old.RootId}, N'later.txt', {NodeNames.Key("later.txt")}, 0, 0, {now.AddMinutes(-5)}, {now.AddMinutes(-5)})
            """);
        await after.Database.ExecuteSqlAsync($"""
            INSERT INTO Changes (MountId, Seq, Kind, NodeId, ParentId, Name, NodeKind, OriginDeviceId, At)
            VALUES ({old.MountId}, 3, 0, {later}, {old.RootId}, N'later.txt', 0, {laterMaker}, {now})
            """);
        Assert.Equal(0, await CutoverVerbAsync(old.Connection));
        Assert.Equal(laterMaker, await after.Nodes.Where(n => n.Id == later).Select(n => n.CreatedByDeviceId).SingleAsync());

        // Another migrate run applies nothing more and keeps what was recorded.
        Assert.Equal(0, await MigrateVerbAsync(old.Connection));
        Assert.Empty(await after.Database.GetPendingMigrationsAsync());
        Assert.Equal(maker, await after.Nodes.Where(n => n.Id == file).Select(n => n.CreatedByDeviceId).SingleAsync());
    }

    [Fact]
    public async Task The_cutover_refuses_while_an_old_writer_is_still_creating_nodes_and_then_dedupes_and_makes_the_key_unique()
    {
        await using var old = await StartAtPreviousSchemaAsync();
        var now = DateTimeOffset.UtcNow;
        foreach (var name in new[] { "Dup.txt", "dup.txt", "Other.txt" })
        {
            await InsertOldNodeAsync(old.Context, old.MountId, old.RootId, Guid.NewGuid(), name, now.AddMinutes(-10));
        }

        Assert.Equal(0, await MigrateVerbAsync(old.Connection));

        // The old revision is still serving: it creates a node without a key after the backfill.
        var straggler = Guid.NewGuid();
        await InsertOldNodeAsync(old.Context, old.MountId, old.RootId, straggler, "straggler.txt", DateTimeOffset.UtcNow);

        Assert.Equal(1, await CutoverVerbAsync(old.Connection));
        Assert.True(CutoverPending(old.Context));
        Assert.DoesNotContain("IX_Nodes_MountId_ParentId_NameKey", await IndexesAsync(old.Context));
        Assert.Equal(1, await old.Context.Nodes.CountAsync(n => n.NameKey == ""));

        // The old revision is gone and a minute has passed.
        await old.Context.Database.ExecuteSqlAsync($"UPDATE Nodes SET CreatedAt = {DateTimeOffset.UtcNow.AddMinutes(-5)} WHERE Id = {straggler}");
        Assert.Equal(0, await CutoverVerbAsync(old.Connection));

        Assert.Empty(await old.Context.Database.GetPendingMigrationsAsync());
        var keys = await old.Context.Nodes.Where(n => n.ParentId == old.RootId).Select(n => n.NameKey).ToListAsync();
        Assert.Equal(4, keys.Distinct().Count());
        Assert.DoesNotContain("", keys);
        var indexes = await IndexesAsync(old.Context);
        Assert.Contains("IX_Nodes_MountId_ParentId_NameKey", indexes);
        Assert.DoesNotContain("IX_Nodes_MountId_ParentId_Name", indexes);

        // This is why the cutover waits for the old writer to be gone: from here a writer that sets no key gets its first
        // sibling in and is refused on the second.
        await InsertOldNodeAsync(old.Context, old.MountId, old.RootId, Guid.NewGuid(), "x", DateTimeOffset.UtcNow);
        await Assert.ThrowsAsync<SqlException>(() => InsertOldNodeAsync(old.Context, old.MountId, old.RootId, Guid.NewGuid(), "y", DateTimeOffset.UtcNow));
        await old.Context.Database.ExecuteSqlRawAsync("DELETE FROM Nodes WHERE NameKey = N''");

        // Safe to run again.
        Assert.Equal(0, await CutoverVerbAsync(old.Connection));
        Assert.Equal(0, await MigrateVerbAsync(old.Connection));
    }

    [Fact]
    public async Task A_node_an_old_writer_renamed_after_the_backfill_gets_the_key_of_its_new_name_at_the_cutover()
    {
        await using var old = await StartAtPreviousSchemaAsync();
        var renamed = Guid.NewGuid();
        await InsertOldNodeAsync(old.Context, old.MountId, old.RootId, renamed, "old.txt", DateTimeOffset.UtcNow.AddMinutes(-10));
        Assert.Equal(0, await MigrateVerbAsync(old.Connection));
        Assert.Equal(NodeNames.Key("old.txt"), await old.Context.Nodes.Where(n => n.Id == renamed).Select(n => n.NameKey).SingleAsync());

        // The old revision renames the node and, knowing no key, leaves the old one behind. It has since stopped.
        await old.Context.Database.ExecuteSqlAsync($"UPDATE Nodes SET Name = N'New.TXT', UpdatedAt = {DateTimeOffset.UtcNow.AddMinutes(-5)} WHERE Id = {renamed}");

        Assert.Equal(0, await CutoverVerbAsync(old.Connection));

        Assert.Equal(NodeNames.Key("new.txt"), await old.Context.Nodes.Where(n => n.Id == renamed).Select(n => n.NameKey).SingleAsync());
        var now = DateTimeOffset.UtcNow;

        // The old name is free again, and the current one is held.
        await old.Context.Database.ExecuteSqlAsync($"""
            INSERT INTO Nodes (Id, MountId, ParentId, Name, NameKey, Kind, CurrentVersionNumber, CreatedAt, UpdatedAt)
            VALUES ({Guid.NewGuid()}, {old.MountId}, {old.RootId}, N'old.txt', {NodeNames.Key("old.txt")}, 0, 0, {now}, {now})
            """);
        await Assert.ThrowsAsync<SqlException>(() => old.Context.Database.ExecuteSqlAsync($"""
            INSERT INTO Nodes (Id, MountId, ParentId, Name, NameKey, Kind, CurrentVersionNumber, CreatedAt, UpdatedAt)
            VALUES ({Guid.NewGuid()}, {old.MountId}, {old.RootId}, N'NEW.txt', {NodeNames.Key("new.txt")}, 0, 0, {now}, {now})
            """));
    }

    [Fact]
    public async Task A_rename_by_a_writer_that_is_still_running_corrects_the_key_but_refuses_the_cutover()
    {
        await using var old = await StartAtPreviousSchemaAsync();
        var renamed = Guid.NewGuid();
        await InsertOldNodeAsync(old.Context, old.MountId, old.RootId, renamed, "before.txt", DateTimeOffset.UtcNow.AddMinutes(-10));
        Assert.Equal(0, await MigrateVerbAsync(old.Connection));
        await old.Context.Database.ExecuteSqlAsync($"UPDATE Nodes SET Name = N'after.txt', UpdatedAt = {DateTimeOffset.UtcNow} WHERE Id = {renamed}");

        Assert.Equal(1, await CutoverVerbAsync(old.Connection));

        Assert.True(CutoverPending(old.Context));
        Assert.Equal(NodeNames.Key("after.txt"), await old.Context.Nodes.Where(n => n.Id == renamed).Select(n => n.NameKey).SingleAsync());
    }

    [Fact]
    public async Task A_generated_key_never_equals_a_siblings_own_key_even_when_a_name_looks_like_one()
    {
        await using var old = await StartAtPreviousSchemaAsync();
        var now = DateTimeOffset.UtcNow;

        // "a" and "A" fold together; the second is given its id as a suffix. The third sibling is named exactly like that
        // suffixed key (an id with no letters in it reads the same in either case), which a "#" separator would collide with.
        var second = Guid.Parse("11111111-1111-1111-1111-111111111111");
        await InsertOldNodeAsync(old.Context, old.MountId, old.RootId, Guid.NewGuid(), "a", now.AddMinutes(-30));
        await InsertOldNodeAsync(old.Context, old.MountId, old.RootId, second, "A", now.AddMinutes(-20));
        await InsertOldNodeAsync(old.Context, old.MountId, old.RootId, Guid.NewGuid(), "a#11111111-1111-1111-1111-111111111111", now.AddMinutes(-10));

        Assert.Equal(0, await MigrateVerbAsync(old.Connection));
        Assert.Equal(0, await CutoverVerbAsync(old.Connection));

        Assert.Empty(await old.Context.Database.GetPendingMigrationsAsync());
        var keys = await old.Context.Nodes.Where(n => n.ParentId == old.RootId).Select(n => n.NameKey).ToListAsync();
        Assert.Equal(3, keys.Distinct().Count());
    }

    [Fact]
    public async Task A_database_that_ran_the_superseded_one_step_migration_upgrades_through_migrate_and_cutover()
    {
        await using var old = await StartAtPreviousSchemaAsync();
        var now = DateTimeOffset.UtcNow;
        foreach (var name in new[] { "One.txt", "two.txt" })
        {
            await InsertOldNodeAsync(old.Context, old.MountId, old.RootId, Guid.NewGuid(), name, now.AddMinutes(-10));
        }

        // What the earlier version of the change left behind: the column, keys, the unique key index, no old index,
        // and a history row under an id this build no longer has.
        await old.Context.Database.ExecuteSqlRawAsync("DROP INDEX [IX_Nodes_MountId_ParentId_Name] ON [Nodes]");
        await old.Context.Database.ExecuteSqlRawAsync("ALTER TABLE [Nodes] ADD [NameKey] nvarchar(510) COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT [DF_Nodes_NameKey] DEFAULT N''");
        await old.Context.Database.ExecuteSqlRawAsync("UPDATE Nodes SET NameKey = LOWER(Name)");
        await old.Context.Database.ExecuteSqlRawAsync(
            "CREATE UNIQUE INDEX [IX_Nodes_MountId_ParentId_NameKey] ON [Nodes] ([MountId], [ParentId], [NameKey]) WHERE [DeletedAt] IS NULL");
        await old.Context.Database.ExecuteSqlRawAsync(
            "INSERT INTO [__EFMigrationsHistory] ([MigrationId], [ProductVersion]) VALUES (N'20261201183011_NodeNameKeys', N'11.0.0')");

        // That version ran a while ago; nothing is touching the table now.
        await old.Context.Database.ExecuteSqlAsync($"UPDATE Nodes SET UpdatedAt = {DateTimeOffset.UtcNow.AddMinutes(-30)}");

        Assert.Equal(0, await MigrateVerbAsync(old.Connection));
        Assert.Equal(0, await CutoverVerbAsync(old.Connection));

        Assert.Empty(await old.Context.Database.GetPendingMigrationsAsync());
        var keys = await old.Context.Nodes.Where(n => n.ParentId == old.RootId).Select(n => n.NameKey).OrderBy(k => k).ToListAsync();
        Assert.Equal([NodeNames.Key("one.txt"), NodeNames.Key("two.txt")], keys);
        var indexes = await IndexesAsync(old.Context);
        Assert.Single(indexes, i => i == "IX_Nodes_MountId_ParentId_NameKey");
        Assert.DoesNotContain("IX_Nodes_MountId_ParentId_Name", indexes);
        Assert.DoesNotContain("IX_Nodes_KeylessNames", indexes);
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

        Assert.True(CutoverPending(old.Context));
        var keys = await old.Context.Nodes.Where(n => n.ParentId == old.RootId).Select(n => n.NameKey).ToListAsync();
        Assert.Equal(2, keys.Count);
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
        Assert.True(CutoverPending(old.Context));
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
