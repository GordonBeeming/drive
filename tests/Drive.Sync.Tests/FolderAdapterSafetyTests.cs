using Drive.Contracts;
using Drive.Contracts.Nodes;
using Drive.Sync.Folder;
using Drive.Sync.Platform;
using Drive.Sync.Tests.Fakes;

namespace Drive.Sync.Tests;

/// <summary>
/// The folder adapter's own guarantees: crash points inside a change, writes that land at the last moment, a missing or
/// replaced root, and folders swapped for links.
/// </summary>
public sealed class FolderAdapterSafetyTests : IAsyncLifetime
{
    private readonly string _home = TestDevice.NewHome();
    private readonly MountId _mount = MountId.New();
    private readonly List<FolderAdapter> _adapters = [];
    private FolderAdapter _adapter = null!;

    private string Root => Path.Combine(_home, "f");

    private string StateDir => Path.Combine(_home, "s");

    private string Outside => Path.Combine(_home, "outside");

    private string Full(string rel) => Path.Combine(Root, rel.Replace('/', Path.DirectorySeparatorChar));

    public async Task InitializeAsync()
    {
        _adapter = Open();
        await _adapter.EstablishRootAsync(default);
        Directory.CreateDirectory(Outside);
    }

    public async Task DisposeAsync()
    {
        foreach (var adapter in _adapters)
        {
            await adapter.DisposeAsync();
        }

        Directory.Delete(_home, recursive: true);
    }

    /// <summary>Another adapter over the same folder and state: what the next start of the daemon would see.</summary>
    private FolderAdapter Open()
    {
        var adapter = new FolderAdapter(
            new PlatformAdapterContext(_mount, "m", Root, StateDir), new FolderAdapterOptions { ScanInterval = TimeSpan.FromHours(1) });
        _adapters.Add(adapter);
        return adapter;
    }

    private async Task HydratedAsync(string rel, byte[] content)
    {
        await _adapter.MaterializePlaceholderAsync(new PlaceholderSpec(rel, NodeKind.File, content.Length, 1), default);
        await _adapter.HydrateAsync(rel, new MemoryStream(content), 1, default);
    }

    /// <summary>
    /// Runs <paramref name="operation"/> until it reaches <paramref name="step"/>, freezes it there as a killed process
    /// would be, and returns what a fresh adapter then reads at <paramref name="rel"/>. The frozen call is released
    /// with an error afterwards, so it changes nothing more before the state is read.
    /// </summary>
    private async Task<LocalState> StateAfterKillAtAsync(string step, string rel, Func<Task> operation)
    {
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var killed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _adapter.Step = s =>
        {
            if (s == step)
            {
                reached.TrySetResult();
                killed.Task.GetAwaiter().GetResult();
            }
        };
        var running = Task.Run(operation);
        await reached.Task.WaitAsync(TimeSpan.FromSeconds(20));

        var restarted = Open();
        var state = await restarted.GetStateAsync(rel, default);

        killed.SetException(new OperationCanceledException("killed"));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
        return state;
    }

    // ---- evict: crash points and the late re-check ----

    [Fact]
    public async Task A_startup_listing_during_eviction_cannot_remove_the_new_placeholder_mark()
    {
        await HydratedAsync("f.bin", [1, 2, 3]);
        var marked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _adapter.Step = step =>
        {
            if (step == "evict:marked")
            {
                marked.SetResult();
                resume.Task.GetAwaiter().GetResult();
            }
        };
        var eviction = Task.Run(() => _adapter.EvictAsync(new PlaceholderSpec("f.bin", NodeKind.File, 3, 1), default));
        try
        {
            await marked.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var entries = await _adapter.EnumerateAsync("", default).ToListAsync();
            Assert.True(Assert.Single(entries).IsMaterialized);
        }
        finally
        {
            resume.SetResult();
            await eviction;
        }

        var state = await _adapter.GetStateAsync("f.bin", default);
        Assert.False(state.IsMaterialized);
        Assert.Equal(3, state.Size);
    }

    [Fact]
    public async Task A_kill_after_the_evict_mark_leaves_the_clean_file_never_an_edit()
    {
        await HydratedAsync("f.bin", [1, 2, 3]);

        var state = await StateAfterKillAtAsync(
            "evict:marked", "f.bin", () => _adapter.EvictAsync(new PlaceholderSpec("f.bin", NodeKind.File, 3, 1), default));

        Assert.True(state.Exists);
        Assert.True(state.IsMaterialized);
        Assert.False(state.IsDirty);
        Assert.Equal([1, 2, 3], File.ReadAllBytes(Full("f.bin")));
    }

    [Fact]
    public async Task A_kill_after_the_evict_swap_leaves_a_placeholder_never_a_missing_path()
    {
        await HydratedAsync("f.bin", [1, 2, 3]);

        var state = await StateAfterKillAtAsync(
            "evict:swapped", "f.bin", () => _adapter.EvictAsync(new PlaceholderSpec("f.bin", NodeKind.File, 3, 1), default));

        Assert.True(state.Exists);
        Assert.False(state.IsMaterialized);
        Assert.False(state.IsDirty);
    }

    [Fact]
    public async Task A_kill_between_the_hydrate_record_and_the_swap_leaves_the_placeholder()
    {
        await _adapter.MaterializePlaceholderAsync(new PlaceholderSpec("f.bin", NodeKind.File, 3, 1), default);

        var state = await StateAfterKillAtAsync(
            "hydrate:recorded", "f.bin", () => _adapter.HydrateAsync("f.bin", new MemoryStream([1, 2, 3]), 1, default));

        Assert.True(state.Exists);
        Assert.False(state.IsMaterialized);
    }

    [Fact]
    public async Task A_kill_after_the_hydrate_swap_leaves_a_clean_file()
    {
        await _adapter.MaterializePlaceholderAsync(new PlaceholderSpec("f.bin", NodeKind.File, 3, 1), default);

        var state = await StateAfterKillAtAsync(
            "hydrate:swapped", "f.bin", () => _adapter.HydrateAsync("f.bin", new MemoryStream([1, 2, 3]), 1, default));

        Assert.True(state.IsMaterialized);
        Assert.False(state.IsDirty);
        Assert.Equal([1, 2, 3], File.ReadAllBytes(Full("f.bin")));
    }

    [Fact]
    public async Task Evict_refuses_a_file_written_after_the_engine_found_it_clean()
    {
        await HydratedAsync("f.bin", [1, 2, 3]);
        File.WriteAllBytes(Full("f.bin"), [9, 9]);

        await Assert.ThrowsAsync<ConcurrentEditException>(
            () => _adapter.EvictAsync(new PlaceholderSpec("f.bin", NodeKind.File, 3, 1), default));

        Assert.Equal([9, 9], File.ReadAllBytes(Full("f.bin")));
        Assert.True((await _adapter.GetStateAsync("f.bin", default)).IsDirty);
    }

    [Fact]
    public async Task Evict_refuses_a_write_that_lands_after_the_mark_and_before_the_swap()
    {
        await HydratedAsync("f.bin", [1, 2, 3]);
        _adapter.Step = step =>
        {
            if (step == "evict:marked")
            {
                File.WriteAllBytes(Full("f.bin"), [4, 4, 4, 4]);
            }
        };

        await Assert.ThrowsAsync<ConcurrentEditException>(
            () => _adapter.EvictAsync(new PlaceholderSpec("f.bin", NodeKind.File, 3, 1), default));

        Assert.Equal([4, 4, 4, 4], File.ReadAllBytes(Full("f.bin")));
        var state = await _adapter.GetStateAsync("f.bin", default);
        Assert.True(state.IsMaterialized);
        Assert.True(state.IsDirty);
        Assert.Empty(Directory.GetFiles(Root, ".drive-tmp-*"));
    }

    [Fact]
    public async Task Remove_refuses_a_file_with_edits_and_a_placeholder_that_was_written_into()
    {
        await HydratedAsync("edited.bin", [1, 2, 3]);
        File.WriteAllBytes(Full("edited.bin"), [7]);
        await _adapter.MaterializePlaceholderAsync(new PlaceholderSpec("stub.bin", NodeKind.File, 3, 1), default);
        File.WriteAllBytes(Full("stub.bin"), [8, 8]);

        await Assert.ThrowsAsync<ConcurrentEditException>(() => _adapter.RemoveAsync("edited.bin", default));
        await Assert.ThrowsAsync<ConcurrentEditException>(() => _adapter.RemoveAsync("stub.bin", default));

        Assert.Equal([7], File.ReadAllBytes(Full("edited.bin")));
        Assert.Equal([8, 8], File.ReadAllBytes(Full("stub.bin")));
    }

    [Fact]
    public async Task Updating_a_placeholder_that_was_written_into_never_empties_it()
    {
        await _adapter.MaterializePlaceholderAsync(new PlaceholderSpec("p.txt", NodeKind.File, 3, 1), default);
        File.WriteAllBytes(Full("p.txt"), [5, 6, 7, 8]);

        await Assert.ThrowsAsync<ConcurrentEditException>(
            () => _adapter.MaterializePlaceholderAsync(new PlaceholderSpec("p.txt", NodeKind.File, 9, 2), default));

        Assert.Equal([5, 6, 7, 8], File.ReadAllBytes(Full("p.txt")));
    }

    // ---- the root ----

    [Fact]
    public async Task The_root_is_ready_only_while_it_is_there_and_carries_this_mounts_mark()
    {
        Assert.Equal(LocalRootStatus.Ready, (await _adapter.CheckRootAsync(default)).Status);

        Directory.Move(Root, Root + ".away");
        Assert.Equal(LocalRootStatus.Missing, (await Open().CheckRootAsync(default)).Status);
        Assert.False(Directory.Exists(Root));

        Directory.CreateDirectory(Root);
        Assert.Equal(LocalRootStatus.Unmarked, (await Open().CheckRootAsync(default)).Status);

        Directory.Delete(Root);
        Directory.Move(Root + ".away", Root);
        Assert.Equal(LocalRootStatus.Ready, (await Open().CheckRootAsync(default)).Status);
    }

    [Fact]
    public async Task Lost_adapter_records_under_a_marked_root_are_a_reset_view()
    {
        await _adapter.DisposeAsync();
        _adapters.Remove(_adapter);
        foreach (var file in Directory.GetFiles(StateDir, "folder-index.db*"))
        {
            File.Delete(file);
        }

        var reopened = Open();

        Assert.Equal(LocalRootStatus.Reset, (await reopened.CheckRootAsync(default)).Status);
        await reopened.EstablishRootAsync(default);
        Assert.Equal(LocalRootStatus.Ready, (await reopened.CheckRootAsync(default)).Status);
    }

    [Fact]
    public async Task A_root_marked_for_another_mount_is_refused()
    {
        var other = new FolderAdapter(
            new PlatformAdapterContext(MountId.New(), "other", Root, Path.Combine(_home, "s2")), new FolderAdapterOptions());
        _adapters.Add(other);

        Assert.Equal(LocalRootStatus.Foreign, (await other.CheckRootAsync(default)).Status);
        await Assert.ThrowsAsync<IOException>(() => other.EstablishRootAsync(default));
    }

    [Fact]
    public async Task Creating_the_adapter_never_creates_a_missing_root()
    {
        var missing = Path.Combine(_home, "volume", "Drive");
        var adapter = new FolderAdapter(
            new PlatformAdapterContext(MountId.New(), "m2", missing, Path.Combine(_home, "s3")), new FolderAdapterOptions());
        _adapters.Add(adapter);

        Assert.Equal(LocalRootStatus.Missing, (await adapter.CheckRootAsync(default)).Status);
        Assert.False(Directory.Exists(missing));
    }

    // ---- links ----

    private async Task<string> TrackedFolderReplacedByLinkAsync()
    {
        await _adapter.MaterializePlaceholderAsync(new PlaceholderSpec("a", NodeKind.Folder, 0, 0), default);
        await HydratedAsync("a/victim.txt", [1, 2, 3]);
        File.WriteAllBytes(Path.Combine(Outside, "victim.txt"), [6, 6, 6]);
        Directory.Delete(Full("a"), recursive: true);
        Directory.CreateSymbolicLink(Full("a"), Outside);
        return Path.Combine(Outside, "victim.txt");
    }

    [Fact]
    public async Task No_operation_follows_a_folder_that_was_replaced_by_a_link()
    {
        var victim = await TrackedFolderReplacedByLinkAsync();

        Assert.True(await _adapter.RemoveAsync("a/victim.txt", default));
        await Assert.ThrowsAnyAsync<IOException>(() => _adapter.HydrateAsync("a/new.txt", new MemoryStream([1]), 1, default));
        await Assert.ThrowsAnyAsync<IOException>(
            () => _adapter.MaterializePlaceholderAsync(new PlaceholderSpec("a/p.txt", NodeKind.File, 1, 1), default));
        await Assert.ThrowsAnyAsync<IOException>(() => _adapter.OpenReadAsync("a/victim.txt", default));
        await _adapter.MoveAsync("a/victim.txt", "taken.txt", default);
        Assert.False((await _adapter.GetStateAsync("a/victim.txt", default)).Exists);

        Assert.Equal([6, 6, 6], File.ReadAllBytes(victim));
        Assert.Equal(["victim.txt"], Directory.GetFiles(Outside).Select(Path.GetFileName));
        Assert.False(File.Exists(Full("taken.txt")));
    }

    [Fact]
    public async Task A_folder_swapped_for_a_link_while_a_delete_runs_does_not_lead_it_out_of_the_mount()
    {
        if (OperatingSystem.IsWindows())
        {
            // Windows has no descriptor-relative calls in .NET; the adapter checks the path just before acting there.
            return;
        }

        await _adapter.MaterializePlaceholderAsync(new PlaceholderSpec("a", NodeKind.Folder, 0, 0), default);
        await HydratedAsync("a/victim.txt", [1, 2, 3]);
        File.WriteAllBytes(Path.Combine(Outside, "victim.txt"), [6, 6, 6]);
        var moved = Path.Combine(_home, "moved-a");
        var swapped = false;
        _adapter.FileSystem.BeforeChange = rel =>
        {
            if (rel == "a/victim.txt" && !swapped)
            {
                // Between the check of the path and the delete itself, the folder is replaced by a link.
                swapped = true;
                Directory.Move(Full("a"), moved);
                Directory.CreateSymbolicLink(Full("a"), Outside);
            }
        };

        await _adapter.RemoveAsync("a/victim.txt", default);

        Assert.True(swapped);
        Assert.Equal([6, 6, 6], File.ReadAllBytes(Path.Combine(Outside, "victim.txt")));
        Assert.False(File.Exists(Path.Combine(moved, "victim.txt")));
    }

    [Fact]
    public async Task A_folder_swapped_for_a_link_while_a_hydrate_runs_does_not_write_outside_the_mount()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        await _adapter.MaterializePlaceholderAsync(new PlaceholderSpec("a", NodeKind.Folder, 0, 0), default);
        await _adapter.MaterializePlaceholderAsync(new PlaceholderSpec("a/f.bin", NodeKind.File, 3, 1), default);
        var moved = Path.Combine(_home, "moved-a");
        var swapped = false;
        _adapter.FileSystem.BeforeChange = rel =>
        {
            if (rel.StartsWith("a/", StringComparison.Ordinal) && !swapped)
            {
                swapped = true;
                Directory.Move(Full("a"), moved);
                Directory.CreateSymbolicLink(Full("a"), Outside);
            }
        };

        try
        {
            await _adapter.HydrateAsync("a/f.bin", new MemoryStream([1, 2, 3]), 1, default);
        }
        catch (IOException)
        {
            // Refusing is fine; writing through the link is not.
        }

        Assert.True(swapped);
        Assert.Empty(Directory.GetFileSystemEntries(Outside));
    }

    // ---- a save that replaces the file at the last moment ----

    /// <summary>What an editor's atomic save does: write a new file beside, then rename it over the original.</summary>
    private void SaveByRename(string rel, byte[] content)
    {
        var temp = Path.Combine(Path.GetDirectoryName(Full(rel)) ?? Root, "editor-save.tmp");
        File.WriteAllBytes(temp, content);
        File.Move(temp, Full(rel), overwrite: true);
    }

    [Fact]
    public async Task An_atomic_save_that_replaces_the_file_during_evict_is_never_overwritten()
    {
        await HydratedAsync("f.bin", [1, 2, 3]);
        var saved = false;
        _adapter.FileSystem.BeforeChange = rel =>
        {
            if (rel == "f.bin" && !saved)
            {
                saved = true;
                SaveByRename("f.bin", [7, 7, 7, 7, 7]);
            }
        };

        await Assert.ThrowsAsync<ConcurrentEditException>(
            () => _adapter.EvictAsync(new PlaceholderSpec("f.bin", NodeKind.File, 3, 1), default));

        Assert.True(saved);
        Assert.Equal([7, 7, 7, 7, 7], File.ReadAllBytes(Full("f.bin")));
        Assert.Empty(Directory.GetFiles(Root, ".drive-tmp-*"));
        Assert.True((await _adapter.GetStateAsync("f.bin", default)).IsDirty);
    }

    [Fact]
    public async Task An_atomic_save_that_replaces_a_placeholder_during_hydrate_is_never_overwritten()
    {
        await _adapter.MaterializePlaceholderAsync(new PlaceholderSpec("f.bin", NodeKind.File, 3, 1), default);
        var saved = false;
        _adapter.FileSystem.BeforeChange = rel =>
        {
            if (rel == "f.bin" && !saved)
            {
                saved = true;
                SaveByRename("f.bin", [8, 8]);
            }
        };

        await Assert.ThrowsAsync<ConcurrentEditException>(() => _adapter.HydrateAsync("f.bin", new MemoryStream([1, 2, 3]), 1, default));

        Assert.True(saved);
        Assert.Equal([8, 8], File.ReadAllBytes(Full("f.bin")));
        Assert.Empty(Directory.GetFiles(Root, ".drive-tmp-*"));
    }

    [Fact]
    public async Task A_kill_while_the_old_file_is_moved_aside_puts_it_back_on_the_next_start()
    {
        await HydratedAsync("f.bin", [1, 2, 3]);
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var killed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _adapter.FileSystem.AfterDisplace = _ =>
        {
            reached.TrySetResult();
            killed.Task.GetAwaiter().GetResult();
        };
        var running = Task.Run(() => _adapter.EvictAsync(new PlaceholderSpec("f.bin", NodeKind.File, 3, 1), default));
        await reached.Task.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.False(File.Exists(Full("f.bin")));

        var restarted = Open();
        Assert.Equal(LocalRootStatus.Ready, (await restarted.CheckRootAsync(default)).Status);
        var state = await restarted.GetStateAsync("f.bin", default);

        Assert.True(state.Exists);
        Assert.True(state.IsMaterialized);
        Assert.False(state.IsDirty);
        Assert.Equal([1, 2, 3], File.ReadAllBytes(Full("f.bin")));
        killed.SetException(new OperationCanceledException("killed"));
        await Assert.ThrowsAnyAsync<Exception>(() => running);
    }

    [Fact]
    public async Task A_case_only_rename_never_replaces_a_different_file()
    {
        File.WriteAllBytes(Full("foo.txt"), [1]);
        var folds = File.Exists(Full("FOO.TXT"));
        if (folds)
        {
            // One file under two spellings: the rename changes its case.
            await _adapter.MoveAsync("foo.txt", "FOO.txt", default);
            Assert.Equal(["FOO.txt"], Directory.GetFiles(Root, "*.txt").Select(Path.GetFileName));
            Assert.Equal([1], File.ReadAllBytes(Full("FOO.txt")));
            return;
        }

        // Two files that only differ in case: the move must not overwrite the other one.
        File.WriteAllBytes(Full("FOO.txt"), [2]);
        await Assert.ThrowsAnyAsync<IOException>(() => _adapter.MoveAsync("foo.txt", "FOO.txt", default));
        Assert.Equal([1], File.ReadAllBytes(Full("foo.txt")));
        Assert.Equal([2], File.ReadAllBytes(Full("FOO.txt")));
    }

    [Fact]
    public async Task A_path_under_a_folder_that_cannot_be_read_is_unavailable_not_missing()
    {
        if (OperatingSystem.IsWindows() || Environment.UserName == "root")
        {
            // Root reads every folder whatever its mode; the permission cannot be taken away to test it.
            return;
        }

        await _adapter.MaterializePlaceholderAsync(new PlaceholderSpec("locked", NodeKind.Folder, 0, 0), default);
        await HydratedAsync("locked/f.bin", [1, 2, 3]);
        File.SetUnixFileMode(Full("locked"), UnixFileMode.None);
        try
        {
            var state = await _adapter.GetStateAsync("locked/f.bin", default);

            Assert.False(state.Exists);
            Assert.True(state.Unavailable);
        }
        finally
        {
            File.SetUnixFileMode(Full("locked"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        Assert.False((await _adapter.GetStateAsync("locked/f.bin", default)).IsDirty);
    }

    [Fact]
    public async Task Mark_clean_records_nothing_when_the_file_changed_after_it_was_hashed()
    {
        await HydratedAsync("f.bin", [1, 2, 3]);
        File.WriteAllBytes(Full("f.bin"), [4, 4, 4, 4]);
        var hashed = await _adapter.GetStateAsync("f.bin", default);
        File.WriteAllBytes(Full("f.bin"), [5, 5, 5, 5, 5]);

        var marked = await _adapter.MarkCleanAsync("f.bin", Drive.Contracts.ContentHash.Compute([4, 4, 4, 4]), hashed.Generation, default);

        Assert.False(marked);
        Assert.True((await _adapter.GetStateAsync("f.bin", default)).IsDirty);
    }

    [Fact]
    public async Task A_save_that_replaces_the_file_while_it_is_removed_is_never_deleted()
    {
        await HydratedAsync("f.bin", [1, 2, 3]);
        var saved = false;
        _adapter.FileSystem.BeforeChange = rel =>
        {
            if (rel == "f.bin" && !saved)
            {
                saved = true;
                SaveByRename("f.bin", [6, 6, 6, 6]);
            }
        };

        await Assert.ThrowsAsync<ConcurrentEditException>(() => _adapter.RemoveAsync("f.bin", default));

        Assert.True(saved);
        Assert.Equal([6, 6, 6, 6], File.ReadAllBytes(Full("f.bin")));
        Assert.Empty(Directory.GetFiles(Root, ".drive-tmp-*"));
    }

    [Fact]
    public async Task A_failure_after_the_old_file_moved_aside_puts_it_back_at_once()
    {
        await HydratedAsync("f.bin", [1, 2, 3]);
        _adapter.FileSystem.AfterDisplace = _ => throw new IOException("the disk went away for a moment");

        await Assert.ThrowsAsync<IOException>(() => _adapter.EvictAsync(new PlaceholderSpec("f.bin", NodeKind.File, 3, 1), default));

        Assert.Equal([1, 2, 3], File.ReadAllBytes(Full("f.bin")));
        Assert.Empty(Directory.GetFiles(Root, ".drive-tmp-*"));
        Assert.False((await _adapter.GetStateAsync("f.bin", default)).IsDirty);
    }

    [Fact]
    public async Task A_case_only_rename_refused_on_a_case_sensitive_file_system_never_replaces_what_took_the_old_name()
    {
        File.WriteAllBytes(Full("foo.txt"), [1]);
        if (File.Exists(Full("FOO.TXT")))
        {
            // A file system that folds case has one file here; the test above covers it.
            return;
        }

        File.WriteAllBytes(Full("FOO.txt"), [2]);
        _adapter.FileSystem.AfterDisplace = rel =>
        {
            // While the source is out of the way, a save lands at its old name.
            if (rel == "foo.txt")
            {
                File.WriteAllBytes(Full("foo.txt"), [3]);
            }
        };

        await Assert.ThrowsAnyAsync<IOException>(() => _adapter.MoveAsync("foo.txt", "FOO.txt", default));

        Assert.Equal([3], File.ReadAllBytes(Full("foo.txt")));
        Assert.Equal([2], File.ReadAllBytes(Full("FOO.txt")));
        var recovered = Assert.Single(Directory.GetFiles(Root, "foo (recovered *).txt"));
        Assert.Equal([1], File.ReadAllBytes(recovered));
    }

    [Fact]
    public async Task A_hydrate_never_brings_back_a_placeholder_or_a_folder_the_user_deleted()
    {
        await _adapter.MaterializePlaceholderAsync(new PlaceholderSpec("gone/p.txt", NodeKind.File, 3, 1), default);
        Directory.Delete(Full("gone"), recursive: true);
        await Assert.ThrowsAnyAsync<IOException>(() => _adapter.HydrateAsync("gone/p.txt", new MemoryStream([1, 2, 3]), 1, default));
        Assert.False(Directory.Exists(Full("gone")));

        await _adapter.MaterializePlaceholderAsync(new PlaceholderSpec("q.txt", NodeKind.File, 3, 1), default);
        File.Delete(Full("q.txt"));
        await Assert.ThrowsAsync<ConcurrentEditException>(() => _adapter.HydrateAsync("q.txt", new MemoryStream([1, 2, 3]), 1, default));
        Assert.False(File.Exists(Full("q.txt")));
        Assert.Empty(Directory.GetFiles(Root, ".drive-tmp-*"));
    }

    [Fact]
    public async Task An_evict_never_brings_back_a_file_the_user_deleted()
    {
        await HydratedAsync("e.bin", [1, 2, 3]);
        File.Delete(Full("e.bin"));

        await _adapter.EvictAsync(new PlaceholderSpec("e.bin", NodeKind.File, 3, 1), default);

        Assert.False(File.Exists(Full("e.bin")));
    }

    /// <summary>Writes new bytes over a file in place, keeping its length and putting its modification time back.</summary>
    private void OverwriteKeepingLengthAndTime(string rel, byte[] content)
    {
        var info = new FileInfo(Full(rel));
        Assert.Equal(info.Length, content.Length);
        var mtime = info.LastWriteTimeUtc;
        using (var stream = new FileStream(Full(rel), FileMode.Open, FileAccess.Write))
        {
            stream.Write(content);
        }

        File.SetLastWriteTimeUtc(Full(rel), mtime);
    }

    [Fact]
    public async Task A_save_with_the_old_length_and_time_is_not_taken_for_the_clean_copy_by_evict_or_remove()
    {
        await HydratedAsync("e.bin", [1, 2, 3]);
        await HydratedAsync("r.bin", [1, 2, 3]);
        var saved = new HashSet<string>();
        _adapter.FileSystem.BeforeChange = rel =>
        {
            // After the adapter's last look, before the file moves: a save that leaves length and time as they were.
            if (rel is "e.bin" or "r.bin" && saved.Add(rel))
            {
                OverwriteKeepingLengthAndTime(rel, [7, 8, 9]);
            }
        };

        await Assert.ThrowsAsync<ConcurrentEditException>(() => _adapter.EvictAsync(new PlaceholderSpec("e.bin", NodeKind.File, 3, 1), default));
        await Assert.ThrowsAsync<ConcurrentEditException>(() => _adapter.RemoveAsync("r.bin", default));

        Assert.Equal([7, 8, 9], File.ReadAllBytes(Full("e.bin")));
        Assert.Equal([7, 8, 9], File.ReadAllBytes(Full("r.bin")));
        Assert.True((await _adapter.GetStateAsync("e.bin", default)).IsDirty);
        Assert.Empty(Directory.GetFiles(Root, ".drive-tmp-*"));
    }

    [Fact]
    public async Task A_save_with_the_old_length_and_time_reads_as_changed()
    {
        await HydratedAsync("f.bin", [1, 2, 3]);
        var before = await _adapter.GetStateAsync("f.bin", default);

        OverwriteKeepingLengthAndTime("f.bin", [4, 5, 6]);

        var after = await _adapter.GetStateAsync("f.bin", default);
        Assert.True(after.IsDirty);
        Assert.NotEqual(before.Generation, after.Generation);
    }

    [Fact]
    public async Task A_kill_while_a_case_only_rename_has_the_file_aside_puts_it_back_under_its_own_name()
    {
        await HydratedAsync("foo.txt", [1, 2, 3]);
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var killed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _adapter.FileSystem.AfterDisplace = rel =>
        {
            if (rel == "foo.txt")
            {
                reached.TrySetResult();
                killed.Task.GetAwaiter().GetResult();
            }
        };
        var running = Task.Run(() => _adapter.MoveAsync("foo.txt", "FOO.txt", default));
        if (await Task.WhenAny(reached.Task, running).WaitAsync(TimeSpan.FromSeconds(20)) == running)
        {
            // This file system renamed the file's case in one step; nothing was ever moved aside.
            await running;
            Assert.Equal([1, 2, 3], File.ReadAllBytes(Full("FOO.txt")));
            return;
        }

        // The next start, while the killed one holds the file under its private name.
        var restarted = Open();
        Assert.Equal(LocalRootStatus.Ready, (await restarted.CheckRootAsync(default)).Status);
        await restarted.StartAsync(new NullSink(), default);

        killed.SetException(new OperationCanceledException("killed"));
        await Assert.ThrowsAnyAsync<Exception>(() => running);
        Assert.Equal([1, 2, 3], File.ReadAllBytes(Full("foo.txt")));
        Assert.Empty(Directory.GetFiles(Root, ".drive-tmp-*"));
        Assert.Empty(Directory.GetFiles(Root, "*recovered*"));
    }

    [Fact]
    public async Task A_root_check_while_the_daemon_runs_never_drops_a_replacement_journal()
    {
        await HydratedAsync("f.bin", [1, 2, 3]);
        await _adapter.StartAsync(new NullSink(), default);
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var killed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _adapter.Step = step =>
        {
            // The journal is written and the file has not moved yet: a root check now must leave the journal alone.
            if (step == "replace:journalled")
            {
                _adapter.CheckRootAsync(default).GetAwaiter().GetResult();
            }
        };
        _adapter.FileSystem.AfterDisplace = rel =>
        {
            if (rel == "f.bin")
            {
                reached.TrySetResult();
                killed.Task.GetAwaiter().GetResult();
            }
        };
        var running = Task.Run(() => _adapter.EvictAsync(new PlaceholderSpec("f.bin", NodeKind.File, 3, 1), default));
        await reached.Task.WaitAsync(TimeSpan.FromSeconds(20));

        var restarted = Open();
        Assert.Equal(LocalRootStatus.Ready, (await restarted.CheckRootAsync(default)).Status);
        await restarted.StartAsync(new NullSink(), default);

        killed.SetException(new OperationCanceledException("killed"));
        await Assert.ThrowsAnyAsync<Exception>(() => running);
        Assert.Equal([1, 2, 3], File.ReadAllBytes(Full("f.bin")));
        Assert.Empty(Directory.GetFiles(Root, ".drive-tmp-*"));
    }

    [Fact]
    public async Task An_unrecognised_moved_aside_file_with_content_is_kept_under_a_visible_name_at_start()
    {
        File.WriteAllBytes(Full(".drive-tmp-aside-0123456789abcdef0123456789abcdef"), [5, 5, 5]);
        File.WriteAllBytes(Full(".drive-tmp-0123456789abcdef0123456789abcdef"), [6, 6]);

        await _adapter.StartAsync(new NullSink(), default);

        var kept = Assert.Single(Directory.GetFiles(Root, "drive-recovered (recovered *)"));
        Assert.Equal([5, 5, 5], File.ReadAllBytes(kept));
        Assert.Empty(Directory.GetFiles(Root, ".drive-tmp-*"));
    }

    private sealed class NullSink : ILocalEventSink
    {
        public bool IsIgnored(string path) => false;

        public Task ReportAsync(LocalEvent localEvent, CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
