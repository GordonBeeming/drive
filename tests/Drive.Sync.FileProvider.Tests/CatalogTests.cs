using Drive.Sync.FileProvider.Catalog;
using Microsoft.Data.Sqlite;

namespace Drive.Sync.FileProvider.Tests;

public sealed class CatalogTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "fk" + Guid.NewGuid().ToString("N")[..8]);
    private readonly ItemCatalog _catalog;

    public CatalogTests()
    {
        Directory.CreateDirectory(_dir);
        _catalog = ItemCatalog.Open(Path.Combine(_dir, "c.db"));
    }

    public void Dispose()
    {
        _catalog.Dispose();
        Directory.Delete(_dir, recursive: true);
    }

    private static ItemRow Row(string id, string name) => new() { Id = id, Parent = ItemCatalog.RootId, Name = name, IsDirectory = false };

    [Fact]
    public void Sqlite_full_preserves_the_failure_and_the_catalog_accepts_writes_after_space_is_freed()
    {
        var pageCount = _catalog.GetPageCount();
        Assert.Equal(pageCount, _catalog.SetMaxPageCount(pageCount));

        var error = Assert.Throws<SqliteException>(() => _catalog.InTransaction(() =>
        {
            _catalog.Save(Row("first", "small"));
            _catalog.Save(Row("second", new string('x', 1_000_000)));
        }));

        Assert.Equal(13, error.SqliteErrorCode);
        Assert.Empty(error.Data);
        Assert.Null(_catalog.Get("first"));
        Assert.Null(_catalog.Get("second"));

        Assert.Equal(pageCount + 1000, _catalog.SetMaxPageCount(pageCount + 1000));
        _catalog.Save(Row("second", new string('x', 1_000_000)));
        Assert.NotNull(_catalog.Get("second"));
    }

    [Fact]
    public void An_identifier_removed_and_made_again_is_not_reported_deleted()
    {
        _catalog.Save(Row("same", "thing") with { IsDirectory = false });
        var before = _catalog.ChangesSince(0, 100).LastSeq;
        _catalog.RemoveSubtree("same", tombstone: true);

        // A node that turned from a file into a folder keeps its id and comes back as a new row.
        _catalog.Save(Row("same", "thing") with { IsDirectory = true, ChangeSeq = _catalog.NextSeq() });

        var changes = _catalog.ChangesSince(before, 100);
        Assert.DoesNotContain("same", changes.Deleted);
        Assert.Contains(changes.Updated, i => i.Id == "same" && i.IsDirectory);
    }

    [Fact]
    public void A_new_catalog_has_its_root_and_bookkeeping_after_one_open()
    {
        Assert.NotNull(_catalog.Get(ItemCatalog.RootId));
        Assert.False(string.IsNullOrEmpty(_catalog.Epoch));
        using var again = ItemCatalog.Open(Path.Combine(_dir, "c.db"));
        Assert.False(again.WasCreated);
        Assert.Equal(_catalog.Epoch, again.Epoch);
    }

    [Fact]
    public void A_catalog_whose_creation_failed_part_way_is_made_again_whole_on_the_next_open()
    {
        var path = Path.Combine(_dir, "interrupted.db");
        Assert.Throws<InvalidOperationException>(() => ItemCatalog.Open(path, () => throw new InvalidOperationException("killed after the schema")));

        using var reopened = ItemCatalog.Open(path);

        Assert.True(reopened.WasCreated);
        Assert.NotNull(reopened.Get(ItemCatalog.RootId));
        Assert.False(string.IsNullOrEmpty(reopened.Epoch));
    }

    [Fact]
    public void Upgrading_leaves_old_clean_items_lazy_and_persists_new_retention_requests()
    {
        var path = Path.Combine(_dir, "v3.db");
        var saved = Row("old", "old.txt") with { CleanHash = "old-hash" };
        using (var old = ItemCatalog.Open(path))
        {
            old.Save(saved);
        }

        using (var raw = new SqliteConnection($"Data Source={path};Pooling=False"))
        {
            raw.Open();
            using var cmd = raw.CreateCommand();
            cmd.CommandText = "ALTER TABLE items DROP COLUMN keep_downloaded; PRAGMA user_version = 3;";
            cmd.ExecuteNonQuery();
        }

        using (var upgraded = ItemCatalog.Open(path))
        {
            Assert.Equal(saved, upgraded.Get(saved.Id));
            upgraded.Save(saved with { KeepDownloaded = true });
        }

        using var reopened = ItemCatalog.Open(path);
        Assert.True(reopened.Get(saved.Id)?.KeepDownloaded);
    }

    [Fact]
    public void A_catalog_from_before_the_tombstone_index_gets_it_when_opened()
    {
        var path = Path.Combine(_dir, "v1.db");
        using (var old = ItemCatalog.Open(path))
        {
        }

        using (var raw = new SqliteConnection($"Data Source={path};Pooling=False"))
        {
            raw.Open();
            using var cmd = raw.CreateCommand();
            cmd.CommandText = "DROP INDEX ix_tombstones_id; PRAGMA user_version = 1;";
            cmd.ExecuteNonQuery();
        }

        using var upgraded = ItemCatalog.Open(path);
        using var check = new SqliteConnection($"Data Source={path};Pooling=False");
        check.Open();
        using var query = check.CreateCommand();
        query.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'index' AND name = 'ix_tombstones_id'";
        Assert.Equal(1L, query.ExecuteScalar());
    }

    [Fact]
    public void A_second_item_under_the_same_name_is_refused_and_the_first_is_kept()
    {
        _catalog.Save(Row("first", "same.txt") with { Size = 10 });

        Assert.Throws<SqliteException>(() => _catalog.Save(Row("second", "same.txt")));

        Assert.Equal(10, _catalog.Get("first")?.Size);
        Assert.Null(_catalog.Get("second"));
    }

    [Fact]
    public void Saving_an_existing_identifier_updates_it_in_place()
    {
        _catalog.Save(Row("a", "a.txt"));

        _catalog.Save(Row("a", "renamed.txt") with { Size = 5 });

        var row = _catalog.Get("a");
        Assert.Equal("renamed.txt", row?.Name);
        Assert.Equal(5, row?.Size);
        Assert.Single(_catalog.Children(ItemCatalog.RootId, null, 10));
    }

    [Fact]
    public void A_new_catalog_says_it_was_created_and_an_existing_one_does_not()
    {
        Assert.True(_catalog.WasCreated);
        _catalog.Dispose();

        using var again = ItemCatalog.Open(Path.Combine(_dir, "c.db"));

        Assert.False(again.WasCreated);
    }

    [Fact]
    public void A_child_is_found_under_either_spelling_of_its_name()
    {
        _catalog.Save(Row("a", "caf\u00E9.txt"));
        _catalog.Save(Row("b", "nai\u0308ve.txt"));

        Assert.Equal("a", _catalog.FindChild(ItemCatalog.RootId, "cafe\u0301.txt")?.Id);
        Assert.Equal("b", _catalog.FindChild(ItemCatalog.RootId, "na\u00EFve.txt")?.Id);
        Assert.Equal("a", _catalog.FindByPath("cafe\u0301.txt")?.Id);
        Assert.Null(_catalog.FindChild(ItemCatalog.RootId, "CAF\u00C9.txt"));
    }

    [Fact]
    public void When_both_spellings_are_stored_the_row_the_engine_owns_is_the_one_found()
    {
        // The unconfirmed row is saved first and has the exact spelling asked for, so the preference for the engine's row is what decides.
        _catalog.Save(Row("owner", "cafe\u0301.txt") with { EngineId = "node-1" });
        _catalog.Save(Row("stray", "caf\u00E9.txt"));

        Assert.Equal("owner", _catalog.FindChild(ItemCatalog.RootId, "caf\u00E9.txt")?.Id);
        Assert.Equal("owner", _catalog.FindChild(ItemCatalog.RootId, "cafe\u0301.txt")?.Id);
        Assert.NotNull(_catalog.Get("stray"));
    }

    [Fact]
    public void A_name_stored_with_a_mix_of_both_spellings_is_found_by_either_whole_spelling()
    {
        _catalog.Save(Row("mixed", "caf\u00E9 nai\u0308ve.txt"));

        Assert.Equal("mixed", _catalog.FindChild(ItemCatalog.RootId, "caf\u00E9 na\u00EFve.txt")?.Id);
        Assert.Equal("mixed", _catalog.FindChild(ItemCatalog.RootId, "cafe\u0301 nai\u0308ve.txt")?.Id);
        Assert.Equal("mixed", _catalog.FindChild(ItemCatalog.RootId, "caf\u00E9 nai\u0308ve.txt")?.Id);
    }

    [Fact]
    public void A_renamed_row_is_found_under_its_new_spelling()
    {
        _catalog.Save(Row("r", "plain.txt"));
        _catalog.Save(Row("r", "cafe\u0301.txt"));

        Assert.Equal("r", _catalog.FindChild(ItemCatalog.RootId, "caf\u00E9.txt")?.Id);
        Assert.Null(_catalog.FindChild(ItemCatalog.RootId, "plain.txt"));
    }

    private string MakeLegacyCatalog(Action<ItemCatalog> seed)
    {
        var path = Path.Combine(_dir, "legacy.db");
        using (var legacy = ItemCatalog.Open(path))
        {
            seed(legacy);
        }

        // A catalog written before the composed name column existed.
        using var raw = new SqliteConnection($"Data Source={path};Pooling=False");
        raw.Open();
        using var cmd = raw.CreateCommand();
        cmd.CommandText = "DROP INDEX ix_items_parent_form; ALTER TABLE items DROP COLUMN name_form; PRAGMA user_version = 2;";
        cmd.ExecuteNonQuery();
        return path;
    }

    [Fact]
    public void The_migration_fills_in_the_composed_name_of_rows_that_were_stored_before_it()
    {
        var path = MakeLegacyCatalog(c => c.Save(Row("mixed", "caf\u00E9 nai\u0308ve.txt")));

        using var migrated = ItemCatalog.Open(path);

        Assert.False(migrated.WasCreated);
        Assert.Equal("mixed", migrated.FindChild(ItemCatalog.RootId, "caf\u00E9 na\u00EFve.txt")?.Id);
        Assert.Equal("mixed", migrated.FindChild(ItemCatalog.RootId, "cafe\u0301 nai\u0308ve.txt")?.Id);
    }

    [Fact]
    public void The_migration_keeps_both_rows_when_both_spellings_were_stored_and_the_engines_row_is_found()
    {
        var path = MakeLegacyCatalog(c =>
        {
            c.Save(Row("owner", "cafe\u0301.txt") with { EngineId = "node-1" });
            c.Save(Row("stray", "caf\u00E9.txt"));
        });

        using var migrated = ItemCatalog.Open(path);

        Assert.NotNull(migrated.Get("owner"));
        Assert.NotNull(migrated.Get("stray"));
        Assert.Equal("owner", migrated.FindChild(ItemCatalog.RootId, "caf\u00E9.txt")?.Id);
    }
}
