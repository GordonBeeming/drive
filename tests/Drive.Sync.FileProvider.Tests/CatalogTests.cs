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
}
