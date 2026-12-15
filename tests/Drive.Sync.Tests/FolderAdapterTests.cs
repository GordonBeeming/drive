using Drive.Contracts.Nodes;
using Drive.Sync.Folder;
using Drive.Sync.Platform;
using Drive.Sync.Tests.Fakes;
using System.Collections.Concurrent;

namespace Drive.Sync.Tests;

public sealed class FolderAdapterTests : IDisposable
{
    private readonly string _home = TestDevice.NewHome();
    private readonly string _root;
    private readonly FolderAdapter _adapter;

    public FolderAdapterTests()
    {
        _root = Path.Combine(_home, "f");
        _adapter = new FolderAdapter(
            new PlatformAdapterContext(Drive.Contracts.MountId.New(), "m", _root, Path.Combine(_home, "s")),
            new FolderAdapterOptions { ScanInterval = TimeSpan.FromMilliseconds(200) });
        _adapter.EstablishRootAsync(default).GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        _adapter.DisposeAsync().AsTask().GetAwaiter().GetResult();
        Directory.Delete(_home, recursive: true);
    }

    private sealed class RecordingSink : ILocalEventSink
    {
        public ConcurrentQueue<LocalEvent> Events { get; } = new();

        public bool IsIgnored(string path) => path.Split('/').Contains("ignored");

        public Task ReportAsync(LocalEvent localEvent, CancellationToken cancellationToken)
        {
            Events.Enqueue(localEvent);
            return Task.CompletedTask;
        }
    }

    [Fact]
    public void Whether_access_times_are_reported_is_what_a_late_read_does_to_a_file_here()
    {
        // The same experiment by hand: a file whose access time is two days old but newer than its last change is read.
        var probe = Path.Combine(_root, "probe.txt");
        File.WriteAllBytes(probe, [1]);
        var now = DateTime.UtcNow;
        File.SetLastWriteTimeUtc(probe, now - TimeSpan.FromDays(3));
        File.SetLastAccessTimeUtc(probe, now - TimeSpan.FromDays(2));
        using (var stream = File.OpenRead(probe))
        {
            _ = stream.ReadByte();
        }

        var moved = File.GetLastAccessTimeUtc(probe) > now - TimeSpan.FromDays(1);

        Assert.Equal(moved, _adapter.ReportsAccess);
        Assert.Empty(Directory.GetFiles(_root, ".drive-tmp-*"));
    }

    [Fact]
    public void Names_that_differ_only_in_how_an_accent_is_written_share_a_key_exactly_when_this_file_system_folds_them()
    {
        File.WriteAllBytes(Path.Combine(_root, "n\u00E9.txt"), [1]);
        var folds = File.Exists(Path.Combine(_root, "ne\u0301.txt"));

        Assert.True(Drive.Sync.Platform.UnicodeNames.NormalizationWorks);
        Assert.Equal(folds, _adapter.NameKey("n\u00E9.txt") == _adapter.NameKey("ne\u0301.txt"));
        Assert.Equal(folds, _adapter.FoldsNormalization);
    }

    [Fact]
    public async Task A_placeholder_is_a_zero_byte_file_that_is_not_materialised()
    {
        await _adapter.MaterializePlaceholderAsync(new PlaceholderSpec("a/b.txt", NodeKind.File, 1234, 3), default);

        var state = await _adapter.GetStateAsync("a/b.txt", default);

        Assert.True(state.Exists);
        Assert.False(state.IsMaterialized);
        Assert.False(state.IsDirty);
        Assert.Equal(1234, state.Size);
        Assert.Equal(0, new FileInfo(Path.Combine(_root, "a", "b.txt")).Length);
        await Assert.ThrowsAsync<InvalidOperationException>(() => _adapter.OpenReadAsync("a/b.txt", default));
    }

    [Fact]
    public async Task A_real_empty_file_is_materialised_so_it_can_be_uploaded_as_empty()
    {
        File.WriteAllBytes(Path.Combine(_root, "empty.txt"), []);

        var state = await _adapter.GetStateAsync("empty.txt", default);

        Assert.True(state.IsMaterialized);
        Assert.True(state.IsDirty);
    }

    [Fact]
    public async Task Hydrate_replaces_the_placeholder_atomically_and_leaves_the_file_clean()
    {
        await _adapter.MaterializePlaceholderAsync(new PlaceholderSpec("f.bin", NodeKind.File, 5, 1), default);

        await _adapter.HydrateAsync("f.bin", new MemoryStream([1, 2, 3, 4, 5]), 1, default);

        var state = await _adapter.GetStateAsync("f.bin", default);
        Assert.True(state.IsMaterialized);
        Assert.False(state.IsDirty);
        Assert.Equal([1, 2, 3, 4, 5], File.ReadAllBytes(Path.Combine(_root, "f.bin")));
        Assert.Empty(Directory.GetFiles(_root, ".drive-tmp-*"));
    }

    [Fact]
    public async Task Editing_a_hydrated_file_makes_it_dirty_until_it_is_marked_clean()
    {
        await _adapter.MaterializePlaceholderAsync(new PlaceholderSpec("f.bin", NodeKind.File, 3, 1), default);
        await _adapter.HydrateAsync("f.bin", new MemoryStream([1, 2, 3]), 1, default);

        File.WriteAllBytes(Path.Combine(_root, "f.bin"), [9, 9, 9, 9]);
        Assert.True((await _adapter.GetStateAsync("f.bin", default)).IsDirty);

        await _adapter.MarkCleanAsync("f.bin", default);
        Assert.False((await _adapter.GetStateAsync("f.bin", default)).IsDirty);
    }

    [Fact]
    public async Task Writing_into_a_placeholder_turns_it_into_a_dirty_real_file()
    {
        await _adapter.MaterializePlaceholderAsync(new PlaceholderSpec("f.bin", NodeKind.File, 3, 1), default);

        File.WriteAllBytes(Path.Combine(_root, "f.bin"), [7, 7]);

        var state = await _adapter.GetStateAsync("f.bin", default);
        Assert.True(state.IsMaterialized);
        Assert.True(state.IsDirty);
        Assert.Equal(2, state.Size);
    }

    [Fact]
    public async Task Hydrate_refuses_to_replace_a_file_edited_since_it_was_last_clean()
    {
        await _adapter.MaterializePlaceholderAsync(new PlaceholderSpec("f.bin", NodeKind.File, 3, 1), default);
        await _adapter.HydrateAsync("f.bin", new MemoryStream([1, 2, 3]), 1, default);
        File.WriteAllBytes(Path.Combine(_root, "f.bin"), [9, 9, 9, 9]);

        await Assert.ThrowsAsync<ConcurrentEditException>(
            () => _adapter.HydrateAsync("f.bin", new MemoryStream([7, 7, 7]), 2, default));

        Assert.Equal([9, 9, 9, 9], File.ReadAllBytes(Path.Combine(_root, "f.bin")));
        Assert.Empty(Directory.GetFiles(_root, ".drive-tmp-*"));
    }

    [Fact]
    public async Task Hydrate_refuses_to_replace_a_placeholder_someone_wrote_into()
    {
        await _adapter.MaterializePlaceholderAsync(new PlaceholderSpec("f.bin", NodeKind.File, 3, 1), default);
        File.WriteAllBytes(Path.Combine(_root, "f.bin"), [5, 5]);

        await Assert.ThrowsAsync<ConcurrentEditException>(
            () => _adapter.HydrateAsync("f.bin", new MemoryStream([1, 2, 3]), 1, default));

        Assert.Equal([5, 5], File.ReadAllBytes(Path.Combine(_root, "f.bin")));
    }

    [Fact]
    public async Task Evict_goes_back_to_a_placeholder()
    {
        await _adapter.MaterializePlaceholderAsync(new PlaceholderSpec("f.bin", NodeKind.File, 3, 1), default);
        await _adapter.HydrateAsync("f.bin", new MemoryStream([1, 2, 3]), 1, default);

        await _adapter.EvictAsync(new PlaceholderSpec("f.bin", NodeKind.File, 3, 1), default);

        var state = await _adapter.GetStateAsync("f.bin", default);
        Assert.False(state.IsMaterialized);
        Assert.Equal(0, new FileInfo(Path.Combine(_root, "f.bin")).Length);
    }

    [Fact]
    public async Task Materialising_a_placeholder_never_replaces_a_real_file()
    {
        File.WriteAllBytes(Path.Combine(_root, "real.txt"), [1]);

        await Assert.ThrowsAsync<IOException>(() =>
            _adapter.MaterializePlaceholderAsync(new PlaceholderSpec("real.txt", NodeKind.File, 9, 1), default));
        Assert.Equal([1], File.ReadAllBytes(Path.Combine(_root, "real.txt")));
    }

    [Fact]
    public async Task Moving_a_placeholder_keeps_it_a_placeholder()
    {
        await _adapter.MaterializePlaceholderAsync(new PlaceholderSpec("a/f.bin", NodeKind.File, 10, 1), default);

        await _adapter.MoveAsync("a", "b", default);

        Assert.False((await _adapter.GetStateAsync("b/f.bin", default)).IsMaterialized);
        Assert.False((await _adapter.GetStateAsync("a/f.bin", default)).Exists);
    }

    [Fact]
    public async Task A_late_rename_report_does_not_move_the_mark_of_a_placeholder_that_took_the_old_name()
    {
        await _adapter.MaterializePlaceholderAsync(new PlaceholderSpec("v.txt", NodeKind.File, 10, 1), default);
        await _adapter.HydrateAsync("v.txt", new MemoryStream([1, 2, 3]), 1, default);
        await _adapter.MoveAsync("v.txt", "v (conflict).txt", default);
        await _adapter.MaterializePlaceholderAsync(new PlaceholderSpec("v.txt", NodeKind.File, 10, 2), default);

        _adapter.OnRenamed(Path.Combine(_root, "v.txt"), Path.Combine(_root, "v (conflict).txt"));

        Assert.False((await _adapter.GetStateAsync("v.txt", default)).IsMaterialized);
        var moved = await _adapter.GetStateAsync("v (conflict).txt", default);
        Assert.True(moved.IsMaterialized);
        Assert.False(moved.IsDirty);
    }

    [Fact]
    public async Task A_rename_that_was_already_recorded_is_not_an_error_when_the_watcher_reports_it()
    {
        await _adapter.MaterializePlaceholderAsync(new PlaceholderSpec("before.txt", NodeKind.File, 10, 1), default);
        await _adapter.MoveAsync("before.txt", "moved-to/after.txt", default);

        _adapter.OnRenamed(Path.Combine(_root, "before.txt"), Path.Combine(_root, "moved-to", "after.txt"));

        Assert.False((await _adapter.GetStateAsync("moved-to/after.txt", default)).IsMaterialized);
    }

    [Fact]
    public void Re_keying_onto_a_path_that_already_has_a_row_replaces_it()
    {
        using var index = new FolderIndex(Path.Combine(_home, "idx.db"));
        index.SetPlaceholder("x", 1, 1, 0);
        index.SetPlaceholder("y", 2, 2, 0);

        index.MoveTree("x", "y");

        Assert.Null(index.GetPlaceholder("x"));
        Assert.Equal((1L, 1L), index.GetPlaceholder("y"));
    }

    [Fact]
    public async Task A_moved_placeholder_is_recognised_by_its_own_mark_from_either_end()
    {
        await _adapter.MaterializePlaceholderAsync(new PlaceholderSpec("a.txt", NodeKind.File, 77, 3), default);
        await _adapter.MaterializePlaceholderAsync(new PlaceholderSpec("b.txt", NodeKind.File, 88, 3), default);
        File.Move(Path.Combine(_root, "a.txt"), Path.Combine(_root, "a2.txt"));
        Directory.CreateDirectory(Path.Combine(_root, "d"));
        File.Move(Path.Combine(_root, "b.txt"), Path.Combine(_root, "d", "b2.txt"));

        var oldA = await _adapter.GetStateAsync("a.txt", default);
        var newB = await _adapter.GetStateAsync("d/b2.txt", default);

        Assert.False(oldA.Exists);
        Assert.Equal("a2.txt", oldA.MovedTo);
        Assert.True(newB.Exists);
        Assert.False(newB.IsMaterialized);
        Assert.Equal("b.txt", newB.MovedFrom);
        Assert.Equal(88, newB.Size);
        Assert.False((await _adapter.GetStateAsync("a2.txt", default)).IsMaterialized);
    }

    [Fact]
    public async Task Two_clean_files_with_one_size_and_time_are_told_apart_by_their_file_object_when_one_moves()
    {
        var stamp = new DateTime(2024, 5, 6, 7, 8, 9, 123, DateTimeKind.Utc);
        foreach (var name in new[] { "gone.txt", "old.txt" })
        {
            var full = Path.Combine(_root, name);
            File.WriteAllBytes(full, [1, 2, 3, 4]);
            File.SetLastWriteTimeUtc(full, stamp);
            await _adapter.MarkCleanAsync(name, default);
        }

        File.Delete(Path.Combine(_root, "gone.txt"));
        File.Move(Path.Combine(_root, "old.txt"), Path.Combine(_root, "new.txt"));

        var oldState = await _adapter.GetStateAsync("old.txt", default);
        var newState = await _adapter.GetStateAsync("new.txt", default);

        Assert.Equal("new.txt", oldState.MovedTo);
        Assert.Equal("old.txt", newState.MovedFrom);
        Assert.Null((await _adapter.GetStateAsync("gone.txt", default)).MovedTo);
    }

    [Fact]
    public async Task A_deleted_placeholder_is_missing_with_no_move_and_is_forgotten()
    {
        await _adapter.MaterializePlaceholderAsync(new PlaceholderSpec("a.txt", NodeKind.File, 77, 3), default);
        File.Delete(Path.Combine(_root, "a.txt"));

        var state = await _adapter.GetStateAsync("a.txt", default);

        Assert.False(state.Exists);
        Assert.Null(state.MovedTo);
        Assert.Null(state.MovedFrom);
        File.WriteAllBytes(Path.Combine(_root, "a.txt"), []);
        Assert.True((await _adapter.GetStateAsync("a.txt", default)).IsMaterialized);
    }

    [Fact]
    public async Task A_new_empty_file_is_not_mistaken_for_a_moved_placeholder()
    {
        await _adapter.MaterializePlaceholderAsync(new PlaceholderSpec("a.txt", NodeKind.File, 77, 3), default);
        File.WriteAllBytes(Path.Combine(_root, "fresh.txt"), []);

        var state = await _adapter.GetStateAsync("fresh.txt", default);

        Assert.True(state.IsMaterialized);
        Assert.Null(state.MovedFrom);
        Assert.False((await _adapter.GetStateAsync("a.txt", default)).MovedTo is not null);
    }

    [Fact]
    public async Task A_moved_hydrated_file_is_recognised_by_its_size_and_modification_time()
    {
        await _adapter.MaterializePlaceholderAsync(new PlaceholderSpec("h.bin", NodeKind.File, 4, 1), default);
        await _adapter.HydrateAsync("h.bin", new MemoryStream([1, 2, 3, 4]), 1, default);
        File.Move(Path.Combine(_root, "h.bin"), Path.Combine(_root, "h2.bin"));

        var state = await _adapter.GetStateAsync("h2.bin", default);

        Assert.True(state.IsMaterialized);
        Assert.False(state.IsDirty);
        Assert.Equal("h.bin", state.MovedFrom);
    }

    [Fact]
    public async Task A_placeholder_carries_its_stamp_from_the_moment_it_appears()
    {
        var stop = false;
        var sawUnstamped = false;
        var watcher = Task.Run(() =>
        {
            while (!Volatile.Read(ref stop))
            {
                foreach (var file in Directory.GetFiles(_root, "p*.txt"))
                {
                    // A moved file keeps its modification time, so a placeholder seen at its creation time is one that
                    // could be moved without its identity.
                    if (Math.Abs((DateTime.UtcNow - new FileInfo(file).LastWriteTimeUtc).TotalMinutes) < 5)
                    {
                        sawUnstamped = true;
                    }
                }
            }
        });

        for (var i = 0; i < 300; i++)
        {
            await _adapter.MaterializePlaceholderAsync(new PlaceholderSpec($"p{i}.txt", NodeKind.File, 1, 1), default);
        }

        Volatile.Write(ref stop, true);
        await watcher;
        Assert.False(sawUnstamped, "a placeholder was visible before it was stamped");
    }

    [Fact]
    public async Task Every_placeholder_gets_its_own_stamp()
    {
        for (var i = 0; i < 300; i++)
        {
            await _adapter.MaterializePlaceholderAsync(new PlaceholderSpec($"p{i}.txt", NodeKind.File, i, 1), default);
        }

        var stamps = Enumerable.Range(0, 300).Select(i => new FileInfo(Path.Combine(_root, $"p{i}.txt")).LastWriteTimeUtc.Ticks).Distinct().Count();

        Assert.Equal(300, stamps);
    }

    [Fact]
    public async Task Scanning_while_the_engine_changes_the_folder_never_trips_over_the_snapshot()
    {
        var busy = new FolderAdapter(
            new PlatformAdapterContext(Drive.Contracts.MountId.New(), "m", Path.Combine(_home, "busy"), Path.Combine(_home, "busy-state")),
            new FolderAdapterOptions { ScanInterval = TimeSpan.FromMilliseconds(2), UseWatcher = false });
        await busy.EstablishRootAsync(default);
        await busy.StartAsync(new RecordingSink(), default);

        await Task.WhenAll(Enumerable.Range(0, 4).Select(t => Task.Run(async () =>
        {
            for (var i = 0; i < 400; i++)
            {
                var path = $"t{t}/f{i}.txt";
                await busy.MaterializePlaceholderAsync(new PlaceholderSpec(path, NodeKind.File, 1, 1), default);
                await busy.HydrateAsync(path, new MemoryStream([1, 2]), 1, default);
                await busy.MoveAsync(path, $"t{t}/g{i}.txt", default);
                await busy.RemoveAsync($"t{t}/g{i}.txt", default);
            }
        })));

        await busy.DisposeAsync();
    }

    [Fact]
    public async Task Remove_and_move_can_be_replayed()
    {
        await _adapter.MaterializePlaceholderAsync(new PlaceholderSpec("a/f.bin", NodeKind.File, 10, 1), default);

        await _adapter.MoveAsync("a/f.bin", "a/g.bin", default);
        await _adapter.MoveAsync("a/f.bin", "a/g.bin", default);
        Assert.True(await _adapter.RemoveAsync("a/g.bin", default));
        Assert.True(await _adapter.RemoveAsync("a/g.bin", default));
    }

    [Fact]
    public async Task A_folder_with_children_is_not_removed()
    {
        await _adapter.MaterializePlaceholderAsync(new PlaceholderSpec("a/f.bin", NodeKind.File, 10, 1), default);

        Assert.False(await _adapter.RemoveAsync("a", default));
        Assert.True((await _adapter.GetStateAsync("a", default)).Exists);
    }

    [Theory]
    [InlineData("../x")]
    [InlineData("a/../../x")]
    [InlineData("a//b")]
    public async Task Paths_that_leave_the_folder_are_refused(string path)
    {
        await Assert.ThrowsAsync<ArgumentException>(() => _adapter.GetStateAsync(path, default));
    }

    [Fact]
    public async Task Enumerate_lists_children_and_marks_placeholders()
    {
        await _adapter.MaterializePlaceholderAsync(new PlaceholderSpec("cold.txt", NodeKind.File, 4, 1), default);
        File.WriteAllBytes(Path.Combine(_root, "hot.txt"), [1]);
        Directory.CreateDirectory(Path.Combine(_root, "dir"));

        var entries = new List<LocalEntry>();
        await foreach (var entry in _adapter.EnumerateAsync(string.Empty, default))
        {
            entries.Add(entry);
        }

        Assert.Equal(3, entries.Count);
        Assert.False(entries.Single(e => e.Path == "cold.txt").IsMaterialized);
        Assert.True(entries.Single(e => e.Path == "hot.txt").IsMaterialized);
        Assert.Equal(NodeKind.Folder, entries.Single(e => e.Path == "dir").Kind);
    }

    [Fact]
    public async Task Changes_are_reported_and_ignored_paths_and_staging_files_are_not()
    {
        var sink = new RecordingSink();
        await _adapter.StartAsync(sink, default);

        File.WriteAllBytes(Path.Combine(_root, "new.txt"), [1]);
        Directory.CreateDirectory(Path.Combine(_root, "ignored"));
        File.WriteAllBytes(Path.Combine(_root, "ignored", "x.txt"), [1]);
        File.WriteAllBytes(Path.Combine(_root, ".drive-tmp-abc"), [1]);
        await TestDevice.EventuallyAsync(
            () => sink.Events.Any(e => e.Path == "new.txt" && e.Kind is LocalEventKind.Created or LocalEventKind.Modified),
            "a created event");

        File.WriteAllBytes(Path.Combine(_root, "new.txt"), [1, 2, 3]);
        await TestDevice.EventuallyAsync(() => sink.Events.Any(e => e.Path == "new.txt" && e.Kind == LocalEventKind.Modified), "a modified event");

        File.Move(Path.Combine(_root, "new.txt"), Path.Combine(_root, "moved.txt"));
        await TestDevice.EventuallyAsync(
            () => sink.Events.Any(e => e.Kind == LocalEventKind.Renamed && e.Path == "moved.txt" && e.OldPath == "new.txt")
                || (sink.Events.Any(e => e.Path == "moved.txt") && sink.Events.Any(e => e.Kind == LocalEventKind.Deleted && e.Path == "new.txt")),
            "the move");

        File.Delete(Path.Combine(_root, "moved.txt"));
        await TestDevice.EventuallyAsync(() => sink.Events.Any(e => e.Kind == LocalEventKind.Deleted && e.Path == "moved.txt"), "a deleted event");

        Assert.DoesNotContain(sink.Events, e => e.Path.Contains("ignored", StringComparison.Ordinal));
        Assert.DoesNotContain(sink.Events, e => e.Path.Contains(".drive-tmp-", StringComparison.Ordinal));
    }
}
