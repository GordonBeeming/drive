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
        index.SetPlaceholder("x", 1, 1);
        index.SetPlaceholder("y", 2, 2);

        index.MoveTree("x", "y");

        Assert.Null(index.GetPlaceholder("x"));
        Assert.Equal((1L, 1L), index.GetPlaceholder("y"));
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
            () => sink.Events.Any(e => e.Kind == LocalEventKind.Renamed && e.Path == "moved.txt" && e.OldPath == "new.txt"),
            "the move");

        File.Delete(Path.Combine(_root, "moved.txt"));
        await TestDevice.EventuallyAsync(() => sink.Events.Any(e => e.Kind == LocalEventKind.Deleted && e.Path == "moved.txt"), "a deleted event");

        Assert.DoesNotContain(sink.Events, e => e.Path.Contains("ignored", StringComparison.Ordinal));
        Assert.DoesNotContain(sink.Events, e => e.Path.Contains(".drive-tmp-", StringComparison.Ordinal));
    }
}
