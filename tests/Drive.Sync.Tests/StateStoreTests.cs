using Drive.Contracts;
using Drive.Contracts.Nodes;
using Drive.Sync.Rules;
using Drive.Sync.State;
using Microsoft.Data.Sqlite;

namespace Drive.Sync.Tests;

public sealed class StateStoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ss" + Guid.NewGuid().ToString("N")[..8]);

    public StateStoreTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private string DbPath => Path.Combine(_dir, "state.db");

    [Fact]
    public void Missing_transfer_lookup_keeps_rows_in_every_state_and_chunks_large_requests()
    {
        using var store = StateStore.Open(DbPath);
        var mount = MountId.New();
        store.Enqueue(mount, TransferKind.Upload, NodeId.New(), 0, 0);
        var running = Assert.Single(store.Claim(mount, 1, 10, new HashSet<NodeId>()));
        var missing = Enumerable.Range(1, 1001).Select(index => running.Id + index).ToArray();
        var ids = missing.Append(running.Id).ToArray();

        Assert.Equal(missing, store.MissingTransfers(ids).Order());
        store.RequeueRunning(running.Id);
        Assert.Empty(store.MissingTransfers([running.Id]));
        var queued = Assert.Single(store.Claim(mount, 1, 10, new HashSet<NodeId>()));
        store.Fail(queued, "terminal", 10, null);
        Assert.Empty(store.MissingTransfers([running.Id]));
    }

    [Fact]
    public void Sqlite_full_rolls_back_the_outer_transaction_and_preserves_the_original_error()
    {
        using var store = StateStore.Open(DbPath);
        var pageCount = store.GetPageCount();
        Assert.Equal(pageCount, store.SetMaxPageCount(pageCount));

        var error = Assert.Throws<SqliteException>(() => store.InTransaction(() =>
        {
            store.SetMeta("first", "would be rolled back");
            try
            {
                store.InTransaction(() => store.SetMeta("large", new string('x', 1_000_000)));
            }
            catch (SqliteException)
            {
                // The outer helper has not issued a rollback yet. SQLite already removed the earlier write.
                Assert.Null(store.GetMeta("first"));
                throw;
            }
        }));

        Assert.Equal(13, error.SqliteErrorCode);
        Assert.Empty(error.Data);
        Assert.Null(store.GetMeta("first"));
        Assert.Null(store.GetMeta("large"));

        Assert.Equal(pageCount + 1000, store.SetMaxPageCount(pageCount + 1000));
        store.InTransaction(() => store.SetMeta("large", new string('x', 1_000_000)));
        Assert.Equal(1_000_000, store.GetMeta("large")?.Length);
    }

    [Fact]
    public void Requeuing_one_claim_preserves_its_latest_generation_and_leaves_other_claims_alone()
    {
        using var store = StateStore.Open(DbPath);
        var mount = MountId.New();
        var upload = NodeId.New();
        var other = NodeId.New();
        var terminal = NodeId.New();
        store.Enqueue(mount, TransferKind.Upload, upload, 0, 0);
        store.Enqueue(mount, TransferKind.Upload, other, 0, 0);
        store.Enqueue(mount, TransferKind.Upload, terminal, 0, 0);
        var claims = store.Claim(mount, 3, 10, new HashSet<NodeId>());
        var first = Assert.Single(claims, claim => claim.NodeId == upload);
        var failed = Assert.Single(claims, claim => claim.NodeId == terminal);

        store.SetPayload(first.Id, "upload journal");
        store.Enqueue(mount, TransferKind.Upload, upload, 0, 0);
        store.Fail(failed, "terminal", 10, null);

        store.RequeueRunning(failed.Id);
        store.RequeueRunning(first.Id);
        store.RequeueRunning(first.Id);
        var replay = Assert.Single(store.Claim(mount, 2, 10, new HashSet<NodeId>()));
        Assert.Equal(first.Id, replay.Id);
        Assert.True(replay.Generation > first.Generation);
        Assert.Equal("upload journal", replay.Payload);
        Assert.Equal(first.Attempts, replay.Attempts);

        store.Complete(replay);
        store.RequeueRunning(replay.Id);
        Assert.Empty(store.Claim(mount, 2, 10, new HashSet<NodeId>()));
    }

    [Fact]
    public void A_new_database_is_migrated_to_the_current_version_and_reopens_unchanged()
    {
        using (var store = StateStore.Open(DbPath))
        {
            Assert.Equal(StateStore.CurrentSchemaVersion, store.SchemaVersion);
            store.SetMeta("k", "v");
        }

        using var reopened = StateStore.Open(DbPath);

        Assert.Equal(StateStore.CurrentSchemaVersion, reopened.SchemaVersion);
        Assert.Equal("v", reopened.GetMeta("k"));
    }

    [Fact]
    public void A_database_from_a_newer_build_is_refused()
    {
        using (var store = StateStore.Open(DbPath))
        {
            store.SetMeta("k", "v");
        }

        using (var raw = new SqliteConnection($"Data Source={DbPath};Pooling=False"))
        {
            raw.Open();
            using var cmd = raw.CreateCommand();
            cmd.CommandText = $"PRAGMA user_version = {StateStore.CurrentSchemaVersion + 1}";
            cmd.ExecuteNonQuery();
        }

        Assert.Throws<StateSchemaTooNewException>(() => StateStore.Open(DbPath));
    }

    [Fact]
    public void A_transaction_that_throws_leaves_nothing_behind()
    {
        using var store = StateStore.Open(DbPath);
        var mount = MountId.New();

        Assert.Throws<InvalidOperationException>(() => store.InTransaction(() =>
        {
            store.UpsertAttachment(new AttachmentRow(mount, "m", "/x", NodeId.New(), 0, false, RuleSet.Defaults, 0));
            throw new InvalidOperationException("boom");
        }));

        Assert.Null(store.GetAttachment(mount));
    }

    [Fact]
    public void Queued_transfers_survive_a_restart_and_running_ones_are_queued_again()
    {
        var mount = MountId.New();
        var node = NodeId.New();
        using (var store = StateStore.Open(DbPath))
        {
            store.Enqueue(mount, TransferKind.Upload, node, 0, 0);
            var claimed = Assert.Single(store.Claim(mount, 1, 10, new HashSet<NodeId>()));
            Assert.Equal(TransferState.Running, claimed.State);
        }

        using var reopened = StateStore.Open(DbPath);
        reopened.RecoverAfterRestart(mount);

        var again = Assert.Single(reopened.Claim(mount, 1, 10, new HashSet<NodeId>()));
        Assert.Equal(node, again.NodeId);
    }

    [Fact]
    public void Queueing_a_running_transfer_again_runs_it_once_more_when_it_finishes()
    {
        using var store = StateStore.Open(DbPath);
        var mount = MountId.New();
        var node = NodeId.New();
        store.Enqueue(mount, TransferKind.Upload, node, 0, 0);
        var running = Assert.Single(store.Claim(mount, 1, 10, new HashSet<NodeId>()));

        store.Enqueue(mount, TransferKind.Upload, node, 0, 0);
        store.Complete(running);

        Assert.Single(store.Claim(mount, 1, 10, new HashSet<NodeId>()));
    }

    [Fact]
    public void Chunk_lists_round_trip_in_order()
    {
        using var store = StateStore.Open(DbPath);
        var mount = MountId.New();
        var node = NodeId.New();
        var chunks = Enumerable.Range(0, 5).Select(i => new ChunkRef(ContentHash.Compute([(byte)i]), 100 + i)).ToList();

        store.ReplaceChunks(mount, node, chunks);

        Assert.Equal(chunks, store.GetChunks(mount, node));
    }

    [Fact]
    public void A_restart_keeps_an_upload_that_will_resume_and_makes_an_orphaned_one_dirty()
    {
        using var store = StateStore.Open(DbPath);
        var mount = MountId.New();
        var root = NodeId.New();
        var resuming = NodeId.New();
        var orphaned = NodeId.New();
        var hydrating = NodeId.New();
        store.UpsertNode(new NodeRow(mount, root, null, string.Empty, NodeKind.Folder, null, 0, default, 0, NodeState.Hot, true, 0, 0, null));
        foreach (var (id, name, state) in new[] { (resuming, "a", NodeState.Uploading), (orphaned, "b", NodeState.Uploading), (hydrating, "c", NodeState.Hydrating) })
        {
            store.UpsertNode(new NodeRow(mount, id, root, name, NodeKind.File, null, 1, default, 1, state, true, 0, 0, null));
        }

        store.Enqueue(mount, TransferKind.Upload, resuming, 0, 0);
        store.Claim(mount, 0, 10, new HashSet<NodeId>());

        store.RecoverAfterRestart(mount);

        Assert.Equal(NodeState.Uploading, store.GetNode(mount, resuming)!.State);
        Assert.Equal(TransferState.Queued, store.ListTransfersForNode(mount, resuming).Single().State);
        Assert.Equal(NodeState.Dirty, store.GetNode(mount, orphaned)!.State);
        Assert.Equal(NodeState.Placeholder, store.GetNode(mount, hydrating)!.State);
    }

    [Fact]
    public void Finding_a_sibling_with_the_same_name_key_costs_a_lookup_not_a_read_of_the_whole_folder()
    {
        using var store = StateStore.Open(DbPath);
        var mount = MountId.New();
        var parent = NodeId.New();
        store.UseNameKeys(mount, name => name.ToUpperInvariant());
        store.InTransaction(() =>
        {
            for (var i = 0; i < 20_000; i++)
            {
                store.UpsertNode(new NodeRow(
                    mount, NodeId.New(), parent, $"file-{i:000000}.txt", NodeKind.File, null, 0, default, 0,
                    NodeState.Placeholder, true, 0, 0, null));
            }
        });
        for (var i = 0; i < 200; i++)
        {
            Assert.Null(store.FindByNameKey(mount, parent, $"FILE-{i:000000}.TXT", $"file-{i:000000}.txt", NodeId.New()));
        }

        // The plan is a search of the name-key index, never a scan of the folder's rows: one lookup per call, which
        // is what stops listing a folder from costing the square of its size.
        var plan = store.ExplainFindByNameKey();
        Assert.Contains("SEARCH nodes USING INDEX ix_nodes_name_key", plan, StringComparison.Ordinal);
        Assert.DoesNotContain("SCAN", plan, StringComparison.Ordinal);
    }

    [Fact]
    public void A_sibling_spelled_differently_but_with_the_same_key_is_found()
    {
        using var store = StateStore.Open(DbPath);
        var mount = MountId.New();
        var parent = NodeId.New();
        var other = NodeId.New();
        store.UseNameKeys(mount, name => name.ToUpperInvariant());
        store.UpsertNode(new NodeRow(mount, other, parent, "Readme.md", NodeKind.File, null, 0, default, 0, NodeState.Placeholder, true, 0, 0, null));

        Assert.Equal(other, store.FindByNameKey(mount, parent, "README.MD", "README.md", NodeId.New())?.NodeId);
        Assert.Null(store.FindByNameKey(mount, parent, "README.MD", "Readme.md", NodeId.New()));
    }

    [Fact]
    public void Rows_written_before_name_keys_existed_get_one_when_the_mount_starts()
    {
        var mount = MountId.New();
        var parent = NodeId.New();
        using (var store = StateStore.Open(DbPath))
        {
            store.UpsertNode(new NodeRow(mount, NodeId.New(), parent, "Old.txt", NodeKind.File, null, 0, default, 0, NodeState.Placeholder, true, 0, 0, null));
        }

        using (var raw = new SqliteConnection($"Data Source={DbPath};Pooling=False"))
        {
            raw.Open();
            using var cmd = raw.CreateCommand();
            cmd.CommandText = "UPDATE nodes SET name_key = ''";
            cmd.ExecuteNonQuery();
        }

        using var reopened = StateStore.Open(DbPath);
        reopened.UseNameKeys(mount, name => name.ToUpperInvariant());
        reopened.BackfillNameKeys(mount);

        Assert.NotNull(reopened.FindByNameKey(mount, parent, "OLD.TXT", "other.txt", NodeId.New()));
    }

    private const string ComposedName = "caf\u00E9.txt";
    private const string DecomposedName = "cafe\u0301.txt";

    [Fact]
    public void Late_upload_preparation_only_fills_missing_lengths()
    {
        using var store = StateStore.Open(DbPath);
        var (mount, root) = SeedRoot(store);
        var id = NodeId.New();
        store.UpsertNode(new NodeRow(mount, id, root, "edit", NodeKind.File, null, 0, default, 0, NodeState.Dirty, false, 0, 0, null));
        store.FillMissingLocalSize(mount, id, 10);
        Assert.Equal(10, store.FileTotals(mount)[NodeState.Dirty].Bytes);
        store.ObserveLocalSize(mount, id, 20);
        store.FillMissingLocalSize(mount, id, 10);
        store.SetState(mount, id, NodeState.Uploading);
        Assert.Equal(20, store.FileTotals(mount)[NodeState.Uploading].Bytes);
    }

    private static (MountId Mount, NodeId Root) SeedRoot(StateStore store)
    {
        var mount = MountId.New();
        var root = NodeId.New();
        store.UpsertNode(new NodeRow(mount, root, null, string.Empty, NodeKind.Folder, null, 0, default, 0, NodeState.Hot, true, 0, 0, null));
        return (mount, root);
    }

    [Fact]
    public void A_child_stored_decomposed_is_found_by_its_composed_name_and_by_path()
    {
        using var store = StateStore.Open(DbPath);
        var (mount, root) = SeedRoot(store);
        var id = NodeId.New();
        store.UpsertNode(new NodeRow(mount, id, root, DecomposedName, NodeKind.File, null, 1, default, 1, NodeState.Placeholder, true, 0, 0, null));

        Assert.Equal(id, store.FindChild(mount, root, ComposedName)?.NodeId);
        Assert.Equal(id, store.FindByPath(mount, root, ComposedName)?.NodeId);
    }

    [Fact]
    public void A_child_stored_composed_is_found_by_its_decomposed_name()
    {
        using var store = StateStore.Open(DbPath);
        var (mount, root) = SeedRoot(store);
        var id = NodeId.New();
        store.UpsertNode(new NodeRow(mount, id, root, ComposedName, NodeKind.File, null, 1, default, 1, NodeState.Placeholder, true, 0, 0, null));

        Assert.Equal(id, store.FindChild(mount, root, DecomposedName)?.NodeId);
    }

    [Fact]
    public void A_name_that_differs_only_in_case_is_still_another_name()
    {
        using var store = StateStore.Open(DbPath);
        var (mount, root) = SeedRoot(store);
        store.UpsertNode(new NodeRow(mount, NodeId.New(), root, ComposedName, NodeKind.File, null, 1, default, 1, NodeState.Placeholder, true, 0, 0, null));

        Assert.Null(store.FindChild(mount, root, "CAF\u00C9.txt"));
    }

    [Fact]
    public void When_both_spellings_are_stored_each_is_found_as_itself()
    {
        using var store = StateStore.Open(DbPath);
        var (mount, root) = SeedRoot(store);
        var composed = NodeId.New();
        var decomposed = NodeId.New();
        store.UpsertNode(new NodeRow(mount, composed, root, ComposedName, NodeKind.File, null, 1, default, 1, NodeState.Placeholder, true, 0, 0, null));
        store.UpsertNode(new NodeRow(mount, decomposed, root, DecomposedName, NodeKind.File, null, 1, default, 1, NodeState.Placeholder, true, 0, 0, null));

        Assert.Equal(composed, store.FindChild(mount, root, ComposedName)?.NodeId);
        Assert.Equal(decomposed, store.FindChild(mount, root, DecomposedName)?.NodeId);
    }

    private const string MixedName = "caf\u00E9 nai\u0308ve.txt";

    [Fact]
    public void A_name_stored_with_a_mix_of_both_spellings_is_found_by_either_whole_spelling()
    {
        using var store = StateStore.Open(DbPath);
        var (mount, root) = SeedRoot(store);
        var id = NodeId.New();
        store.UpsertNode(new NodeRow(mount, id, root, MixedName, NodeKind.File, null, 1, default, 1, NodeState.Placeholder, true, 0, 0, null));

        Assert.Equal(id, store.FindChild(mount, root, "caf\u00E9 na\u00EFve.txt")?.NodeId);
        Assert.Equal(id, store.FindChild(mount, root, "cafe\u0301 nai\u0308ve.txt")?.NodeId);
        Assert.Equal(id, store.FindChild(mount, root, MixedName)?.NodeId);
    }

    [Fact]
    public void A_renamed_node_is_found_under_its_new_spelling()
    {
        using var store = StateStore.Open(DbPath);
        var (mount, root) = SeedRoot(store);
        var id = NodeId.New();
        store.UpsertNode(new NodeRow(mount, id, root, "plain.txt", NodeKind.File, null, 1, default, 1, NodeState.Placeholder, true, 0, 0, null));

        store.SetParentAndName(mount, id, root, MixedName);

        Assert.Equal(id, store.FindChild(mount, root, "caf\u00E9 na\u00EFve.txt")?.NodeId);
        Assert.Null(store.FindChild(mount, root, "plain.txt"));
    }

    [Fact]
    public void On_a_file_system_that_keeps_the_spellings_apart_they_are_two_nodes()
    {
        using var store = StateStore.Open(DbPath);
        var (mount, root) = SeedRoot(store);
        store.UseNormalizationFolding(mount, () => false);
        var composed = NodeId.New();
        store.UpsertNode(new NodeRow(mount, composed, root, ComposedName, NodeKind.File, null, 1, default, 1, NodeState.Placeholder, true, 0, 0, null));

        Assert.Equal(composed, store.FindChild(mount, root, ComposedName)?.NodeId);
        Assert.Null(store.FindChild(mount, root, DecomposedName));
        Assert.Null(store.FindByPath(mount, root, DecomposedName));

        var decomposed = NodeId.New();
        store.UpsertNode(new NodeRow(mount, decomposed, root, DecomposedName, NodeKind.File, null, 1, default, 1, NodeState.Placeholder, true, 0, 0, null));
        Assert.Equal(decomposed, store.FindChild(mount, root, DecomposedName)?.NodeId);
        Assert.Equal(composed, store.FindChild(mount, root, ComposedName)?.NodeId);
    }

    [Fact]
    public void On_a_file_system_that_folds_the_spellings_they_are_one_node()
    {
        using var store = StateStore.Open(DbPath);
        var (mount, root) = SeedRoot(store);
        store.UseNormalizationFolding(mount, () => true);
        var id = NodeId.New();
        store.UpsertNode(new NodeRow(mount, id, root, ComposedName, NodeKind.File, null, 1, default, 1, NodeState.Placeholder, true, 0, 0, null));

        Assert.Equal(id, store.FindChild(mount, root, DecomposedName)?.NodeId);
    }

    private void MakeLegacyDatabase(Action<StateStore, MountId, NodeId> seed, out MountId mount, out NodeId root)
    {
        using (var store = StateStore.Open(DbPath))
        {
            (mount, root) = SeedRoot(store);
            seed(store, mount, root);
        }

        // A database written before the composed name column existed.
        using var raw = new SqliteConnection($"Data Source={DbPath};Pooling=False");
        raw.Open();
        using var cmd = raw.CreateCommand();
        cmd.CommandText = "ALTER TABLE nodes DROP COLUMN local_size; DROP INDEX ix_nodes_name_form; ALTER TABLE nodes DROP COLUMN name_form; PRAGMA user_version = 7;";
        cmd.ExecuteNonQuery();
    }

    [Fact]
    public void The_migration_fills_in_the_composed_name_of_rows_that_were_stored_before_it()
    {
        var id = NodeId.New();
        MakeLegacyDatabase((store, mount, root) =>
            store.UpsertNode(new NodeRow(mount, id, root, MixedName, NodeKind.File, null, 1, default, 1, NodeState.Placeholder, true, 0, 0, null)),
            out var mount, out var root);

        using var migrated = StateStore.Open(DbPath);

        Assert.Equal(StateStore.CurrentSchemaVersion, migrated.SchemaVersion);
        Assert.Equal(id, migrated.FindChild(mount, root, "caf\u00E9 na\u00EFve.txt")?.NodeId);
        Assert.Equal(id, migrated.FindChild(mount, root, "cafe\u0301 nai\u0308ve.txt")?.NodeId);
    }

    [Fact]
    public void The_migration_keeps_both_rows_when_both_spellings_were_stored_and_each_is_found_as_itself()
    {
        var composed = NodeId.New();
        var decomposed = NodeId.New();
        MakeLegacyDatabase((store, mount, root) =>
        {
            store.UpsertNode(new NodeRow(mount, composed, root, ComposedName, NodeKind.File, null, 1, default, 1, NodeState.Placeholder, true, 0, 0, null));
            store.UpsertNode(new NodeRow(mount, decomposed, root, DecomposedName, NodeKind.File, null, 1, default, 1, NodeState.Placeholder, true, 0, 0, null));
        }, out var mount, out var root);

        using var migrated = StateStore.Open(DbPath);

        Assert.Equal(2, migrated.ListChildren(mount, root).Count);
        Assert.Equal(composed, migrated.FindChild(mount, root, ComposedName)?.NodeId);
        Assert.Equal(decomposed, migrated.FindChild(mount, root, DecomposedName)?.NodeId);
    }
}
