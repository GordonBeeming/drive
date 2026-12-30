using System.Globalization;
using Drive.Contracts;
using Microsoft.Data.Sqlite;

namespace Drive.Sync.FileProvider.Catalog;

/// <summary>Why a staged file is on disk.</summary>
internal enum StagedKind
{
    /// <summary>No staged file.</summary>
    None = 0,

    /// <summary>Bytes the engine hydrated, waiting for the system to fetch them.</summary>
    Hydrated = 1,

    /// <summary>Local content the extension handed over, waiting for the engine to upload it.</summary>
    Pending = 2,
}

/// <summary>One item the system knows about, with what the adapter tracks about its content.</summary>
internal sealed record ItemRow
{
    public required string Id { get; init; }

    public required string Parent { get; init; }

    public required string Name { get; init; }

    public required bool IsDirectory { get; init; }

    /// <summary>Size of the content the item stands for.</summary>
    public long Size { get; init; }

    /// <summary>The server version number of the content, 0 for none or for content only this device has.</summary>
    public long Version { get; init; }

    /// <summary>Opaque token the system compares to tell whether content changed.</summary>
    public string ContentVersion { get; init; } = "s0";

    /// <summary>The sequence number at which the name or parent last changed.</summary>
    public long MetaVersion { get; init; }

    /// <summary>Modification time, seconds since the Unix epoch.</summary>
    public double Mtime { get; init; }

    /// <summary>SHA-256 of the content the server has, as hex; null when this device has never been told.</summary>
    public string? CleanHash { get; init; }

    /// <summary>SHA-256 of the newest local content seen, as hex.</summary>
    public string? CurrentHash { get; init; }

    /// <summary>Size and modification ticks of the file when <see cref="CurrentHash"/> was computed.</summary>
    public long HashedSize { get; init; } = -1;

    public long HashedTicks { get; init; } = -1;

    public string? StagedPath { get; init; }

    public StagedKind StagedKind { get; init; }

    public bool KeepDownloaded { get; init; }

    /// <summary>When a hydrated staged file stops counting as content and may be deleted, in Unix milliseconds.</summary>
    public long StagedUntilMs { get; init; }

    /// <summary>The sequence number of the last change the system has to be told about.</summary>
    public long ChangeSeq { get; init; }

    /// <summary>The engine's node id, once the engine has told the adapter.</summary>
    public string? EngineId { get; init; }
}

/// <summary>What the changes feed has to say since an anchor.</summary>
internal sealed record ChangeBatch(IReadOnlyList<ItemRow> Updated, IReadOnlyList<string> Deleted, long LastSeq, bool More);

/// <summary>
/// The adapter's own record of what the system has been shown: item identifiers, the tree, versions and the log
/// of changes the system has not seen. It is the adapter's truth for enumeration, so it survives restarts.
/// One connection, one lock.
/// </summary>
internal sealed class ItemCatalog : IDisposable
{
    public const string RootId = "root";

    private const string Columns =
        "id, parent, name, is_dir, size, version, content_ver, meta_ver, mtime, clean_hash, cur_hash, hash_size, hash_ticks, "
        + "staged_path, staged_kind, staged_until, change_seq, engine_id, keep_downloaded";

    private const int SchemaVersion = 4;
    private const int MaxTombstones = 50_000;

    private readonly SqliteConnection _db;
    private readonly object _gate = new();
    private int _depth;

    private ItemCatalog(SqliteConnection db) => _db = db;

    /// <summary>True when this open created the catalog, so it knows nothing the system was ever told.</summary>
    public bool WasCreated { get; private set; }

    /// <summary>Identifies this catalog's lifetime: an anchor from another epoch is not understood.</summary>
    public string Epoch { get; private set; } = string.Empty;

    /// <summary>The newest sequence number handed out.</summary>
    public long CurrentSeq
    {
        get
        {
            lock (_gate)
            {
                return ScalarLong("SELECT value FROM meta WHERE key = 'seq'");
            }
        }
    }

    /// <summary>The oldest anchor sequence the log can still answer.</summary>
    public long Floor
    {
        get
        {
            lock (_gate)
            {
                return ScalarLong("SELECT value FROM meta WHERE key = 'floor'");
            }
        }
    }

    public static ItemCatalog Open(string path) => Open(path, null);

    /// <param name="path">The database file.</param>
    /// <param name="duringCreation">Runs in the middle of creating a new catalog, where a failure must leave nothing behind; tests use it.</param>
    internal static ItemCatalog Open(string path, Action? duringCreation)
    {
        var builder = new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false };
        var db = new SqliteConnection(builder.ToString());
        db.Open();
        var catalog = new ItemCatalog(db);
        try
        {
            catalog.Initialize(duringCreation);
            return catalog;
        }
        catch
        {
            catalog.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _db.Dispose();
        }
    }

    private void Initialize(Action? duringCreation)
    {
        lock (_gate)
        {
            Execute("PRAGMA journal_mode = WAL");
            Execute("PRAGMA synchronous = NORMAL");
            var version = ScalarLong("PRAGMA user_version");
            if (version > SchemaVersion)
            {
                throw new InvalidOperationException($"The item catalog is schema version {version}; this build understands {SchemaVersion}.");
            }

            if (version == 0)
            {
                WasCreated = true;

                // One transaction, so a kill part way leaves no catalog that opens without its root or its meta rows.
                InTransaction(() =>
                {
                    CreateSchemaAndRoot(duringCreation);
                });
            }

            if (version == 1)
            {
                // Version 1 had no index on a tombstone's id, which every saved row looks up to cancel a delete of the same id.
                InTransaction(() =>
                {
                    Execute("CREATE INDEX IF NOT EXISTS ix_tombstones_id ON tombstones (id)");
                    Execute("PRAGMA user_version = 2");
                });
            }

            if (version is 1 or 2)
            {
                // Version 3 keeps each name in its composed spelling beside the stored one, so a name is found by either
                // spelling with an index lookup, whatever mix of composed and decomposed characters it was stored with.
                InTransaction(() =>
                {
                    if (ScalarLong("SELECT COUNT(*) FROM pragma_table_info('items') WHERE name = 'name_form'") == 0)
                    {
                        Execute("ALTER TABLE items ADD COLUMN name_form TEXT NOT NULL DEFAULT ''");
                    }

                    BackfillNameForms();
                    Execute("CREATE INDEX IF NOT EXISTS ix_items_parent_form ON items (parent, name_form)");
                    Execute("PRAGMA user_version = 3");
                });
            }

            if (version is > 0 and < 4)
            {
                // An old clean hash is no proof that macOS still has the bytes. Leave legacy items lazy
                // until a save, download or explicit pull confirms the user wants them here.
                InTransaction(() =>
                {
                    if (ScalarLong("SELECT COUNT(*) FROM pragma_table_info('items') WHERE name = 'keep_downloaded'") == 0)
                    {
                        Execute("ALTER TABLE items ADD COLUMN keep_downloaded INTEGER NOT NULL DEFAULT 0");
                    }

                    Execute("PRAGMA user_version = 4");
                });
            }

            Epoch = GetMeta("epoch") ?? throw new InvalidOperationException("The item catalog has no epoch.");
        }
    }

    /// <summary>Gives every row the composed spelling of its name; rows are never renamed or dropped, however many spellings of one name there are.</summary>
    private void BackfillNameForms()
    {
        var rows = new List<(string Id, string Name)>();
        using (var select = _db.CreateCommand())
        {
            select.CommandText = "SELECT id, name FROM items WHERE name <> ''";
            using var reader = select.ExecuteReader();
            while (reader.Read())
            {
                rows.Add((reader.GetString(0), reader.GetString(1)));
            }
        }

        foreach (var (id, name) in rows)
        {
            Execute("UPDATE items SET name_form = $a WHERE id = $b", NameForms.Composed(name), id);
        }
    }

    private void CreateSchemaAndRoot(Action? duringCreation)
    {
        Execute(
            """
            CREATE TABLE meta (key TEXT NOT NULL PRIMARY KEY, value TEXT NOT NULL);
            CREATE TABLE items (
                id          TEXT NOT NULL PRIMARY KEY,
                parent      TEXT NOT NULL,
                name        TEXT NOT NULL,
                is_dir      INTEGER NOT NULL,
                size        INTEGER NOT NULL DEFAULT 0,
                version     INTEGER NOT NULL DEFAULT 0,
                content_ver TEXT NOT NULL,
                meta_ver    INTEGER NOT NULL DEFAULT 0,
                mtime       REAL NOT NULL DEFAULT 0,
                clean_hash  TEXT NULL,
                cur_hash    TEXT NULL,
                hash_size   INTEGER NOT NULL DEFAULT -1,
                hash_ticks  INTEGER NOT NULL DEFAULT -1,
                staged_path TEXT NULL,
                staged_kind INTEGER NOT NULL DEFAULT 0,
                staged_until INTEGER NOT NULL DEFAULT 0,
                change_seq  INTEGER NOT NULL DEFAULT 0,
                engine_id   TEXT NULL,
                keep_downloaded INTEGER NOT NULL DEFAULT 0,
                name_form   TEXT NOT NULL DEFAULT ''
            );
            CREATE UNIQUE INDEX ux_items_parent_name ON items (parent, name);
            CREATE INDEX ix_items_parent_form ON items (parent, name_form);
            CREATE INDEX ix_items_change ON items (change_seq);
            CREATE INDEX ix_items_engine ON items (engine_id);
            CREATE TABLE tombstones (id TEXT NOT NULL, seq INTEGER NOT NULL);
            CREATE INDEX ix_tombstones_seq ON tombstones (seq);
            CREATE INDEX ix_tombstones_id ON tombstones (id);
            """);
        Execute("PRAGMA user_version = " + SchemaVersion.ToString(CultureInfo.InvariantCulture));
        SetMeta("epoch", Guid.NewGuid().ToString("N")[..12]);
        SetMeta("seq", "1");
        SetMeta("floor", "0");
        duringCreation?.Invoke();
        using var root = _db.CreateCommand();
        root.CommandText = $"INSERT INTO items ({Columns}) VALUES ($id,$parent,$name,1,0,0,'s0',0,0,NULL,NULL,-1,-1,NULL,0,0,1,NULL,0)";
        root.Parameters.AddWithValue("$id", RootId);
        root.Parameters.AddWithValue("$parent", RootId);
        root.Parameters.AddWithValue("$name", string.Empty);
        root.ExecuteNonQuery();
    }

    /// <summary>Where the domain's folder was last seen, kept so a restarted daemon can look at it before the domain is looked up.</summary>
    public string? SavedDomainFolder
    {
        get => GetMeta("domain_folder");
        set
        {
            if (value is not null)
            {
                SetMeta("domain_folder", value);
            }
        }
    }

    // ---- transactions ----

    public T InTransaction<T>(Func<T> work)
    {
        lock (_gate)
        {
            if (_depth > 0)
            {
                return work();
            }

            Execute("BEGIN IMMEDIATE");
            _depth++;
            try
            {
                var result = work();
                Execute("COMMIT");
                return result;
            }
            catch (Exception error)
            {
                try
                {
                    // SQLite may already have rolled back the whole transaction.
                    if (SQLitePCL.raw.sqlite3_get_autocommit(_db.Handle) == 0)
                    {
                        Execute("ROLLBACK");
                    }
                }
                catch (Exception rollbackError)
                {
                    error.Data["SQLite rollback failure"] = rollbackError;
                }

                throw;
            }
            finally
            {
                _depth--;
            }
        }
    }

    public void InTransaction(Action work) => InTransaction(() =>
    {
        work();
        return 0;
    });

    /// <summary>Hands out the next sequence number.</summary>
    public long NextSeq()
    {
        lock (_gate)
        {
            var next = ScalarLong("SELECT value FROM meta WHERE key = 'seq'") + 1;
            SetMeta("seq", next.ToString(CultureInfo.InvariantCulture));
            return next;
        }
    }

    // ---- reads ----

    public ItemRow? Get(string id) => QueryOne($"SELECT {Columns} FROM items WHERE id = $a", id);

    /// <summary>
    /// The child with this name in either Unicode spelling: the system hands names out decomposed while a folder on
    /// disk and a typed path are composed, and both are one file (so is any mix of the two). When two rows hold the two spellings, the one the
    /// engine owns (it has an engine id) is returned, then the exact spelling, so the row that owns the node is never
    /// the one that is passed over.
    /// </summary>
    public ItemRow? FindChild(string parentId, string name) =>
        QueryOne(
            $"SELECT {Columns} FROM items WHERE parent = $a AND name_form = $b AND id <> 'root' "
            + "ORDER BY (engine_id IS NOT NULL) DESC, (name = $c) DESC, id LIMIT 1",
            parentId, NameForms.Composed(name), name);

    /// <summary>Every child of a folder that is this name in any spelling, for a caller that has to deal with each row a name is stored under.</summary>
    public IReadOnlyList<ItemRow> FindSpellings(string parentId, string name)
    {
        lock (_gate)
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = $"SELECT {Columns} FROM items WHERE parent = $a AND name_form = $b AND id <> 'root' ORDER BY id";
            Bind(cmd, [parentId, NameForms.Composed(name)]);
            return ReadRows(cmd);
        }
    }

    public ItemRow? FindByEngineId(string engineId) => QueryOne($"SELECT {Columns} FROM items WHERE engine_id = $a", engineId);

    /// <summary>Resolves a mount-relative path, '/' separated; the empty path is the root.</summary>
    public ItemRow? FindByPath(string path)
    {
        var current = Get(RootId);
        if (path.Length == 0)
        {
            return current;
        }

        foreach (var name in path.Split('/'))
        {
            if (current is null || !current.IsDirectory)
            {
                return null;
            }

            current = FindChild(current.Id, name);
        }

        return current;
    }

    /// <summary>The mount-relative path of an item, or null when it or an ancestor is gone.</summary>
    public string? PathOf(string id)
    {
        if (id == RootId)
        {
            return string.Empty;
        }

        var names = new List<string>();
        var current = Get(id);
        for (var depth = 0; current is not null && depth < 1024; depth++)
        {
            if (current.Id == RootId)
            {
                names.Reverse();
                return string.Join('/', names);
            }

            names.Add(current.Name);
            current = Get(current.Parent);
        }

        return null;
    }

    /// <summary>Children ordered by name, starting after <paramref name="afterName"/>.</summary>
    public IReadOnlyList<ItemRow> Children(string parentId, string? afterName, int limit)
    {
        lock (_gate)
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = afterName is null
                ? $"SELECT {Columns} FROM items WHERE parent = $p AND id <> 'root' ORDER BY name LIMIT $limit"
                : $"SELECT {Columns} FROM items WHERE parent = $p AND id <> 'root' AND name > $after ORDER BY name LIMIT $limit";
            cmd.Parameters.AddWithValue("$p", parentId);
            if (afterName is not null)
            {
                cmd.Parameters.AddWithValue("$after", afterName);
            }

            cmd.Parameters.AddWithValue("$limit", limit);
            return ReadRows(cmd);
        }
    }

    /// <summary>Every item below a folder, folder first, for subtree operations.</summary>
    public IReadOnlyList<ItemRow> Subtree(string id)
    {
        var result = new List<ItemRow>();
        var queue = new Queue<string>();
        queue.Enqueue(id);
        while (queue.Count > 0)
        {
            var next = queue.Dequeue();
            if (Get(next) is { } row)
            {
                result.Add(row);
                if (row.IsDirectory)
                {
                    string? after = null;
                    while (true)
                    {
                        var page = Children(row.Id, after, 500);
                        foreach (var child in page)
                        {
                            queue.Enqueue(child.Id);
                        }

                        if (page.Count < 500)
                        {
                            break;
                        }

                        after = page[^1].Name;
                    }
                }
            }
        }

        return result;
    }

    /// <summary>Every item except the root, in id order starting after <paramref name="afterId"/>.</summary>
    public IReadOnlyList<ItemRow> AllItems(string? afterId, int limit)
    {
        lock (_gate)
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = $"SELECT {Columns} FROM items WHERE id <> 'root' AND ($after IS NULL OR id > $after) ORDER BY id LIMIT $limit";
            cmd.Parameters.AddWithValue("$after", (object?)afterId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$limit", limit);
            return ReadRows(cmd);
        }
    }

    /// <summary>Rows that hold a staged file, for the sweep of expired ones.</summary>
    public IReadOnlyList<ItemRow> Staged()
    {
        lock (_gate)
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = $"SELECT {Columns} FROM items WHERE staged_kind <> 0";
            return ReadRows(cmd);
        }
    }

    /// <summary>Rows the daemon found in the folder that the system has not reported yet (see <c>WatcherIdPrefix</c>).</summary>
    public IReadOnlyList<ItemRow> Unconfirmed(string idPrefix)
    {
        lock (_gate)
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = $"SELECT {Columns} FROM items WHERE change_seq = 0 AND id LIKE $prefix || '%' AND id <> 'root'";
            cmd.Parameters.AddWithValue("$prefix", idPrefix);
            return ReadRows(cmd);
        }
    }

    /// <summary>All folders, for the poll that looks for files the system has not reported yet.</summary>
    public IReadOnlyList<ItemRow> Folders()
    {
        lock (_gate)
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = $"SELECT {Columns} FROM items WHERE is_dir = 1";
            return ReadRows(cmd);
        }
    }

    /// <summary>The changes after <paramref name="since"/>, oldest first, at most <paramref name="limit"/> updated items.</summary>
    public ChangeBatch ChangesSince(long since, int limit, bool workingSet = false) =>
        InTransaction(() => ChangesSinceCore(since, limit, workingSet));

    private const string DeliveredPrefix = "delivered:";
    private const string HandedPrefix = "handed:";

    /// <summary>
    /// Notes the folders a working-set reply carries, with the anchor the reply ends at. The reply may never arrive, so
    /// this alone does not make a folder delivered: <see cref="SettleHanded"/> decides that from the next request.
    /// </summary>
    private void RecordHanded(IEnumerable<ItemRow> rows, long anchor)
    {
        foreach (var row in rows.Where(r => r.IsDirectory && r.Id != RootId))
        {
            SetMeta(HandedPrefix + row.Id, anchor.ToString(CultureInfo.InvariantCulture) + "|" + row.ContentVersion);
        }
    }

    /// <summary>
    /// Reads the working set's next request as its answer to the last reply. A request from that reply's anchor or later
    /// says the reply arrived: its folders are delivered from here on (kept in the catalog, so a restarted daemon still
    /// knows), and one touched while the reply was on its way is moved now, so this request reports its new version. A
    /// request from before the anchor is a retry of a reply that was lost: those folders were never delivered and keep
    /// their place ahead of their children.
    /// </summary>
    private void SettleHanded(long since)
    {
        var handed = new List<(string Id, long Anchor, string Version)>();
        using (var cmd = _db.CreateCommand())
        {
            cmd.CommandText = "SELECT key, value FROM meta WHERE key LIKE $a";
            cmd.Parameters.AddWithValue("$a", HandedPrefix + "%");
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var value = reader.GetString(1);
                var cut = value.IndexOf('|', StringComparison.Ordinal);
                if (cut > 0 && long.TryParse(value.AsSpan(0, cut), NumberStyles.None, CultureInfo.InvariantCulture, out var anchor))
                {
                    handed.Add((reader.GetString(0)[HandedPrefix.Length..], anchor, value[(cut + 1)..]));
                }
            }
        }

        Execute("DELETE FROM meta WHERE key LIKE $a", HandedPrefix + "%");
        foreach (var (id, anchor, version) in handed)
        {
            if (since < anchor || Get(id) is not { IsDirectory: true } row)
            {
                continue;
            }

            SetMeta(DeliveredPrefix + id, version);
            if (!string.Equals(row.ContentVersion, version, StringComparison.Ordinal))
            {
                Save(row with { ChangeSeq = NextSeq() });
            }
        }
    }

    /// <summary>
    /// Gives a folder a new content version. A folder the working set is known to hold also gets a new place in the
    /// feed, after the change that touched it, so the next working-set request reports the new version. A folder it does
    /// not hold yet keeps its place, ahead of its children: moving it behind them would deliver a child before its parent.
    /// </summary>
    public void TouchFolder(string id, string contentVersion) => InTransaction(() =>
    {
        if (Get(id) is not { IsDirectory: true } row)
        {
            return;
        }

        var delivered = GetMeta(DeliveredPrefix + id) is not null;
        Save(row with { ContentVersion = contentVersion, ChangeSeq = delivered ? NextSeq() : row.ChangeSeq });
    });

    private ChangeBatch ChangesSinceCore(long since, int limit, bool workingSet)
    {
        lock (_gate)
        {
            if (workingSet)
            {
                SettleHanded(since);
            }

            var current = ScalarLong("SELECT value FROM meta WHERE key = 'seq'");
            using var cmd = _db.CreateCommand();
            cmd.CommandText = $"SELECT {Columns} FROM items WHERE change_seq > $since ORDER BY change_seq LIMIT $limit";
            cmd.Parameters.AddWithValue("$since", since);
            cmd.Parameters.AddWithValue("$limit", limit + 1);
            var rows = ReadRows(cmd);
            var more = rows.Count > limit;
            if (more)
            {
                rows = rows.Take(limit).ToList();
            }

            var upTo = more ? rows[^1].ChangeSeq : current;
            var deleted = new List<string>();
            using var tomb = _db.CreateCommand();
            tomb.CommandText = "SELECT id FROM tombstones WHERE seq > $since AND seq <= $upTo ORDER BY seq";
            tomb.Parameters.AddWithValue("$since", since);
            tomb.Parameters.AddWithValue("$upTo", upTo);
            using (var reader = tomb.ExecuteReader())
            {
                while (reader.Read())
                {
                    deleted.Add(reader.GetString(0));
                }
            }

            if (workingSet)
            {
                RecordHanded(rows, upTo);
            }

            return new ChangeBatch(rows, deleted, upTo, more);
        }
    }

    // ---- writes ----

    /// <summary>Changes a row atomically. Returns the new row, or null when the item is gone.</summary>
    public ItemRow? Update(string id, Func<ItemRow, ItemRow> change)
    {
        return InTransaction(() =>
        {
            var row = Get(id);
            if (row is null)
            {
                return null;
            }

            var updated = change(row);
            Save(updated);
            return updated;
        });
    }

    /// <summary>
    /// Inserts a row or updates the row with the same identifier. A different row already holding the same parent and
    /// name is not replaced: that is a unique-index violation, so two writers that both create the same name cannot
    /// make one of the items vanish.
    /// </summary>
    public void Save(ItemRow row)
    {
        InTransaction(() =>
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText =
                $"INSERT INTO items ({Columns}, name_form) VALUES ($id,$parent,$name,$dir,$size,$version,$cv,$mv,$mtime,$clean,$cur,$hs,$ht,$sp,$sk,$su,$cs,$eid,$keep,$nf) "
                + "ON CONFLICT(id) DO UPDATE SET parent = excluded.parent, name = excluded.name, is_dir = excluded.is_dir, size = excluded.size, "
                + "version = excluded.version, content_ver = excluded.content_ver, meta_ver = excluded.meta_ver, mtime = excluded.mtime, "
                + "clean_hash = excluded.clean_hash, cur_hash = excluded.cur_hash, hash_size = excluded.hash_size, hash_ticks = excluded.hash_ticks, "
                + "staged_path = excluded.staged_path, staged_kind = excluded.staged_kind, staged_until = excluded.staged_until, "
                + "change_seq = excluded.change_seq, engine_id = excluded.engine_id, keep_downloaded = excluded.keep_downloaded, name_form = excluded.name_form";
            cmd.Parameters.AddWithValue("$id", row.Id);
            cmd.Parameters.AddWithValue("$parent", row.Parent);
            cmd.Parameters.AddWithValue("$name", row.Name);
            cmd.Parameters.AddWithValue("$nf", NameForms.Composed(row.Name));
            cmd.Parameters.AddWithValue("$dir", row.IsDirectory ? 1 : 0);
            cmd.Parameters.AddWithValue("$size", row.Size);
            cmd.Parameters.AddWithValue("$version", row.Version);
            cmd.Parameters.AddWithValue("$cv", row.ContentVersion);
            cmd.Parameters.AddWithValue("$mv", row.MetaVersion);
            cmd.Parameters.AddWithValue("$mtime", row.Mtime);
            cmd.Parameters.AddWithValue("$clean", (object?)row.CleanHash ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$cur", (object?)row.CurrentHash ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$hs", row.HashedSize);
            cmd.Parameters.AddWithValue("$ht", row.HashedTicks);
            cmd.Parameters.AddWithValue("$sp", (object?)row.StagedPath ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$sk", (int)row.StagedKind);
            cmd.Parameters.AddWithValue("$su", row.StagedUntilMs);
            cmd.Parameters.AddWithValue("$cs", row.ChangeSeq);
            cmd.Parameters.AddWithValue("$keep", row.KeepDownloaded ? 1 : 0);
            cmd.Parameters.AddWithValue("$eid", (object?)row.EngineId ?? DBNull.Value);
            BeforeWrite?.Invoke(cmd.CommandText);
            cmd.ExecuteNonQuery();

            // An id that is saved again exists again; a delete reported after the update would remove the new item.
            Execute("DELETE FROM tombstones WHERE id = $a", row.Id);
        });
    }

    /// <summary>
    /// Deletes an item and everything below it. With <paramref name="tombstone"/> the system is told about each
    /// deletion; without it the system itself asked for the deletion and already knows.
    /// </summary>
    public IReadOnlyList<ItemRow> RemoveSubtree(string id, bool tombstone)
    {
        return InTransaction(() =>
        {
            var rows = Subtree(id);
            var seq = tombstone && rows.Count > 0 ? NextSeq() : 0;
            foreach (var row in rows)
            {
                Execute("DELETE FROM items WHERE id = $a", row.Id);
                Execute("DELETE FROM meta WHERE key = $a", DeliveredPrefix + row.Id);
                Execute("DELETE FROM meta WHERE key = $a", HandedPrefix + row.Id);
                if (tombstone)
                {
                    Execute("INSERT INTO tombstones (id, seq) VALUES ($a, $b)", row.Id, seq);
                }
            }

            if (tombstone)
            {
                PruneTombstones();
            }

            return rows;
        });
    }

    /// <summary>
    /// Deletes an item and everything below it, but only when <paramref name="allow"/> agrees about the item as it is
    /// when the deletion happens. The question and the deletion are one transaction, so a child or a save that arrives
    /// after the question cannot be removed by an answer that was given before it. Returns null when nothing was deleted.
    /// </summary>
    /// <param name="id">The item to delete.</param>
    /// <param name="tombstone">Whether the system is told about each deletion.</param>
    /// <param name="allow">Answers, for the item as it is now, whether it may be deleted.</param>
    /// <param name="afterCheck">Runs between the answer and the deletion; tests use it to let another writer in.</param>
    public IReadOnlyList<ItemRow>? RemoveSubtreeIf(string id, bool tombstone, Func<ItemRow, bool> allow, Action? afterCheck = null)
    {
        return InTransaction(() =>
        {
            if (Get(id) is not { } row || !allow(row))
            {
                return null;
            }

            afterCheck?.Invoke();
            return RemoveSubtree(id, tombstone);
        });
    }

    private void PruneTombstones()
    {
        var count = ScalarLong("SELECT COUNT(*) FROM tombstones");
        if (count <= MaxTombstones)
        {
            return;
        }

        var cutoff = ScalarLong("SELECT seq FROM tombstones ORDER BY seq DESC LIMIT 1 OFFSET " + (MaxTombstones / 2).ToString(CultureInfo.InvariantCulture));
        Execute("DELETE FROM tombstones WHERE seq <= $a", cutoff);
        SetMeta("floor", cutoff.ToString(CultureInfo.InvariantCulture));
    }

    // ---- plumbing ----

    private ItemRow? QueryOne(string sql, params object[] args)
    {
        lock (_gate)
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = sql;
            Bind(cmd, args);
            return ReadRows(cmd).FirstOrDefault();
        }
    }

    private static List<ItemRow> ReadRows(SqliteCommand cmd)
    {
        var rows = new List<ItemRow>();
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            rows.Add(new ItemRow
            {
                Id = r.GetString(0),
                Parent = r.GetString(1),
                Name = r.GetString(2),
                IsDirectory = r.GetInt64(3) != 0,
                Size = r.GetInt64(4),
                Version = r.GetInt64(5),
                ContentVersion = r.GetString(6),
                MetaVersion = r.GetInt64(7),
                Mtime = r.GetDouble(8),
                CleanHash = r.IsDBNull(9) ? null : r.GetString(9),
                CurrentHash = r.IsDBNull(10) ? null : r.GetString(10),
                HashedSize = r.GetInt64(11),
                HashedTicks = r.GetInt64(12),
                StagedPath = r.IsDBNull(13) ? null : r.GetString(13),
                StagedKind = (StagedKind)r.GetInt32(14),
                StagedUntilMs = r.GetInt64(15),
                ChangeSeq = r.GetInt64(16),
                KeepDownloaded = r.GetInt32(18) != 0,
                EngineId = r.IsDBNull(17) ? null : r.GetString(17),
            });
        }

        return rows;
    }

    private static void Bind(SqliteCommand cmd, object[] args)
    {
        for (var i = 0; i < args.Length; i++)
        {
            cmd.Parameters.AddWithValue("$" + (char)('a' + i), args[i]);
        }
    }

    internal long GetPageCount()
    {
        lock (_gate)
        {
            return ScalarLong("PRAGMA page_count");
        }
    }

    internal long SetMaxPageCount(long pages)
    {
        lock (_gate)
        {
            return ScalarLong("PRAGMA max_page_count = " + pages.ToString(CultureInfo.InvariantCulture));
        }
    }

    // All catalog writes with a unique conflict use the parent/name index; item IDs are upserted.
    internal static bool IsDuplicateName(SqliteException error) => error.SqliteExtendedErrorCode == 2067; // SQLITE_CONSTRAINT_UNIQUE

    /// <summary>Test seam for failing a write on this connection, without filling the host disk.</summary>
    internal Action<string>? BeforeWrite { get; set; }

    private void Execute(string sql, params object[] args)
    {
        if (BeforeWrite is { } beforeWrite && sql is not ("BEGIN IMMEDIATE" or "ROLLBACK"))
        {
            beforeWrite(sql);
        }

        using var cmd = _db.CreateCommand();
        cmd.CommandText = sql;
        Bind(cmd, args);
        cmd.ExecuteNonQuery();
    }

    private long ScalarLong(string sql)
    {
        using var cmd = _db.CreateCommand();
        cmd.CommandText = sql;
        var result = cmd.ExecuteScalar();
        return result switch
        {
            null or DBNull => 0,
            string s => long.Parse(s, CultureInfo.InvariantCulture),
            _ => Convert.ToInt64(result, CultureInfo.InvariantCulture),
        };
    }

    private string? GetMeta(string key)
    {
        using var cmd = _db.CreateCommand();
        cmd.CommandText = "SELECT value FROM meta WHERE key = $a";
        cmd.Parameters.AddWithValue("$a", key);
        return cmd.ExecuteScalar() as string;
    }

    private void SetMeta(string key, string value) =>
        Execute("INSERT INTO meta (key, value) VALUES ($a, $b) ON CONFLICT(key) DO UPDATE SET value = excluded.value", key, value);
}
