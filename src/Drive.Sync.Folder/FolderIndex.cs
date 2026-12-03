using System.Globalization;
using Microsoft.Data.Sqlite;

namespace Drive.Sync.Folder;

/// <summary>
/// The folder adapter's own bookkeeping in a small SQLite file: which zero-byte files are placeholders, and the
/// size and time each hydrated file had when it was last known to match the server.
/// </summary>
/// <remarks>
/// Placeholders are recorded here instead of in an extended attribute. An attribute travels with copies: a file
/// copied with <c>cp -p</c> or restored by a backup would carry the "cold" mark onto a real file, and an editor that
/// saves by writing a new file drops it, so a real empty file could be mistaken for a placeholder or the reverse.
/// Extended attributes are also missing on tmpfs, FAT and some network shares. A row keyed by path has neither
/// problem, and a placeholder only counts while the file is still zero bytes.
/// </remarks>
internal sealed class FolderIndex : IDisposable
{
    private readonly SqliteConnection _db;
    private readonly object _gate = new();

    public FolderIndex(string path)
    {
        _db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
        }.ToString());
        _db.Open();
        Execute("PRAGMA journal_mode = WAL");
        Execute("PRAGMA synchronous = NORMAL");
        Execute(
            """
            CREATE TABLE IF NOT EXISTS placeholders (path TEXT NOT NULL PRIMARY KEY, size INTEGER NOT NULL, version INTEGER NOT NULL, stamp INTEGER NOT NULL DEFAULT 0) WITHOUT ROWID;
            CREATE TABLE IF NOT EXISTS clean (path TEXT NOT NULL PRIMARY KEY, size INTEGER NOT NULL, mtime INTEGER NOT NULL) WITHOUT ROWID;
            CREATE TABLE IF NOT EXISTS meta (key TEXT NOT NULL PRIMARY KEY, value TEXT NOT NULL) WITHOUT ROWID;
            CREATE TABLE IF NOT EXISTS asides (aside TEXT NOT NULL PRIMARY KEY, target TEXT NOT NULL, size INTEGER NOT NULL, mtime INTEGER NOT NULL, removing INTEGER NOT NULL DEFAULT 0) WITHOUT ROWID;
            """);
        AddStampColumnIfMissing();
        AddColumnIfMissing("clean", "ino", "INTEGER NOT NULL DEFAULT 0");
        AddColumnIfMissing("clean", "ctime", "INTEGER NOT NULL DEFAULT 0");
        AddColumnIfMissing("clean", "hash", "TEXT NULL");
        AddColumnIfMissing("asides", "ino", "INTEGER NOT NULL DEFAULT 0");
        Execute(
            """
            CREATE INDEX IF NOT EXISTS ix_placeholders_stamp ON placeholders (stamp);
            CREATE INDEX IF NOT EXISTS ix_clean_identity ON clean (size, mtime);
            """);
    }

    private void AddColumnIfMissing(string table, string column, string definition)
    {
        using var cmd = Command($"SELECT COUNT(*) FROM pragma_table_info('{table}') WHERE name = @c", ("c", column));
        if (Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture) == 0)
        {
            Execute($"ALTER TABLE {table} ADD COLUMN {column} {definition}");
        }
    }

    private void AddStampColumnIfMissing()
    {
        using var cmd = Command("SELECT COUNT(*) FROM pragma_table_info('placeholders') WHERE name = 'stamp'");
        if (Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture) == 0)
        {
            Execute("ALTER TABLE placeholders ADD COLUMN stamp INTEGER NOT NULL DEFAULT 0");
        }
    }

    /// <summary>Records that what is at <paramref name="target"/> may be moved to <paramref name="aside"/> while it is replaced.</summary>
    /// <param name="aside">The private name the entry moves to while it is checked.</param>
    /// <param name="target">The entry's own path.</param>
    /// <param name="size">The length the caller checked it had.</param>
    /// <param name="mtimeTicks">The modification time the caller checked it had.</param>
    /// <param name="removing">True when the entry is being removed, not replaced: an interrupted removal finishes
    /// instead of putting the entry back.</param>
    /// <param name="ino">The file object the caller checked it was, 0 when unknown: recovery removes only that object.</param>
    public void AddAside(string aside, string target, long size, long mtimeTicks, bool removing = false, long ino = 0)
    {
        lock (_gate)
        {
            Execute(
                "INSERT OR REPLACE INTO asides (aside, target, size, mtime, removing, ino) VALUES (@a, @t, @s, @m, @r, @i)",
                ("a", aside), ("t", target), ("s", size), ("m", mtimeTicks), ("r", removing ? 1L : 0L), ("i", ino));
        }
    }

    public void RemoveAside(string aside)
    {
        lock (_gate)
        {
            Execute("DELETE FROM asides WHERE aside = @a", ("a", aside));
        }
    }

    public IReadOnlyList<(string Aside, string Target, long Size, long MTimeTicks, bool Removing, long Ino)> ListAsides()
    {
        lock (_gate)
        {
            using var cmd = Command("SELECT aside, target, size, mtime, removing, ino FROM asides");
            using var reader = cmd.ExecuteReader();
            var rows = new List<(string, string, long, long, bool, long)>();
            while (reader.Read())
            {
                rows.Add((reader.GetString(0), reader.GetString(1), reader.GetInt64(2), reader.GetInt64(3), reader.GetInt64(4) != 0, reader.GetInt64(5)));
            }

            return rows;
        }
    }

    public string? GetMeta(string key)
    {
        lock (_gate)
        {
            using var cmd = Command("SELECT value FROM meta WHERE key = @k", ("k", key));
            return cmd.ExecuteScalar() as string;
        }
    }

    public void SetMeta(string key, string value)
    {
        lock (_gate)
        {
            Execute("INSERT INTO meta (key, value) VALUES (@k, @v) ON CONFLICT(key) DO UPDATE SET value = @v", ("k", key), ("v", value));
        }
    }

    /// <summary>Whether the index records any placeholder or clean file at all.</summary>
    public bool HasEntries()
    {
        lock (_gate)
        {
            using var cmd = Command("SELECT EXISTS (SELECT 1 FROM placeholders) OR EXISTS (SELECT 1 FROM clean)");
            return Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture) != 0;
        }
    }

    /// <summary>The identity stamp a placeholder file carries as its modification time, or 0 when it has none.</summary>
    public long GetPlaceholderStamp(string path)
    {
        lock (_gate)
        {
            using var cmd = Command("SELECT stamp FROM placeholders WHERE path = @p", ("p", path));
            return cmd.ExecuteScalar() is long stamp ? stamp : 0;
        }
    }

    /// <summary>The path of the placeholder carrying <paramref name="stamp"/>, if any.</summary>
    public string? FindPlaceholderByStamp(long stamp)
    {
        if (stamp <= 0)
        {
            return null;
        }

        lock (_gate)
        {
            using var cmd = Command("SELECT path FROM placeholders WHERE stamp = @s LIMIT 1", ("s", stamp));
            return cmd.ExecuteScalar() as string;
        }
    }

    /// <summary>Paths whose last recorded clean content had this size and modification time.</summary>
    public IReadOnlyList<string> FindCleanPaths(long size, long mtimeTicks)
    {
        lock (_gate)
        {
            using var cmd = Command("SELECT path FROM clean WHERE size = @s AND mtime = @m LIMIT 5", ("s", size), ("m", mtimeTicks));
            using var reader = cmd.ExecuteReader();
            var paths = new List<string>();
            while (reader.Read())
            {
                paths.Add(reader.GetString(0));
            }

            return paths;
        }
    }

    public void RemovePath(string path)
    {
        lock (_gate)
        {
            Execute("DELETE FROM placeholders WHERE path = @p", ("p", path));
            Execute("DELETE FROM clean WHERE path = @p", ("p", path));
        }
    }

    public (long Size, long Version)? GetPlaceholder(string path)
    {
        lock (_gate)
        {
            using var cmd = Command("SELECT size, version FROM placeholders WHERE path = @p", ("p", path));
            using var reader = cmd.ExecuteReader();
            return reader.Read() ? (reader.GetInt64(0), reader.GetInt64(1)) : null;
        }
    }

    public void SetPlaceholder(string path, long size, long version, long stamp)
    {
        lock (_gate)
        {
            Execute(
                "INSERT INTO placeholders (path, size, version, stamp) VALUES (@p, @s, @v, @st) ON CONFLICT(path) DO UPDATE SET size = @s, version = @v, stamp = @st",
                ("p", path), ("s", size), ("v", version), ("st", stamp));
        }
    }

    public void RemovePlaceholder(string path)
    {
        lock (_gate)
        {
            Execute("DELETE FROM placeholders WHERE path = @p", ("p", path));
        }
    }

    public CleanRecord? GetClean(string path)
    {
        lock (_gate)
        {
            using var cmd = Command("SELECT size, mtime, ino, ctime, hash FROM clean WHERE path = @p", ("p", path));
            using var reader = cmd.ExecuteReader();
            return reader.Read()
                ? new CleanRecord(reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3), reader.IsDBNull(4) ? null : reader.GetString(4))
                : null;
        }
    }

    public void SetClean(string path, CleanRecord record)
    {
        lock (_gate)
        {
            Execute(
                """
                INSERT INTO clean (path, size, mtime, ino, ctime, hash) VALUES (@p, @s, @m, @i, @c, @h)
                ON CONFLICT(path) DO UPDATE SET size = @s, mtime = @m, ino = @i, ctime = @c, hash = @h
                """,
                ("p", path), ("s", record.Size), ("m", record.MTimeTicks), ("i", record.Ino), ("c", record.CTimeTicks), ("h", (object?)record.Hash ?? DBNull.Value));
        }
    }

    public void RemoveClean(string path)
    {
        lock (_gate)
        {
            Execute("DELETE FROM clean WHERE path = @p", ("p", path));
        }
    }

    /// <summary>Forgets a path and everything under it.</summary>
    public void RemoveTree(string path)
    {
        lock (_gate)
        {
            var like = EscapeLike(path) + "/%";
            Execute("DELETE FROM placeholders WHERE path = @p OR path LIKE @l ESCAPE '\\'", ("p", path), ("l", like));
            Execute("DELETE FROM clean WHERE path = @p OR path LIKE @l ESCAPE '\\'", ("p", path), ("l", like));
        }
    }

    /// <summary>
    /// Re-keys a path and everything under it after a move. A row already at the destination is replaced, so a move
    /// that was already recorded (by the adapter's own move, then again by the watcher's report of it) is not an error.
    /// </summary>
    public void MoveTree(string from, string to)
    {
        lock (_gate)
        {
            foreach (var table in new[] { "placeholders", "clean" })
            {
                Execute(
                    $"""
                    UPDATE OR REPLACE {table} SET path = @to || substr(path, @len + 1)
                    WHERE path = @from OR path LIKE @like ESCAPE '\'
                    """,
                    ("to", to), ("len", (long)from.Length), ("from", from), ("like", EscapeLike(from) + "/%"));
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _db.Dispose();
        }
    }

    private static string EscapeLike(string text) =>
        text.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("%", "\\%", StringComparison.Ordinal).Replace("_", "\\_", StringComparison.Ordinal);

    private SqliteCommand Command(string sql, params (string Name, object Value)[] args)
    {
        var cmd = _db.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (name, value) in args)
        {
            cmd.Parameters.AddWithValue("@" + name, value);
        }

        return cmd;
    }

    private void Execute(string sql, params (string Name, object Value)[] args)
    {
        using var cmd = Command(sql, args);
        cmd.ExecuteNonQuery();
    }

    internal static string Describe(long ticks) => ticks.ToString(CultureInfo.InvariantCulture);
}

/// <summary>
/// What the adapter knows about a clean file: its length and modification time (which survive a rename, so a moved file
/// can be recognised), which file object it was (inode and change time, which any write moves), and the hash of its
/// content when known. Null hash: recorded before hashes were kept, or by a caller that could not say.
/// </summary>
internal readonly record struct CleanRecord(long Size, long MTimeTicks, long Ino, long CTimeTicks, string? Hash);
