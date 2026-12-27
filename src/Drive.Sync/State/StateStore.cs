using System.Globalization;
using System.Text.Json;
using Drive.Contracts;
using Drive.Contracts.Nodes;
using Drive.Sync.Rules;
using Microsoft.Data.Sqlite;

namespace Drive.Sync.State;

/// <summary>Raised when the state database was written by a newer build than this one.</summary>
public sealed class StateSchemaTooNewException(int found, int supported)
    : Exception($"The state database is schema version {found}; this build understands up to {supported}.");

/// <summary>
/// The daemon's local state in one SQLite file: attachments, the node tree with local state, the chunk lists of
/// local content and the durable transfer queue. One connection, one writer: every method takes the same lock, and
/// <see cref="InTransaction{T}"/> groups several into one atomic step. Nothing here awaits, so the lock is never
/// held across a network call.
/// </summary>
internal sealed class StateStore : IDisposable
{
    private const string NodeColumns =
        "mount_id, node_id, parent_id, name, kind, version_id, version_number, hash, size, state, remote_created, last_access, epoch, aux";

    private const string TransferColumns =
        "id, mount_id, kind, node_id, state, priority, attempts, not_before, payload, error, generation, failed_generation, evidence";

    private readonly SqliteConnection _db;
    private readonly object _gate = new();
    private int _depth;

    private StateStore(SqliteConnection db) => _db = db;

    /// <summary>The schema version this build writes.</summary>
    public static int CurrentSchemaVersion => Schema.Migrations.Count;

    /// <summary>Opens or creates the database at <paramref name="path"/> and applies pending migrations.</summary>
    public static StateStore Open(string path)
    {
        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
        };
        var db = new SqliteConnection(builder.ToString());
        db.Open();
        var store = new StateStore(db);
        try
        {
            store.Execute("PRAGMA journal_mode = WAL");
            store.Execute("PRAGMA synchronous = NORMAL");
            store.Execute("PRAGMA foreign_keys = OFF");
            store.Migrate();
            return store;
        }
        catch
        {
            store.Dispose();
            throw;
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        lock (_gate)
        {
            _db.Dispose();
        }
    }

    /// <summary>Runs <paramref name="work"/> in one transaction; nested calls join the outer one.</summary>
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

    /// <summary>Runs <paramref name="work"/> in one transaction.</summary>
    public void InTransaction(Action work) => InTransaction(() =>
    {
        work();
        return 0;
    });

    private void Migrate()
    {
        lock (_gate)
        {
            var version = (int)ScalarLong("PRAGMA user_version");
            if (version > CurrentSchemaVersion)
            {
                throw new StateSchemaTooNewException(version, CurrentSchemaVersion);
            }

            for (var next = version; next < CurrentSchemaVersion; next++)
            {
                InTransaction(() =>
                {
                    Execute(Schema.Migrations[next]);
                    if (next == Schema.NameFormMigration)
                    {
                        BackfillNameForms();
                    }

                    Execute($"PRAGMA user_version = {next + 1}");
                });
            }
        }
    }

    /// <summary>Gives every row of a database that predates the column the composed spelling of its name. No row is renamed or dropped.</summary>
    private void BackfillNameForms()
    {
        var rows = new List<(string Mount, string Node, string Name)>();
        using (var select = Command("SELECT mount_id, node_id, name FROM nodes WHERE name <> ''"))
        using (var reader = select.ExecuteReader())
        {
            while (reader.Read())
            {
                rows.Add((reader.GetString(0), reader.GetString(1), reader.GetString(2)));
            }
        }

        foreach (var (mount, node, name) in rows)
        {
            Execute("UPDATE nodes SET name_form = @f WHERE mount_id = @m AND node_id = @n", ("f", NameForms.Composed(name)), ("m", mount), ("n", node));
        }
    }

    /// <summary>The schema version stored in the database.</summary>
    public int SchemaVersion
    {
        get
        {
            lock (_gate)
            {
                return (int)ScalarLong("PRAGMA user_version");
            }
        }
    }

    // ---- meta ----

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

    // ---- attachments ----

    public void UpsertAttachment(AttachmentRow row)
    {
        lock (_gate)
        {
            Execute(
                """
                INSERT INTO attachments (mount_id, mount_name, local_path, root_node_id, cursor, bootstrapped, rules_json, epoch)
                VALUES (@m, @n, @p, @r, @c, @b, @j, @e)
                ON CONFLICT(mount_id) DO UPDATE SET mount_name = @n, local_path = @p, root_node_id = @r,
                    cursor = @c, bootstrapped = @b, rules_json = @j, epoch = @e
                """,
                ("m", row.MountId), ("n", row.MountName), ("p", row.LocalPath), ("r", row.RootNodeId),
                ("c", row.Cursor), ("b", row.Bootstrapped), ("j", JsonSerializer.Serialize(row.Rules, SyncJsonContext.Default.RuleSet)),
                ("e", row.Epoch));
        }
    }

    public AttachmentRow? GetAttachment(MountId mountId)
    {
        lock (_gate)
        {
            using var cmd = Command(
                "SELECT mount_id, mount_name, local_path, root_node_id, cursor, bootstrapped, rules_json, epoch FROM attachments WHERE mount_id = @m",
                ("m", mountId));
            using var reader = cmd.ExecuteReader();
            return reader.Read() ? ReadAttachment(reader) : null;
        }
    }

    public IReadOnlyList<AttachmentRow> ListAttachments()
    {
        lock (_gate)
        {
            using var cmd = Command(
                "SELECT mount_id, mount_name, local_path, root_node_id, cursor, bootstrapped, rules_json, epoch FROM attachments ORDER BY mount_name");
            using var reader = cmd.ExecuteReader();
            var rows = new List<AttachmentRow>();
            while (reader.Read())
            {
                rows.Add(ReadAttachment(reader));
            }

            return rows;
        }
    }

    public void SetCursor(MountId mountId, long cursor)
    {
        lock (_gate)
        {
            Execute("UPDATE attachments SET cursor = @c WHERE mount_id = @m", ("c", cursor), ("m", mountId));
        }
    }

    public void SetBootstrapped(MountId mountId, long cursor)
    {
        lock (_gate)
        {
            Execute("UPDATE attachments SET bootstrapped = 1, cursor = @c WHERE mount_id = @m", ("c", cursor), ("m", mountId));
        }
    }

    public void SetRules(MountId mountId, RuleSet rules)
    {
        lock (_gate)
        {
            Execute(
                "UPDATE attachments SET rules_json = @j WHERE mount_id = @m",
                ("j", JsonSerializer.Serialize(rules, SyncJsonContext.Default.RuleSet)), ("m", mountId));
        }
    }

    public long NextEpoch(MountId mountId)
    {
        lock (_gate)
        {
            Execute("UPDATE attachments SET epoch = epoch + 1 WHERE mount_id = @m", ("m", mountId));
            using var cmd = Command("SELECT epoch FROM attachments WHERE mount_id = @m", ("m", mountId));
            return Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
        }
    }

    /// <summary>Drops the mount's tree, chunk lists and transfers and marks it as not yet bootstrapped.</summary>
    public void ResetMount(MountId mountId)
    {
        InTransaction(() =>
        {
            ClearMountData(mountId);
            Execute("UPDATE attachments SET bootstrapped = 0, cursor = 0 WHERE mount_id = @m", ("m", mountId));
        });
    }

    /// <summary>Removes the attachment and everything stored for it.</summary>
    public void DeleteAttachment(MountId mountId)
    {
        InTransaction(() =>
        {
            ClearMountData(mountId);
            Execute("DELETE FROM attachments WHERE mount_id = @m", ("m", mountId));
        });
    }

    private void ClearMountData(MountId mountId)
    {
        Execute("DELETE FROM nodes WHERE mount_id = @m", ("m", mountId));
        Execute("DELETE FROM node_chunks WHERE mount_id = @m", ("m", mountId));
        Execute("DELETE FROM transfers WHERE mount_id = @m", ("m", mountId));
    }

    // ---- nodes ----

    public NodeRow? GetNode(MountId mountId, NodeId nodeId)
    {
        lock (_gate)
        {
            using var cmd = Command(
                $"SELECT {NodeColumns} FROM nodes WHERE mount_id = @m AND node_id = @n", ("m", mountId), ("n", nodeId));
            using var reader = cmd.ExecuteReader();
            return reader.Read() ? ReadNode(reader) : null;
        }
    }

    public NodeRow? FindChild(MountId mountId, NodeId parentId, string name)
    {
        lock (_gate)
        {
            // Where the file system folds Unicode normalisation (macOS) a name stored decomposed is found by its composed
            // spelling and the reverse, in any mix; the exact spelling wins when several rows are the same name, so a row
            // that was never folded is not shadowed by a later one. Where it does not fold, two spellings are two files.
            // The primary key covers the mount. Forcing the name-form index keeps SQLite from scanning the mount before sorting.
            using var cmd = FoldsNormalization(mountId)
                ? Command(
                    $"SELECT {NodeColumns} FROM nodes INDEXED BY ix_nodes_name_form WHERE mount_id = @m AND parent_id = @p AND name_form = @form "
                    + "ORDER BY (name = @name) DESC, node_id LIMIT 1",
                    ("m", mountId), ("p", parentId), ("name", name), ("form", NameForms.Composed(name)))
                : Command(
                    $"SELECT {NodeColumns} FROM nodes WHERE mount_id = @m AND parent_id = @p AND name = @name",
                    ("m", mountId), ("p", parentId), ("name", name));
            using var reader = cmd.ExecuteReader();
            return reader.Read() ? ReadNode(reader) : null;
        }
    }

    public IReadOnlyList<NodeRow> ListChildren(MountId mountId, NodeId parentId)
    {
        lock (_gate)
        {
            using var cmd = Command(
                $"SELECT {NodeColumns} FROM nodes WHERE mount_id = @m AND parent_id = @p ORDER BY name",
                ("m", mountId), ("p", parentId));
            using var reader = cmd.ExecuteReader();
            var rows = new List<NodeRow>();
            while (reader.Read())
            {
                rows.Add(ReadNode(reader));
            }

            return rows;
        }
    }

    /// <summary>Resolves a mount-relative path to its node by walking down from the root.</summary>
    public NodeRow? FindByPath(MountId mountId, NodeId rootId, string path)
    {
        lock (_gate)
        {
            var current = GetNode(mountId, rootId);
            if (path.Length == 0)
            {
                return current;
            }

            foreach (var segment in path.Split('/'))
            {
                if (current is null)
                {
                    return null;
                }

                current = FindChild(mountId, current.NodeId, segment);
            }

            return current;
        }
    }

    /// <summary>The mount-relative path of a node, built from its parent chain. Null when the chain is broken.</summary>
    public string? GetPath(MountId mountId, NodeId nodeId)
    {
        lock (_gate)
        {
            var segments = new List<string>();
            var current = GetNode(mountId, nodeId);
            while (current is not null)
            {
                if (current.ParentId is null)
                {
                    segments.Reverse();
                    return string.Join('/', segments);
                }

                segments.Add(current.Name);
                if (segments.Count > 4096)
                {
                    throw new InvalidOperationException("The node tree has a cycle.");
                }

                current = GetNode(mountId, current.ParentId.Value);
            }

            return null;
        }
    }

    private readonly Dictionary<MountId, Func<string, string>> _nameKeys = [];

    /// <summary>Sets how names of <paramref name="mountId"/> are folded to the key rows are indexed under.</summary>
    public void UseNameKeys(MountId mountId, Func<string, string> key)
    {
        lock (_gate)
        {
            _nameKeys[mountId] = key;
        }
    }

    private readonly Dictionary<MountId, Func<bool>> _foldsNormalization = [];

    /// <summary>
    /// Says whether the file system under <paramref name="mountId"/> treats a composed and a decomposed spelling as one
    /// file. Asked at every lookup because an adapter learns it from the folder it serves. A mount that was never told
    /// folds, as macOS does.
    /// </summary>
    public void UseNormalizationFolding(MountId mountId, Func<bool> folds)
    {
        lock (_gate)
        {
            _foldsNormalization[mountId] = folds;
        }
    }

    private bool FoldsNormalization(MountId mountId) => !_foldsNormalization.TryGetValue(mountId, out var folds) || folds();

    private string KeyOf(MountId mountId, string name) => _nameKeys.TryGetValue(mountId, out var key) ? key(name) : name;

    /// <summary>Gives every row of the mount that has no name key one. Cheap once done; run at start.</summary>
    public void BackfillNameKeys(MountId mountId)
    {
        while (true)
        {
            var batch = InTransaction(() =>
            {
                using var select = Command(
                    "SELECT node_id, name FROM nodes WHERE mount_id = @m AND name_key = '' AND name <> '' LIMIT 5000", ("m", mountId));
                var rows = new List<(string Id, string Name)>();
                using (var reader = select.ExecuteReader())
                {
                    while (reader.Read())
                    {
                        rows.Add((reader.GetString(0), reader.GetString(1)));
                    }
                }

                foreach (var (id, name) in rows)
                {
                    Execute("UPDATE nodes SET name_key = @k WHERE mount_id = @m AND node_id = @n", ("k", KeyOf(mountId, name)), ("m", mountId), ("n", id));
                }

                return rows.Count;
            });
            if (batch == 0)
            {
                return;
            }
        }
    }

    private const string FindByNameKeySql =
        $"SELECT {NodeColumns} FROM nodes INDEXED BY ix_nodes_name_key WHERE mount_id = @m AND parent_id = @p AND name_key = @k AND node_id <> @x AND name <> @name AND state <> 6 LIMIT 1";

    /// <summary>A child of <paramref name="parentId"/>, other than <paramref name="except"/>, whose name has this key but is not spelled the same.</summary>
    public NodeRow? FindByNameKey(MountId mountId, NodeId parentId, string key, string name, NodeId except)
    {
        lock (_gate)
        {
            using var cmd = Command(FindByNameKeySql, ("m", mountId), ("p", parentId), ("k", key), ("x", except), ("name", name));
            using var reader = cmd.ExecuteReader();
            return reader.Read() ? ReadNode(reader) : null;
        }
    }

    /// <summary>SQLite's plan for <see cref="FindByNameKey"/>, one step per line, for tests that prove it is a lookup.</summary>
    internal string ExplainFindByNameKey()
    {
        lock (_gate)
        {
            using var cmd = Command(
                "EXPLAIN QUERY PLAN " + FindByNameKeySql,
                ("m", string.Empty), ("p", string.Empty), ("k", string.Empty), ("x", string.Empty), ("name", string.Empty));
            using var reader = cmd.ExecuteReader();
            var steps = new List<string>();
            while (reader.Read())
            {
                steps.Add(reader.GetString(reader.FieldCount - 1));
            }

            return string.Join('\n', steps);
        }
    }

    public void UpsertNode(NodeRow row)
    {
        lock (_gate)
        {
            Execute(
                """
                INSERT INTO nodes (mount_id, node_id, parent_id, name, kind, version_id, version_number, hash, size, state,
                                   remote_created, last_access, epoch, aux, name_key, name_form)
                VALUES (@m, @n, @p, @name, @k, @vi, @vn, @h, @s, @st, @rc, @la, @e, @aux, @nk, @nf)
                ON CONFLICT(mount_id, node_id) DO UPDATE SET parent_id = @p, name = @name, kind = @k, version_id = @vi,
                    version_number = @vn, hash = @h, size = @s, state = @st, remote_created = @rc, last_access = @la,
                    epoch = @e, aux = @aux, name_key = @nk, name_form = @nf
                """,
                ("m", row.MountId), ("n", row.NodeId), ("p", row.ParentId), ("name", row.Name), ("k", (long)row.Kind),
                ("vi", row.VersionId), ("vn", row.VersionNumber), ("h", row.Hash), ("s", row.Size), ("st", (long)row.State),
                ("rc", row.RemoteCreated), ("la", row.LastAccessMs), ("e", row.Epoch), ("aux", row.Aux),
                ("nk", row.Name.Length == 0 ? string.Empty : KeyOf(row.MountId, row.Name)), ("nf", NameForms.Composed(row.Name)));
        }
    }

    public void SetState(MountId mountId, NodeId nodeId, NodeState state, string? aux = null)
    {
        lock (_gate)
        {
            Execute(
                "UPDATE nodes SET state = @s, aux = @aux WHERE mount_id = @m AND node_id = @n",
                ("s", (long)state), ("aux", aux), ("m", mountId), ("n", nodeId));
        }
    }

    /// <summary>
    /// Puts an uploading file back to dirty, unless its row carries <paramref name="keepAux"/>, in one statement so a
    /// mark written by another caller cannot fall between the look and the change.
    /// </summary>
    public void ResetUploadingToDirtyUnless(MountId mountId, NodeId nodeId, string keepAux)
    {
        lock (_gate)
        {
            Execute(
                "UPDATE nodes SET state = @dirty, aux = NULL WHERE mount_id = @m AND node_id = @n AND state = @uploading AND (aux IS NULL OR aux <> @keep)",
                ("dirty", (long)NodeState.Dirty), ("uploading", (long)NodeState.Uploading), ("keep", keepAux), ("m", mountId), ("n", nodeId));
        }
    }

    public void SetContent(MountId mountId, NodeId nodeId, NodeState state, VersionId? versionId, long versionNumber, ContentHash hash, long size, long lastAccessMs)
    {
        lock (_gate)
        {
            Execute(
                """
                UPDATE nodes SET state = @s, version_id = @vi, version_number = @vn, hash = @h, size = @sz, local_size = NULL, last_access = @la, aux = NULL
                WHERE mount_id = @m AND node_id = @n
                """,
                ("s", (long)state), ("vi", versionId), ("vn", versionNumber), ("h", hash), ("sz", size), ("la", lastAccessMs),
                ("m", mountId), ("n", nodeId));
        }
    }

    public void SetServerVersion(MountId mountId, NodeId nodeId, VersionId? versionId, long versionNumber, ContentHash hash, long size)
    {
        lock (_gate)
        {
            Execute(
                "UPDATE nodes SET version_id = @vi, version_number = @vn, hash = @h, size = @sz WHERE mount_id = @m AND node_id = @n",
                ("vi", versionId), ("vn", versionNumber), ("h", hash), ("sz", size), ("m", mountId), ("n", nodeId));
        }
    }

    /// <summary>Records when the lease on a file lapses (0 when unknown, which makes it the next to be renewed).</summary>
    public void SetLeaseUntil(MountId mountId, NodeId nodeId, long untilMs)
    {
        lock (_gate)
        {
            Execute("UPDATE nodes SET lease_until = @u WHERE mount_id = @m AND node_id = @n", ("u", untilMs), ("m", mountId), ("n", nodeId));
        }
    }

    /// <summary>When the lease on the file lapses (unix ms), 0 when unknown.</summary>
    public long GetLeaseUntil(MountId mountId, NodeId nodeId)
    {
        lock (_gate)
        {
            using var cmd = Command("SELECT lease_until FROM nodes WHERE mount_id = @m AND node_id = @n", ("m", mountId), ("n", nodeId));
            return cmd.ExecuteScalar() is { } v and not DBNull ? Convert.ToInt64(v, CultureInfo.InvariantCulture) : 0;
        }
    }

    /// <summary>Records whether the node has ever been put on disk here (or found there).</summary>
    public void SetShown(MountId mountId, NodeId nodeId, bool shown)
    {
        lock (_gate)
        {
            Execute("UPDATE nodes SET shown = @s WHERE mount_id = @m AND node_id = @n", ("s", shown ? 1L : 0L), ("m", mountId), ("n", nodeId));
        }
    }

    public bool IsShown(MountId mountId, NodeId nodeId)
    {
        lock (_gate)
        {
            using var cmd = Command("SELECT shown FROM nodes WHERE mount_id = @m AND node_id = @n", ("m", mountId), ("n", nodeId));
            return cmd.ExecuteScalar() is not long shown || shown != 0;
        }
    }

    /// <summary>Nodes never put on disk here.</summary>
    public IReadOnlyList<NodeRow> ListUnshown(MountId mountId)
    {
        lock (_gate)
        {
            using var cmd = Command($"SELECT {NodeColumns} FROM nodes WHERE mount_id = @m AND shown = 0", ("m", mountId));
            return ReadNodes(cmd);
        }
    }

    /// <summary>Every node of the mount, for one-off passes over the whole tree.</summary>
    public IReadOnlyList<NodeRow> ListAll(MountId mountId)
    {
        lock (_gate)
        {
            using var cmd = Command($"SELECT {NodeColumns} FROM nodes WHERE mount_id = @m", ("m", mountId));
            return ReadNodes(cmd);
        }
    }

    /// <summary>Records that the feed said this device lost the file's lease at <paramref name="generation"/>; it never goes down.</summary>
    public void NoteLeaseLost(MountId mountId, NodeId nodeId, long generation)
    {
        lock (_gate)
        {
            Execute(
                "UPDATE nodes SET lease_lost_generation = MAX(lease_lost_generation, @g) WHERE mount_id = @m AND node_id = @n",
                ("g", generation), ("m", mountId), ("n", nodeId));
        }
    }

    /// <summary>The highest lease generation this device was told it lost on the file, 0 when none.</summary>
    public long GetLeaseLost(MountId mountId, NodeId nodeId)
    {
        lock (_gate)
        {
            using var cmd = Command("SELECT lease_lost_generation FROM nodes WHERE mount_id = @m AND node_id = @n", ("m", mountId), ("n", nodeId));
            return cmd.ExecuteScalar() is { } v and not DBNull ? Convert.ToInt64(v, CultureInfo.InvariantCulture) : 0;
        }
    }

    /// <summary>Keeps a newer version another device committed while this device's upload of the file was in flight; null clears it.</summary>
    public void SetRemoteNewer(MountId mountId, NodeId nodeId, VersionInfo? version)
    {
        lock (_gate)
        {
            Execute(
                "UPDATE nodes SET remote_newer = @v WHERE mount_id = @m AND node_id = @n",
                ("v", version is null ? null : JsonSerializer.Serialize(version, DriveJsonContext.Default.VersionInfo)), ("m", mountId), ("n", nodeId));
        }
    }

    public VersionInfo? GetRemoteNewer(MountId mountId, NodeId nodeId)
    {
        lock (_gate)
        {
            using var cmd = Command("SELECT remote_newer FROM nodes WHERE mount_id = @m AND node_id = @n", ("m", mountId), ("n", nodeId));
            return cmd.ExecuteScalar() is string json ? JsonSerializer.Deserialize(json, DriveJsonContext.Default.VersionInfo) : null;
        }
    }

    /// <summary>Remembers the generation of the lease just granted; it never goes down.</summary>
    public void SetLeaseGeneration(MountId mountId, NodeId nodeId, long generation)
    {
        lock (_gate)
        {
            Execute(
                "UPDATE nodes SET lease_generation = MAX(lease_generation, @g) WHERE mount_id = @m AND node_id = @n",
                ("g", generation), ("m", mountId), ("n", nodeId));
        }
    }

    /// <summary>The generation of the lease last granted on the file, 0 when none is known.</summary>
    public long GetLeaseGeneration(MountId mountId, NodeId nodeId)
    {
        lock (_gate)
        {
            using var cmd = Command("SELECT lease_generation FROM nodes WHERE mount_id = @m AND node_id = @n", ("m", mountId), ("n", nodeId));
            return cmd.ExecuteScalar() is { } v and not DBNull ? Convert.ToInt64(v, CultureInfo.InvariantCulture) : 0;
        }
    }

    /// <summary>Hot files whose lease lapses before <paramref name="beforeMs"/>, soonest first.</summary>
    public IReadOnlyList<NodeRow> ListHotFilesLeaseDueBefore(MountId mountId, long beforeMs, int limit)
    {
        lock (_gate)
        {
            using var cmd = Command(
                $"SELECT {NodeColumns} FROM nodes WHERE mount_id = @m AND kind = 0 AND state = 2 AND lease_until < @t ORDER BY lease_until LIMIT @l",
                ("m", mountId), ("t", beforeMs), ("l", (long)limit));
            return ReadNodes(cmd);
        }
    }

    public void Touch(MountId mountId, NodeId nodeId, long ms)
    {
        lock (_gate)
        {
            Execute("UPDATE nodes SET last_access = @t WHERE mount_id = @m AND node_id = @n", ("t", ms), ("m", mountId), ("n", nodeId));
        }
    }

    public void SetRemoteCreated(MountId mountId, NodeId nodeId)
    {
        lock (_gate)
        {
            Execute("UPDATE nodes SET remote_created = 1 WHERE mount_id = @m AND node_id = @n", ("m", mountId), ("n", nodeId));
        }
    }

    public void SetParentAndName(MountId mountId, NodeId nodeId, NodeId parentId, string name)
    {
        lock (_gate)
        {
            Execute(
                "UPDATE nodes SET parent_id = @p, name = @name, name_key = @nk, name_form = @nf WHERE mount_id = @m AND node_id = @n",
                ("p", parentId), ("name", name), ("nk", KeyOf(mountId, name)), ("nf", NameForms.Composed(name)), ("m", mountId), ("n", nodeId));
        }
    }

    public void SetEpoch(MountId mountId, NodeId nodeId, long epoch)
    {
        lock (_gate)
        {
            Execute("UPDATE nodes SET epoch = @e WHERE mount_id = @m AND node_id = @n", ("e", epoch), ("m", mountId), ("n", nodeId));
        }
    }

    /// <summary>Rows the server has that a re-list at <paramref name="epoch"/> did not see.</summary>
    public IReadOnlyList<NodeRow> ListUnseen(MountId mountId, long epoch)
    {
        lock (_gate)
        {
            using var cmd = Command(
                $"SELECT {NodeColumns} FROM nodes WHERE mount_id = @m AND epoch <> @e AND remote_created = 1 AND parent_id IS NOT NULL",
                ("m", mountId), ("e", epoch));
            return ReadNodes(cmd);
        }
    }

    public IReadOnlyList<NodeRow> ListByState(MountId mountId, NodeState state)
    {
        lock (_gate)
        {
            using var cmd = Command(
                $"SELECT {NodeColumns} FROM nodes WHERE mount_id = @m AND state = @s", ("m", mountId), ("s", (long)state));
            return ReadNodes(cmd);
        }
    }

    public bool HasColdCandidates(MountId mountId, long cutoffMs)
    {
        lock (_gate)
        {
            using var cmd = Command("SELECT EXISTS (SELECT 1 FROM nodes WHERE mount_id = @m AND kind = 0 AND state = 2 AND last_access < @t)",
                ("m", mountId), ("t", cutoffMs));
            return cmd.ExecuteScalar() is long exists && exists != 0;
        }
    }

    public (IReadOnlyList<NodeRow> Nodes, HashSet<NodeId> Pending) RetentionInventory(MountId mountId)
    {
        lock (_gate)
        {
            using var nodes = Command($"SELECT {NodeColumns} FROM nodes WHERE mount_id = @m", ("m", mountId));
            var rows = ReadNodes(nodes);
            using var transfers = Command(
                "SELECT DISTINCT node_id FROM transfers WHERE mount_id = @m AND (kind <> @download OR state <> @failed)",
                ("m", mountId), ("download", (long)TransferKind.Download), ("failed", (long)TransferState.Failed));
            using var reader = transfers.ExecuteReader();
            var pending = new HashSet<NodeId>();
            while (reader.Read())
            {
                pending.Add(NodeId.From(Guid.Parse(reader.GetString(0))));
            }

            return (rows, pending);
        }
    }

    public void FillMissingLocalSize(MountId mountId, NodeId nodeId, long size)
    {
        lock (_gate)
        {
            Execute("UPDATE nodes SET local_size = @size WHERE mount_id = @m AND node_id = @n AND local_size IS NULL",
                ("size", size), ("m", mountId), ("n", nodeId));
        }
    }

    public void ObserveLocalSize(MountId mountId, NodeId nodeId, long size)
    {
        lock (_gate)
        {
            Execute("UPDATE nodes SET local_size = @size WHERE mount_id = @m AND node_id = @n AND local_size IS NOT @size",
                ("size", size), ("m", mountId), ("n", nodeId));
        }
    }

    public IReadOnlyDictionary<NodeState, (long Count, long? Bytes)> FileTotals(MountId mountId)
    {
        lock (_gate)
        {
            using var cmd = Command(
                """
                SELECT state, COUNT(*),
                    CASE WHEN state IN (@dirty, @uploading) THEN
                        CASE WHEN COUNT(local_size) = COUNT(*) THEN SUM(local_size) END
                    ELSE SUM(size) END
                FROM nodes WHERE mount_id = @m AND kind = 0 GROUP BY state
                """, ("m", mountId), ("dirty", (long)NodeState.Dirty), ("uploading", (long)NodeState.Uploading));
            using var reader = cmd.ExecuteReader();
            var counts = new Dictionary<NodeState, (long Count, long? Bytes)>();
            while (reader.Read())
            {
                counts[(NodeState)reader.GetInt64(0)] = (reader.GetInt64(1), reader.IsDBNull(2) ? null : reader.GetInt64(2));
            }

            return counts;
        }
    }

    /// <summary>The node and everything under it, deepest first, so a caller can remove children before parents.</summary>
    public IReadOnlyList<NodeRow> GetSubtree(MountId mountId, NodeId nodeId)
    {
        lock (_gate)
        {
            using var cmd = Command(
                $"""
                WITH RECURSIVE tree(mount_id, node_id, depth) AS (
                    SELECT mount_id, node_id, 0 FROM nodes WHERE mount_id = @m AND node_id = @n
                    UNION ALL
                    SELECT c.mount_id, c.node_id, tree.depth + 1
                    FROM nodes c JOIN tree ON c.mount_id = tree.mount_id AND c.parent_id = tree.node_id
                )
                SELECT {string.Join(", ", NodeColumns.Split(", ").Select(c => "n." + c))}
                FROM nodes n JOIN tree ON n.mount_id = tree.mount_id AND n.node_id = tree.node_id
                ORDER BY tree.depth DESC
                """,
                ("m", mountId), ("n", nodeId));
            return ReadNodes(cmd);
        }
    }

    /// <summary>Deletes the given nodes with their chunk lists and queued transfers.</summary>
    public void DeleteNodes(MountId mountId, IEnumerable<NodeId> nodeIds)
    {
        InTransaction(() =>
        {
            foreach (var id in nodeIds)
            {
                Execute("DELETE FROM nodes WHERE mount_id = @m AND node_id = @n", ("m", mountId), ("n", id));
                Execute("DELETE FROM node_chunks WHERE mount_id = @m AND node_id = @n", ("m", mountId), ("n", id));
                Execute("DELETE FROM transfers WHERE mount_id = @m AND node_id = @n AND state <> 1", ("m", mountId), ("n", id));
            }
        });
    }

    // ---- local chunk lists ----

    public IReadOnlyList<ChunkRef> GetChunks(MountId mountId, NodeId nodeId)
    {
        lock (_gate)
        {
            using var cmd = Command(
                "SELECT hash, size FROM node_chunks WHERE mount_id = @m AND node_id = @n ORDER BY ordinal", ("m", mountId), ("n", nodeId));
            using var reader = cmd.ExecuteReader();
            var chunks = new List<ChunkRef>();
            while (reader.Read())
            {
                chunks.Add(new ChunkRef(ContentHash.FromHex(reader.GetString(0)), (int)reader.GetInt64(1)));
            }

            return chunks;
        }
    }

    public void ReplaceChunks(MountId mountId, NodeId nodeId, IReadOnlyList<ChunkRef> chunks)
    {
        InTransaction(() =>
        {
            Execute("DELETE FROM node_chunks WHERE mount_id = @m AND node_id = @n", ("m", mountId), ("n", nodeId));
            using var cmd = _db.CreateCommand();
            cmd.CommandText = "INSERT INTO node_chunks (mount_id, node_id, ordinal, hash, size) VALUES (@m, @n, @o, @h, @s)";
            var pm = cmd.Parameters.Add("@m", SqliteType.Text);
            var pn = cmd.Parameters.Add("@n", SqliteType.Text);
            var po = cmd.Parameters.Add("@o", SqliteType.Integer);
            var ph = cmd.Parameters.Add("@h", SqliteType.Text);
            var ps = cmd.Parameters.Add("@s", SqliteType.Integer);
            pm.Value = mountId.ToString();
            pn.Value = nodeId.ToString();
            for (var i = 0; i < chunks.Count; i++)
            {
                po.Value = (long)i;
                ph.Value = chunks[i].Hash.Hex;
                ps.Value = (long)chunks[i].Size;
                cmd.ExecuteNonQuery();
            }
        });
    }

    // ---- transfers ----

    /// <summary>
    /// Queues a transfer. For uploads, downloads and folder creation there is at most one per node: queueing again
    /// resets a failed one, bumps the generation of a running one (so it runs once more when it finishes) and keeps
    /// the earlier of the two due times.
    /// </summary>
    public void Enqueue(MountId mountId, TransferKind kind, NodeId nodeId, int priority, long notBeforeMs, string? payload = null, string? evidence = null)
    {
        lock (_gate)
        {
            Execute(
                """
                INSERT INTO transfers (mount_id, kind, node_id, state, priority, attempts, not_before, payload, error, generation, evidence)
                VALUES (@m, @k, @n, 0, @p, 0, @nb, @pl, NULL, 0, @ev)
                ON CONFLICT(mount_id, node_id, kind) WHERE kind IN (0, 1, 2) DO UPDATE SET
                    state = CASE WHEN state = 1 THEN 1 ELSE 0 END,
                    attempts = CASE WHEN state = 2 THEN 0 ELSE attempts END,
                    error = CASE WHEN state = 2 THEN NULL ELSE error END,
                    priority = MAX(priority, @p),
                    not_before = CASE WHEN state = 2 THEN @nb WHEN error IS NOT NULL THEN not_before ELSE MIN(not_before, @nb) END,
                    payload = COALESCE(@pl, payload),
                    generation = generation + 1
                """,
                ("m", mountId), ("k", (long)kind), ("n", nodeId), ("p", (long)priority), ("nb", notBeforeMs), ("pl", payload), ("ev", evidence));
        }
    }

    /// <summary>Claims up to <paramref name="max"/> due transfers, skipping nodes in <paramref name="busy"/>.</summary>
    public IReadOnlyList<TransferRow> Claim(MountId mountId, long nowMs, int max, ISet<NodeId> busy)
    {
        return InTransaction(() =>
        {
            using var cmd = Command(
                $"""
                SELECT {TransferColumns} FROM transfers
                WHERE mount_id = @m AND state = 0 AND not_before <= @now
                ORDER BY priority DESC, id
                LIMIT @l
                """,
                ("m", mountId), ("now", nowMs), ("l", (long)(max + busy.Count)));
            var candidates = new List<TransferRow>();
            using (var reader = cmd.ExecuteReader())
            {
                while (reader.Read())
                {
                    candidates.Add(ReadTransfer(reader));
                }
            }

            var claimed = new List<TransferRow>();
            var seen = new HashSet<NodeId>();
            foreach (var candidate in candidates)
            {
                if (claimed.Count >= max)
                {
                    break;
                }

                if (busy.Contains(candidate.NodeId) || !seen.Add(candidate.NodeId))
                {
                    continue;
                }

                Execute("UPDATE transfers SET state = 1 WHERE id = @i", ("i", candidate.Id));
                claimed.Add(candidate with { State = TransferState.Running });
            }

            return (IReadOnlyList<TransferRow>)claimed;
        });
    }

    /// <summary>Finishes a transfer. When it was queued again while running it goes back to the queue instead.</summary>
    public void Complete(TransferRow transfer)
    {
        lock (_gate)
        {
            Execute(
                """
                DELETE FROM transfers WHERE id = @i AND generation = @g;
                UPDATE transfers SET state = 0, attempts = 0, error = NULL WHERE id = @i AND state = 1;
                """,
                ("i", transfer.Id), ("g", transfer.Generation));
        }
    }

    /// <summary>Releases a claim without changing its retry schedule, generation or upload journal.</summary>
    internal void RequeueRunning(long id)
    {
        lock (_gate)
        {
            Execute("UPDATE transfers SET state = 0 WHERE id = @i AND state = 1", ("i", id));
        }
    }

    /// <summary>Finds claimed IDs that have since been removed from the queue.</summary>
    internal IReadOnlyList<long> MissingTransfers(IReadOnlyList<long> ids)
    {
        const int batchSize = 500;
        var missing = ids.ToHashSet();
        lock (_gate)
        {
            foreach (var batch in ids.Chunk(batchSize))
            {
                var parameters = batch.Select((id, index) => ($"id{index}", (object?)id)).ToArray();
                var placeholders = string.Join(", ", parameters.Select(parameter => "@" + parameter.Item1));
                using var command = Command($"SELECT id FROM transfers WHERE id IN ({placeholders})", parameters);
                using var reader = command.ExecuteReader();
                while (reader.Read())
                {
                    missing.Remove(reader.GetInt64(0));
                }
            }
        }

        return missing.ToArray();
    }

    /// <summary>Puts a transfer back in the queue to run again at <paramref name="notBeforeMs"/>.</summary>
    public void Retry(TransferRow transfer, long notBeforeMs, bool countAttempt, string? error)
    {
        lock (_gate)
        {
            Execute(
                "UPDATE transfers SET state = 0, not_before = @nb, attempts = attempts + @a, error = @e WHERE id = @i",
                ("nb", notBeforeMs), ("a", countAttempt ? 1L : 0L), ("e", error), ("i", transfer.Id));
        }
    }

    /// <summary>
    /// Moves a transfer to the failed list. Its due time becomes the moment it failed (<paramref name="failedAtMs"/>),
    /// which nothing schedules by while it is failed: it tells a later look at the file whether it changed since.
    /// </summary>
    public void Fail(TransferRow transfer, string error, long failedAtMs, string? contentGeneration)
    {
        lock (_gate)
        {
            Execute(
                "UPDATE transfers SET state = 2, attempts = attempts + 1, error = @e, not_before = @f, failed_generation = @g WHERE id = @i",
                ("e", error), ("f", failedAtMs), ("g", contentGeneration), ("i", transfer.Id));
        }
    }

    public void SetPayload(long transferId, string? payload)
    {
        lock (_gate)
        {
            Execute("UPDATE transfers SET payload = @p WHERE id = @i", ("p", payload), ("i", transferId));
        }
    }

    public string? GetPayload(long transferId)
    {
        lock (_gate)
        {
            using var cmd = Command("SELECT payload FROM transfers WHERE id = @i", ("i", transferId));
            return cmd.ExecuteScalar() as string;
        }
    }

    /// <summary>
    /// Puts back what a previous run left in flight. Running transfers are queued again. A file left hydrating is a
    /// placeholder again: no download survives a restart, and a hydrate that finished on disk is recognised later by its
    /// content. A file left uploading stays uploading while its upload transfer is queued, because that transfer
    /// resumes the same session and learns from the server whether it already committed; with no upload queued it is
    /// dirty, so the next look at it queues one.
    /// </summary>
    public void RecoverAfterRestart(MountId mountId)
    {
        InTransaction(() =>
        {
            Execute("UPDATE transfers SET state = 0 WHERE mount_id = @m AND state = 1", ("m", mountId));
            Execute("UPDATE nodes SET state = 0 WHERE mount_id = @m AND state = 1", ("m", mountId));
            Execute(
                """
                UPDATE nodes SET state = 3
                WHERE mount_id = @m AND state = 4 AND NOT EXISTS (
                    SELECT 1 FROM transfers t
                    WHERE t.mount_id = nodes.mount_id AND t.node_id = nodes.node_id AND t.kind = 0 AND t.state <> 2)
                """,
                ("m", mountId));
        });
    }

    /// <summary>How many nodes the mount has, its root included.</summary>
    public long CountNodes(MountId mountId)
    {
        lock (_gate)
        {
            using var cmd = Command("SELECT COUNT(*) FROM nodes WHERE mount_id = @m", ("m", mountId));
            return Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
        }
    }

    public void DeleteQueuedTransfers(MountId mountId, NodeId nodeId, TransferKind kind)
    {
        lock (_gate)
        {
            Execute(
                "DELETE FROM transfers WHERE mount_id = @m AND node_id = @n AND kind = @k AND state <> 1",
                ("m", mountId), ("n", nodeId), ("k", (long)kind));
        }
    }

    /// <summary>Deletes a node's transfers of one kind whatever their state, running ones included.</summary>
    public void DeleteTransfers(MountId mountId, NodeId nodeId, TransferKind kind)
    {
        lock (_gate)
        {
            Execute(
                "DELETE FROM transfers WHERE mount_id = @m AND node_id = @n AND kind = @k",
                ("m", mountId), ("n", nodeId), ("k", (long)kind));
        }
    }

    /// <summary>Whether a transfer is still on the queue (waiting, running or failed).</summary>
    public bool TransferExists(long transferId)
    {
        lock (_gate)
        {
            using var cmd = Command("SELECT COUNT(*) FROM transfers WHERE id = @i", ("i", transferId));
            return Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture) > 0;
        }
    }

    /// <summary>Deletes and renames still waiting or running, other than <paramref name="exceptTransferId"/>.</summary>
    public long CountPendingTreeOps(MountId mountId, long exceptTransferId)
    {
        lock (_gate)
        {
            using var cmd = Command(
                "SELECT COUNT(*) FROM transfers WHERE mount_id = @m AND kind IN (3, 4) AND state IN (0, 1) AND id <> @i",
                ("m", mountId), ("i", exceptTransferId));
            return Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
        }
    }

    /// <summary>Deletes and renames still waiting or running that free the name <paramref name="freedKey"/>, other than <paramref name="exceptTransferId"/>.</summary>
    public long CountPendingTreeOpsFreeing(MountId mountId, string freedKey, long exceptTransferId)
    {
        lock (_gate)
        {
            using var cmd = Command(
                "SELECT COUNT(*) FROM transfers WHERE mount_id = @m AND kind IN (3, 4) AND state IN (0, 1) AND id <> @i AND payload = @k",
                ("m", mountId), ("i", exceptTransferId), ("k", freedKey));
            return Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
        }
    }

    public long CountTransfers(MountId mountId, TransferState state)
    {
        lock (_gate)
        {
            using var cmd = Command(
                "SELECT COUNT(*) FROM transfers WHERE mount_id = @m AND state = @s", ("m", mountId), ("s", (long)state));
            return Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
        }
    }

    public IReadOnlyList<TransferRow> ListTransfers(MountId mountId, TransferState state, int limit)
    {
        lock (_gate)
        {
            using var cmd = Command(
                $"SELECT {TransferColumns} FROM transfers WHERE mount_id = @m AND state = @s ORDER BY id LIMIT @l",
                ("m", mountId), ("s", (long)state), ("l", (long)limit));
            using var reader = cmd.ExecuteReader();
            var rows = new List<TransferRow>();
            while (reader.Read())
            {
                rows.Add(ReadTransfer(reader));
            }

            return rows;
        }
    }

    public IReadOnlyList<TransferRow> ListTransfersForNode(MountId mountId, NodeId nodeId)
    {
        lock (_gate)
        {
            using var cmd = Command(
                $"SELECT {TransferColumns} FROM transfers WHERE mount_id = @m AND node_id = @n ORDER BY id", ("m", mountId), ("n", nodeId));
            using var reader = cmd.ExecuteReader();
            var rows = new List<TransferRow>();
            while (reader.Read())
            {
                rows.Add(ReadTransfer(reader));
            }

            return rows;
        }
    }

    /// <summary>Re-queues every failed transfer of the mount, for an explicit retry.</summary>
    public int RequeueFailed(MountId mountId, long notBeforeMs)
    {
        lock (_gate)
        {
            using var cmd = Command(
                "UPDATE transfers SET state = 0, attempts = 0, error = NULL, not_before = @nb WHERE mount_id = @m AND state = 2",
                ("nb", notBeforeMs), ("m", mountId));
            return cmd.ExecuteNonQuery();
        }
    }

    /// <summary>The earliest time a queued transfer becomes due, or null when none is queued.</summary>
    public long? NextDue(MountId mountId)
    {
        lock (_gate)
        {
            using var cmd = Command("SELECT MIN(not_before) FROM transfers WHERE mount_id = @m AND state = 0", ("m", mountId));
            var value = cmd.ExecuteScalar();
            return value is null or DBNull ? null : Convert.ToInt64(value, CultureInfo.InvariantCulture);
        }
    }

    // ---- plumbing ----

    private List<NodeRow> ReadNodes(SqliteCommand cmd)
    {
        using var reader = cmd.ExecuteReader();
        var rows = new List<NodeRow>();
        while (reader.Read())
        {
            rows.Add(ReadNode(reader));
        }

        return rows;
    }

    private static NodeRow ReadNode(SqliteDataReader r) => new(
        MountId.Parse(r.GetString(0), null),
        NodeId.Parse(r.GetString(1), null),
        r.IsDBNull(2) ? null : NodeId.Parse(r.GetString(2), null),
        r.GetString(3),
        (NodeKind)r.GetInt64(4),
        r.IsDBNull(5) ? null : VersionId.Parse(r.GetString(5), null),
        r.GetInt64(6),
        r.IsDBNull(7) ? default : ContentHash.FromHex(r.GetString(7)),
        r.GetInt64(8),
        (NodeState)r.GetInt64(9),
        r.GetInt64(10) != 0,
        r.GetInt64(11),
        r.GetInt64(12),
        r.IsDBNull(13) ? null : r.GetString(13));

    private static TransferRow ReadTransfer(SqliteDataReader r) => new(
        r.GetInt64(0),
        MountId.Parse(r.GetString(1), null),
        (TransferKind)r.GetInt64(2),
        NodeId.Parse(r.GetString(3), null),
        (TransferState)r.GetInt64(4),
        (int)r.GetInt64(5),
        (int)r.GetInt64(6),
        r.GetInt64(7),
        r.IsDBNull(8) ? null : r.GetString(8),
        r.IsDBNull(9) ? null : r.GetString(9),
        r.GetInt64(10),
        r.IsDBNull(11) ? null : r.GetString(11),
        r.IsDBNull(12) ? null : r.GetString(12));

    private static AttachmentRow ReadAttachment(SqliteDataReader r) => new(
        MountId.Parse(r.GetString(0), null),
        r.GetString(1),
        r.GetString(2),
        NodeId.Parse(r.GetString(3), null),
        r.GetInt64(4),
        r.GetInt64(5) != 0,
        JsonSerializer.Deserialize(r.GetString(6), SyncJsonContext.Default.RuleSet) ?? RuleSet.Defaults,
        r.GetInt64(7));

    private SqliteCommand Command(string sql, params (string Name, object? Value)[] args)
    {
        var cmd = _db.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (name, value) in args)
        {
            cmd.Parameters.AddWithValue("@" + name, ToDb(value));
        }

        return cmd;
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

    /// <summary>Test seam for failing a write on this connection, without filling the host disk.</summary>
    internal Action<string>? BeforeWrite { get; set; }

    private void Execute(string sql, params (string Name, object? Value)[] args)
    {
        if (BeforeWrite is { } beforeWrite
            && sql is not ("BEGIN IMMEDIATE" or "ROLLBACK")
            && !sql.StartsWith("PRAGMA ", StringComparison.Ordinal))
        {
            beforeWrite(sql);
        }

        using var cmd = Command(sql, args);
        cmd.ExecuteNonQuery();
    }

    private long ScalarLong(string sql)
    {
        using var cmd = Command(sql);
        return Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    private static object ToDb(object? value) => value switch
    {
        null => DBNull.Value,
        MountId id => id.ToString(),
        NodeId id => id.ToString(),
        VersionId id => id.ToString(),
        ContentHash hash => hash.HasValue ? hash.Hex : DBNull.Value,
        bool flag => flag ? 1L : 0L,
        int number => (long)number,
        _ => value,
    };
}
