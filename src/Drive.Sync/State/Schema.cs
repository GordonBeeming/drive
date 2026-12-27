namespace Drive.Sync.State;

/// <summary>
/// The state database schema as an ordered list of forward migrations. A migration is only ever appended;
/// the database version is the number of migrations applied. Opening a database written by a newer build fails
/// instead of guessing.
/// </summary>
internal static class Schema
{
    /// <summary>The index in <see cref="Migrations"/> of the migration that adds the composed name column, which needs its rows filled in.</summary>
    public const int NameFormMigration = 7;

    public static IReadOnlyList<string> Migrations { get; } =
    [
        // 1: initial schema.
        """
        CREATE TABLE meta (
            key   TEXT NOT NULL PRIMARY KEY,
            value TEXT NOT NULL
        );

        CREATE TABLE attachments (
            mount_id     TEXT NOT NULL PRIMARY KEY,
            mount_name   TEXT NOT NULL,
            local_path   TEXT NOT NULL,
            root_node_id TEXT NOT NULL,
            cursor       INTEGER NOT NULL DEFAULT 0,
            bootstrapped INTEGER NOT NULL DEFAULT 0,
            rules_json   TEXT NOT NULL,
            epoch        INTEGER NOT NULL DEFAULT 0
        );

        CREATE TABLE nodes (
            mount_id       TEXT NOT NULL,
            node_id        TEXT NOT NULL,
            parent_id      TEXT NULL,
            name           TEXT NOT NULL,
            kind           INTEGER NOT NULL,
            version_id     TEXT NULL,
            version_number INTEGER NOT NULL DEFAULT 0,
            hash           TEXT NULL,
            size           INTEGER NOT NULL DEFAULT 0,
            state          INTEGER NOT NULL,
            remote_created INTEGER NOT NULL DEFAULT 1,
            last_access    INTEGER NOT NULL DEFAULT 0,
            epoch          INTEGER NOT NULL DEFAULT 0,
            aux            TEXT NULL,
            PRIMARY KEY (mount_id, node_id)
        ) WITHOUT ROWID;

        CREATE UNIQUE INDEX ix_nodes_parent_name ON nodes (mount_id, parent_id, name);
        CREATE INDEX ix_nodes_state ON nodes (mount_id, state);

        CREATE TABLE node_chunks (
            mount_id TEXT NOT NULL,
            node_id  TEXT NOT NULL,
            ordinal  INTEGER NOT NULL,
            hash     TEXT NOT NULL,
            size     INTEGER NOT NULL,
            PRIMARY KEY (mount_id, node_id, ordinal)
        ) WITHOUT ROWID;

        CREATE TABLE transfers (
            id          INTEGER PRIMARY KEY AUTOINCREMENT,
            mount_id    TEXT NOT NULL,
            kind        INTEGER NOT NULL,
            node_id     TEXT NOT NULL,
            state       INTEGER NOT NULL,
            priority    INTEGER NOT NULL DEFAULT 0,
            attempts    INTEGER NOT NULL DEFAULT 0,
            not_before  INTEGER NOT NULL DEFAULT 0,
            payload     TEXT NULL,
            error       TEXT NULL,
            generation  INTEGER NOT NULL DEFAULT 0
        );

        CREATE UNIQUE INDEX ux_transfers_node_kind ON transfers (mount_id, node_id, kind) WHERE kind IN (0, 1, 2);
        CREATE INDEX ix_transfers_due ON transfers (state, not_before, priority);
        CREATE INDEX ix_transfers_node ON transfers (mount_id, node_id);
        """,

        // 2: when each hot file's lease lapses, so it can be renewed before then.
        """
        ALTER TABLE nodes ADD COLUMN lease_until INTEGER NOT NULL DEFAULT 0;
        CREATE INDEX ix_nodes_lease ON nodes (mount_id, state, lease_until);
        """,

        // 3: the key under which a name counts as the same file on this machine, so a clash is an index lookup.
        """
        ALTER TABLE nodes ADD COLUMN name_key TEXT NOT NULL DEFAULT '';
        CREATE INDEX ix_nodes_name_key ON nodes (mount_id, parent_id, name_key);
        """,

        // 4: the generation of the lease this device was last granted on the file, so a revocation of an older grant
        // is not taken for the loss of the current one.
        """
        ALTER TABLE nodes ADD COLUMN lease_generation INTEGER NOT NULL DEFAULT 0;
        """,

        // 5: what the feed said while an upload of the file was in flight, kept apart from the row's own state so the
        // upload's completion cannot overwrite it: the highest lease generation this device was told it lost, and a
        // newer version another device committed. And the content generation a transfer failed with, so another
        // look at the same content does not queue it again.
        """
        ALTER TABLE nodes ADD COLUMN lease_lost_generation INTEGER NOT NULL DEFAULT 0;
        ALTER TABLE nodes ADD COLUMN remote_newer TEXT NULL;
        ALTER TABLE transfers ADD COLUMN failed_generation TEXT NULL;
        """,

        // 6: what a queued delete saw (its version, or the nodes beneath a folder), so the server deletes that and no more.
        """
        ALTER TABLE transfers ADD COLUMN evidence TEXT NULL;
        """,

        // 7: whether a node was ever shown locally. One the engine never put on disk (it was ignored, or arrived inside
        // an ignored folder) is not missing when its path is empty, and is shown once it is no longer ignored.
        """
        ALTER TABLE nodes ADD COLUMN shown INTEGER NOT NULL DEFAULT 1;
        """,

        // 8: each name in its composed spelling beside the stored one, so a name is found by either spelling, and by any
        // mix of the two, with an index lookup. Existing rows are filled in as the migration is applied (see StateStore.Migrate).
        """
        ALTER TABLE nodes ADD COLUMN name_form TEXT NOT NULL DEFAULT '';
        CREATE INDEX ix_nodes_name_form ON nodes (mount_id, parent_id, name_form);
        """,
        // 9: pending edits can differ in length from the server version. A scan fills older pending rows.
        """
        ALTER TABLE nodes ADD COLUMN local_size INTEGER NULL;
        """,
    ];
}
