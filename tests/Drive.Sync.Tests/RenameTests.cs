using Drive.Contracts.Mounts;
using Drive.Sync.Folder;
using Drive.Sync.Platform;
using Drive.Sync.Tests.Fakes;
using Drive.Contracts.Nodes;

namespace Drive.Sync.Tests;

/// <summary>A renamed placeholder or file keeps its node whether the watcher pairs the move or reports a delete and a create.</summary>
public sealed class RenameTests : IAsyncLifetime
{
    private readonly FakeDriveServer _server = new();
    private MountInfo _mount = null!;
    private TestDevice _a = null!;

    public async Task InitializeAsync()
    {
        _mount = _server.CreateMount("shared");
        // No watcher: only the scan sees the change, as a delete and a create, so nothing pairs the move for the engine.
        _a = await TestDevice.StartAsync(_server, "a", adapterTweak: o => o.UseWatcher = false);
        await _a.AttachAsync(_mount);
    }

    public async Task DisposeAsync() => await _a.DisposeAsync();

    [Fact]
    public async Task Renaming_a_placeholder_keeps_the_node_and_uploads_nothing()
    {
        var content = TestDevice.Random(40_000);
        await _server.SeedFileAsync(_mount.Id, "c.txt", content);
        await TestDevice.EventuallyAsync(() => _a.Exists("c.txt"), "the placeholder", context: () => _a.Dump(_server, _mount.Id));
        var original = _server.Find(_mount.Id, "c.txt") ?? throw new InvalidOperationException();
        var commits = _server.Commits;

        File.Move(_a.PathOf("c.txt"), _a.PathOf("c2.txt"));

        await TestDevice.EventuallyAsync(() => _server.Find(_mount.Id, "c2.txt") is not null, "the new name on the server", context: () => _a.Dump(_server, _mount.Id));
        Assert.Equal(original.Id, _server.Find(_mount.Id, "c2.txt")?.Id);
        Assert.Null(_server.Find(_mount.Id, "c.txt"));
        Assert.Equal(content, _server.ReadFile(_mount.Id, "c2.txt"));
        Assert.Equal(commits, _server.Commits);
        Assert.Equal("placeholder", _a.StateOf("c2.txt"));
        await Task.Delay(1000);
        Assert.Equal(content, _server.ReadFile(_mount.Id, "c2.txt"));
        Assert.Equal("placeholder", _a.StateOf("c2.txt"));
        Assert.Equal(0, _a.LengthOf("c2.txt"));
    }

    [Fact]
    public async Task Moving_a_placeholder_into_another_folder_keeps_the_node()
    {
        var content = TestDevice.Random(5000);
        await _server.SeedFileAsync(_mount.Id, "c.txt", content);
        await TestDevice.EventuallyAsync(() => _a.Exists("c.txt"), "the placeholder", context: () => _a.Dump(_server, _mount.Id));
        var original = _server.Find(_mount.Id, "c.txt") ?? throw new InvalidOperationException();
        Directory.CreateDirectory(_a.PathOf("deep/er"));

        File.Move(_a.PathOf("c.txt"), _a.PathOf("deep/er/c.txt"));

        await TestDevice.EventuallyAsync(() => _server.Find(_mount.Id, "deep/er/c.txt") is not null, "the new place on the server", context: () => _a.Dump(_server, _mount.Id));
        Assert.Equal(original.Id, _server.Find(_mount.Id, "deep/er/c.txt")?.Id);
        Assert.Equal(content, _server.ReadFile(_mount.Id, "deep/er/c.txt"));
    }

    [Fact]
    public async Task Renaming_a_hydrated_file_keeps_the_node_and_uploads_nothing()
    {
        var content = TestDevice.Random(30_000);
        await _server.SeedFileAsync(_mount.Id, "h.txt", content);
        await TestDevice.EventuallyAsync(() => _a.Exists("h.txt"), "the placeholder", context: () => _a.Dump(_server, _mount.Id));
        await _a.Daemon.PullAsync(null, _a.PathOf("h.txt"), true, CancellationToken.None);
        var original = _server.Find(_mount.Id, "h.txt") ?? throw new InvalidOperationException();
        var commits = _server.Commits;

        File.Move(_a.PathOf("h.txt"), _a.PathOf("h2.txt"));

        await TestDevice.EventuallyAsync(() => _server.Find(_mount.Id, "h2.txt") is not null, "the new name on the server", context: () => _a.Dump(_server, _mount.Id));
        Assert.Equal(original.Id, _server.Find(_mount.Id, "h2.txt")?.Id);
        Assert.Equal(commits, _server.Commits);
        Assert.Equal(content, _a.Read("h2.txt"));
    }

    [Fact]
    public async Task A_placeholder_renamed_while_the_daemon_was_off_is_a_rename_when_it_starts_again()
    {
        var content = TestDevice.Random(8000);
        await _server.SeedFileAsync(_mount.Id, "off.txt", content);
        await TestDevice.EventuallyAsync(() => _a.Exists("off.txt"), "the placeholder", context: () => _a.Dump(_server, _mount.Id));
        var original = _server.Find(_mount.Id, "off.txt") ?? throw new InvalidOperationException();
        await _a.StopDaemonAsync();

        File.Move(_a.PathOf("off.txt"), _a.PathOf("on.txt"));
        await _a.StartDaemonAsync();
        await _a.Daemon.WaitUntilReadyAsync(CancellationToken.None);

        await TestDevice.EventuallyAsync(() => _server.Find(_mount.Id, "on.txt") is not null, "the new name on the server", context: () => _a.Dump(_server, _mount.Id));
        Assert.Equal(original.Id, _server.Find(_mount.Id, "on.txt")?.Id);
        Assert.Equal(content, _server.ReadFile(_mount.Id, "on.txt"));
        Assert.Null(_server.Find(_mount.Id, "off.txt"));
    }

    [Fact]
    public async Task Deleting_a_placeholder_deletes_the_node_and_nothing_is_uploaded()
    {
        await _server.SeedFileAsync(_mount.Id, "gone.txt", TestDevice.Random(900));
        await TestDevice.EventuallyAsync(() => _a.Exists("gone.txt"), "the placeholder", context: () => _a.Dump(_server, _mount.Id));
        var commits = _server.Commits;

        File.Delete(_a.PathOf("gone.txt"));

        await TestDevice.EventuallyAsync(() => _server.Find(_mount.Id, "gone.txt") is null, "the delete to reach the server", context: () => _a.Dump(_server, _mount.Id));
        Assert.Equal(commits, _server.Commits);
    }

    [Fact]
    public async Task A_new_empty_file_is_still_an_empty_file_and_is_uploaded_as_one()
    {
        await _server.SeedFileAsync(_mount.Id, "other.txt", TestDevice.Random(900));
        await TestDevice.EventuallyAsync(() => _a.Exists("other.txt"), "the placeholder", context: () => _a.Dump(_server, _mount.Id));

        _a.Write("empty.txt", []);

        await TestDevice.EventuallyAsync(() => _server.Find(_mount.Id, "empty.txt")?.Version?.Number == 1, "the empty file", context: () => _a.Dump(_server, _mount.Id));
        Assert.Empty(_server.ReadFile(_mount.Id, "empty.txt") ?? [1]);
        Assert.NotNull(_server.Find(_mount.Id, "other.txt"));
    }
}

public sealed class MovedBeforeTheFeedArrivesTests : IAsyncLifetime
{
    private readonly FakeDriveServer _server = new();
    private MountInfo _mount = null!;
    private TestDevice _a = null!;

    public async Task InitializeAsync()
    {
        _mount = _server.CreateMount("shared");
        // Nothing sees the local move until the daemon starts again, so the feed gets there first.
        _a = await TestDevice.StartAsync(_server, "a", adapterTweak: o =>
        {
            o.UseWatcher = false;
            o.ScanInterval = TimeSpan.FromHours(1);
        });
        await _a.AttachAsync(_mount);
    }

    public async Task DisposeAsync() => await _a.DisposeAsync();

    [Fact]
    public async Task A_new_version_arriving_for_a_placeholder_that_was_just_moved_does_not_put_a_second_placeholder_behind()
    {
        await _server.SeedFileAsync(_mount.Id, "c.txt", TestDevice.Random(900, seed: 1));
        await TestDevice.EventuallyAsync(() => _a.Exists("c.txt"), "the placeholder");
        var original = _server.Find(_mount.Id, "c.txt") ?? throw new InvalidOperationException();
        Directory.CreateDirectory(_a.PathOf("deep"));
        File.Move(_a.PathOf("c.txt"), _a.PathOf("deep/c.txt"));

        var newer = TestDevice.Random(1200, seed: 2);
        await _server.SeedFileAsync(_mount.Id, "c.txt", newer);
        await TestDevice.EventuallyAsync(
            () =>
            {
                try
                {
                    return _a.Daemon.GetStatus(null, _a.PathOf("c.txt")).Path?.Version == 2;
                }
                catch (Drive.Sync.Engine.SyncRequestException)
                {
                    return false;
                }
            },
            "the engine to take in version 2",
            context: () => _a.Dump(_server, _mount.Id) + " row-by-new-path: " + _a.StateOf("deep/c.txt"));

        Assert.False(File.Exists(_a.PathOf("c.txt")), "a placeholder was put back where the file used to be");
        await _a.StopDaemonAsync();
        await _a.StartDaemonAsync();
        await _a.Daemon.WaitUntilReadyAsync(CancellationToken.None);

        await TestDevice.EventuallyAsync(() => _server.Find(_mount.Id, "deep/c.txt") is not null, "the move to reach the server", context: () => _a.Dump(_server, _mount.Id));
        Assert.Equal(original.Id, _server.Find(_mount.Id, "deep/c.txt")?.Id);
        Assert.Equal(newer, _server.ReadFile(_mount.Id, "deep/c.txt"));
        Assert.Equal(2, _server.Find(_mount.Id, "deep/c.txt")?.Version?.Number);
        Assert.Null(_server.Find(_mount.Id, "c.txt"));
    }

    [Fact]
    public async Task A_new_version_arriving_for_a_placeholder_that_was_just_deleted_does_not_bring_it_back()
    {
        await _server.SeedFileAsync(_mount.Id, "d.txt", TestDevice.Random(900, seed: 1));
        await TestDevice.EventuallyAsync(() => _a.Exists("d.txt"), "the placeholder");
        File.Delete(_a.PathOf("d.txt"));

        await _server.SeedFileAsync(_mount.Id, "d.txt", TestDevice.Random(1200, seed: 2));
        await TestDevice.EventuallyAsync(
            () =>
            {
                try
                {
                    return _a.Daemon.GetStatus(null, _a.PathOf("d.txt")).Path?.Version == 2;
                }
                catch (Drive.Sync.Engine.SyncRequestException)
                {
                    return false;
                }
            },
            "the engine to take in version 2");

        Assert.False(File.Exists(_a.PathOf("d.txt")), "the deleted placeholder came back");
        await _a.StopDaemonAsync();
        await _a.StartDaemonAsync();
        await _a.Daemon.WaitUntilReadyAsync(CancellationToken.None);
        await TestDevice.EventuallyAsync(() => _server.Find(_mount.Id, "d.txt") is null, "the delete to reach the server");
    }
}

public sealed class RenameWithWatcherTests : IAsyncLifetime
{
    private readonly FakeDriveServer _server = new();
    private MountInfo _mount = null!;
    private TestDevice _a = null!;

    public async Task InitializeAsync()
    {
        _mount = _server.CreateMount("shared");
        _a = await TestDevice.StartAsync(_server, "a");
        await _a.AttachAsync(_mount);
    }

    public async Task DisposeAsync() => await _a.DisposeAsync();

    [Fact]
    public async Task Renaming_a_placeholder_keeps_the_node_with_the_watcher_on_too()
    {
        var content = TestDevice.Random(2000);
        await _server.SeedFileAsync(_mount.Id, "c.txt", content);
        await TestDevice.EventuallyAsync(() => _a.Exists("c.txt"), "the placeholder", context: () => _a.Dump(_server, _mount.Id));
        var original = _server.Find(_mount.Id, "c.txt") ?? throw new InvalidOperationException();

        File.Move(_a.PathOf("c.txt"), _a.PathOf("c2.txt"));

        await TestDevice.EventuallyAsync(() => _server.Find(_mount.Id, "c2.txt") is not null, "the new name on the server", context: () => _a.Dump(_server, _mount.Id));
        Assert.Equal(original.Id, _server.Find(_mount.Id, "c2.txt")?.Id);
        Assert.Equal(content, _server.ReadFile(_mount.Id, "c2.txt"));
    }
}

public sealed class RenameCycleTests
{
    [Fact]
    public async Task A_rename_waiting_to_reach_the_server_is_not_undone_by_the_late_news_of_the_files_creation()
    {
        var server = new FakeDriveServer();
        var mount = server.CreateMount("late-feed");
        await using var a = await TestDevice.StartAsync(server, "a");

        // a's feed is held from the start, so the change that says the file was created under its first name reaches a
        // only after the user has renamed it; on a slow machine the feed can trail the upload by that much.
        var feed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        server.Hook = async (who, call, ct) =>
        {
            if (who == a.Id && call == "GetChangesAsync")
            {
                await feed.Task.WaitAsync(ct);
            }
        };
        await a.AttachAsync(mount);
        var content = TestDevice.Random(700, seed: 3);
        a.Write("first.txt", content);
        await TestDevice.EventuallyAsync(
            () => server.Find(mount.Id, "first.txt")?.Version?.Number == 1 && a.StateOf("first.txt") == "hot", "the upload");
        var node = server.Find(mount.Id, "first.txt")?.Id ?? throw new InvalidOperationException("The file is not on the server.");

        var engine = a.Daemon.EngineFor(mount.Id.ToString());
        var go = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        engine.Steps = (step, ct) => step == "rename:start" ? go.Task.WaitAsync(ct) : Task.CompletedTask;
        File.Move(a.PathOf("first.txt"), a.PathOf("second.txt"));
        await TestDevice.EventuallyAsync(() => a.StateOf("second.txt") == "hot" && a.StateOf("first.txt") == "none", "the rename to be noted");

        feed.SetResult();
        await TestDevice.EventuallyAsync(
            () => a.Daemon.GetStatus(null, null).Mounts[0].Cursor == server.HeadSeq(mount.Id), "a's feed to reach the head");

        Assert.Equal("hot", a.StateOf("second.txt"));
        Assert.Equal("none", a.StateOf("first.txt"));
        Assert.Equal(content, a.Read("second.txt"));
        Assert.False(a.Exists("first.txt"));

        go.SetResult();
        var other = server.CreateClient(Drive.Contracts.DeviceId.New());
        await TestDevice.EventuallyAsync(
            async () => (await other.GetNodeAsync(node, CancellationToken.None)).Name == "second.txt", "the rename on the server");
        Assert.Equal(content, server.ReadFile(mount.Id, "second.txt"));
    }

    [Fact]
    public async Task Swapping_two_names_through_a_third_reaches_the_server_instead_of_waiting_for_ever()
    {
        var server = new FakeDriveServer();
        var mount = server.CreateMount("swap");
        await using var a = await TestDevice.StartAsync(server, "a");
        await a.AttachAsync(mount);
        var first = TestDevice.Random(500, seed: 1);
        var second = TestDevice.Random(600, seed: 2);
        a.Write("a.txt", first);
        a.Write("b.txt", second);
        await TestDevice.EventuallyAsync(
            () => server.Find(mount.Id, "a.txt")?.Version?.Number == 1 && server.Find(mount.Id, "b.txt")?.Version?.Number == 1
                && a.Daemon.GetStatus(null, null).Mounts[0].QueueDepth == 0,
            "both uploaded");
        var nodeA = server.Find(mount.Id, "a.txt")!.Id;
        var nodeB = server.Find(mount.Id, "b.txt")!.Id;

        // The renames reach the server only once all three local steps are in: a -> t, b -> a, t -> b.
        var engine = a.Daemon.EngineFor(mount.Id.ToString());
        var go = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        engine.Steps = (step, ct) => step == "rename:start" ? go.Task.WaitAsync(ct) : Task.CompletedTask;
        // Each step is noted before the next is made, as when a person or a tool works at an ordinary pace.
        File.Move(a.PathOf("a.txt"), a.PathOf("t.txt"));
        await TestDevice.EventuallyAsync(() => a.StateOf("t.txt") == "hot" && a.StateOf("a.txt") == "none", "a -> t to be noted");
        File.Move(a.PathOf("b.txt"), a.PathOf("a.txt"));
        await TestDevice.EventuallyAsync(() => a.StateOf("a.txt") == "hot" && a.StateOf("b.txt") == "none", "b -> a to be noted");
        File.Move(a.PathOf("t.txt"), a.PathOf("b.txt"));
        await TestDevice.EventuallyAsync(() => a.StateOf("b.txt") == "hot" && a.StateOf("t.txt") == "none", "t -> b to be noted");
        go.SetResult();

        var other = server.CreateClient(Drive.Contracts.DeviceId.New());
        await TestDevice.EventuallyAsync(
            async () => (await other.GetNodeAsync(nodeA, CancellationToken.None)).Name == "b.txt"
                && (await other.GetNodeAsync(nodeB, CancellationToken.None)).Name == "a.txt",
            "the swap on the server");
        Assert.Equal(first, server.ReadFile(mount.Id, "b.txt"));
        Assert.Equal(second, server.ReadFile(mount.Id, "a.txt"));
        Assert.Equal(first, a.Read("b.txt"));
        Assert.Equal(second, a.Read("a.txt"));
        Assert.DoesNotContain(server.AllPaths(mount.Id), p => p.Contains("moving", StringComparison.Ordinal));
    }
}

/// <summary>
/// A rename made here that is still on its way meets a move of the same file by another device: the file follows the
/// server's folder under the user's name, and nothing is deleted, whether the move arrives on the feed or in a listing.
/// </summary>
public sealed class RenameAgainstRemoteMoveTests
{
    private sealed class Setup(FakeDriveServer server, MountInfo mount, TestDevice a, Drive.Contracts.NodeId file, byte[] content) : IAsyncDisposable
    {
        private int _holdFeed;

        private int _heldPolls;

        public FakeDriveServer Server { get; } = server;

        public MountInfo Mount { get; } = mount;

        public TestDevice A { get; } = a;

        public Drive.Contracts.NodeId File { get; set; } = file;

        public byte[] Content { get; } = content;

        public TaskCompletionSource Go { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public FakeDriveApi Other { get; } = server.CreateClient(Drive.Contracts.DeviceId.New());

        public bool HoldFeed
        {
            get => Volatile.Read(ref _holdFeed) == 1;
            set => Volatile.Write(ref _holdFeed, value ? 1 : 0);
        }

        /// <summary>How many of a's feed reads have been held: once one has, no read already under way can deliver what follows.</summary>
        public int HeldPolls => Volatile.Read(ref _heldPolls);

        public void NoteHeldPoll() => Interlocked.Increment(ref _heldPolls);

        public async Task HoldFeedAsync()
        {
            HoldFeed = true;
            await TestDevice.EventuallyAsync(() => HeldPolls > 0, "a's feed to be held");
        }

        public ValueTask DisposeAsync() => A.DisposeAsync();
    }

    /// <summary>a has a clean <c>A/first.txt</c> and a folder <c>C</c>; its server renames wait for <c>Go</c>, and its feed can be held.</summary>
    private static async Task<Setup> StartAsync()
    {
        var server = new FakeDriveServer();
        var mount = server.CreateMount("moves");
        var a = await TestDevice.StartAsync(server, "a");
        var s = new Setup(server, mount, a, default, TestDevice.Random(900, seed: 4));
        server.Hook = async (who, call, ct) =>
        {
            if (who == a.Id && call == "GetChangesAsync" && s.HoldFeed)
            {
                s.NoteHeldPoll();
                while (s.HoldFeed)
                {
                    await Task.Delay(20, ct);
                }
            }
        };
        await a.AttachAsync(mount);
        Directory.CreateDirectory(a.PathOf("C"));
        a.Write("A/first.txt", s.Content);
        await TestDevice.EventuallyAsync(
            () => server.Find(mount.Id, "A/first.txt")?.Version?.Number == 1 && server.Find(mount.Id, "C") is not null
                && a.StateOf("A/first.txt") == "hot" && a.Daemon.GetStatus(null, null).Mounts[0].QueueDepth == 0
                && a.Daemon.GetStatus(null, null).Mounts[0].Cursor == server.HeadSeq(mount.Id),
            "the file and folders on the server and a settled");
        s.File = server.Find(mount.Id, "A/first.txt")?.Id ?? throw new InvalidOperationException("The file is not on the server.");
        a.Daemon.EngineFor(mount.Id.ToString()).Steps = (step, ct) => step == "rename:start" ? s.Go.Task.WaitAsync(ct) : Task.CompletedTask;
        return s;
    }

    /// <summary>Another device makes <c>B</c>, moves the file there under its server name, and deletes the emptied <c>A</c>.</summary>
    private static async Task MoveToBAndDeleteAAsync(Setup s)
    {
        var b = await s.Other.CreateNodeAsync(
            s.Mount.Id, new CreateNodeRequest(Drive.Contracts.NodeId.New(), s.Mount.RootNodeId, "B", NodeKind.Folder), CancellationToken.None);
        await s.Other.UpdateNodeAsync(s.File, new UpdateNodeRequest("first.txt", b.Id), CancellationToken.None);
        await s.Other.DeleteSeeingEverythingAsync(s.Server.Find(s.Mount.Id, "A")?.Id ?? throw new InvalidOperationException("A is gone already."));
    }

    private static Task ReadToHeadAsync(Setup s) =>
        TestDevice.EventuallyAsync(
            () => s.A.Daemon.GetStatus(null, null).Mounts[0].Cursor == s.Server.HeadSeq(s.Mount.Id), "a to read up to the head");

    private static async Task AssertKeptUnderBAsync(Setup s, int deletesBefore)
    {
        await ReadToHeadAsync(s);
        Assert.Equal("hot", s.A.StateOf("B/second.txt"));
        Assert.Equal(s.Content, s.A.Read("B/second.txt"));
        Assert.False(s.A.Exists("A"));
        Assert.Equal("none", s.A.StateOf("B/first.txt"));

        s.Go.SetResult();
        await TestDevice.EventuallyAsync(() => s.Server.Find(s.Mount.Id, "B/second.txt")?.Id == s.File, "the user's name on the server, in B");
        Assert.Equal(s.Content, s.Server.ReadFile(s.Mount.Id, "B/second.txt"));
        Assert.Equal(s.Content, s.A.Read("B/second.txt"));
        Assert.Equal(deletesBefore, s.Server.CallCount("DeleteNodeAsync"));
    }

    private static async Task RenameLocallyAsync(Setup s, string from, string to)
    {
        File.Move(s.A.PathOf(from), s.A.PathOf(to));
        await TestDevice.EventuallyAsync(() => s.A.StateOf(to) == "hot" && s.A.StateOf(from) == "none", $"{from} -> {to} to be noted");
    }

    [Fact]
    public async Task A_listing_that_finds_the_file_moved_and_its_old_folder_gone_keeps_it_under_the_users_name()
    {
        await using var s = await StartAsync();
        await s.HoldFeedAsync();
        await RenameLocallyAsync(s, "A/first.txt", "A/second.txt");

        await MoveToBAndDeleteAAsync(s);
        // The feed no longer holds those changes, so a lists the tree again instead of reading them.
        s.Server.PruneChanges(s.Mount.Id, s.Server.HeadSeq(s.Mount.Id));
        var deletes = s.Server.CallCount("DeleteNodeAsync");
        s.HoldFeed = false;

        await AssertKeptUnderBAsync(s, deletes);
    }

    [Fact]
    public async Task A_move_read_from_the_feed_with_its_old_folder_deleted_keeps_the_file_under_the_users_name()
    {
        await using var s = await StartAsync();
        await s.HoldFeedAsync();
        await RenameLocallyAsync(s, "A/first.txt", "A/second.txt");

        await MoveToBAndDeleteAAsync(s);
        var deletes = s.Server.CallCount("DeleteNodeAsync");
        s.HoldFeed = false;

        await AssertKeptUnderBAsync(s, deletes);
    }

    [Fact]
    public async Task The_users_own_move_to_another_folder_wins_over_another_devices_move()
    {
        await using var s = await StartAsync();
        await s.HoldFeedAsync();
        await RenameLocallyAsync(s, "A/first.txt", "C/first.txt");

        await MoveToBAndDeleteAAsync(s);
        var deletes = s.Server.CallCount("DeleteNodeAsync");
        s.HoldFeed = false;
        await ReadToHeadAsync(s);
        Assert.Equal("hot", s.A.StateOf("C/first.txt"));
        Assert.Equal("none", s.A.StateOf("B/first.txt"));

        s.Go.SetResult();
        await TestDevice.EventuallyAsync(() => s.Server.Find(s.Mount.Id, "C/first.txt")?.Id == s.File, "the user's move on the server");
        Assert.Equal(s.Content, s.A.Read("C/first.txt"));
        Assert.Equal(deletes, s.Server.CallCount("DeleteNodeAsync"));
    }

    [Fact]
    public async Task A_feed_that_deletes_the_users_target_folder_keeps_the_file_where_the_server_has_it()
    {
        await using var s = await StartAsync();
        await s.HoldFeedAsync();
        await RenameLocallyAsync(s, "A/first.txt", "C/first.txt");

        await MoveToBAndDeleteAAsync(s);
        await s.Other.DeleteSeeingEverythingAsync(s.Server.Find(s.Mount.Id, "C")?.Id ?? throw new InvalidOperationException("C is gone already."));
        var deletes = s.Server.CallCount("DeleteNodeAsync");
        s.HoldFeed = false;
        await ReadToHeadAsync(s);
        Assert.Equal("hot", s.A.StateOf("B/first.txt"));
        Assert.Equal(s.Content, s.A.Read("B/first.txt"));
        Assert.False(s.A.Exists("C"));

        s.Go.SetResult();
        await TestDevice.EventuallyAsync(() => s.Server.Find(s.Mount.Id, "B/first.txt")?.Id == s.File, "the file still in B on the server");
        Assert.Equal(deletes, s.Server.CallCount("DeleteNodeAsync"));
    }

    [Fact]
    public async Task A_listing_that_finds_the_users_target_folder_deleted_keeps_the_file_where_the_server_has_it()
    {
        await using var s = await StartAsync();
        await s.HoldFeedAsync();
        await RenameLocallyAsync(s, "A/first.txt", "C/first.txt");

        await MoveToBAndDeleteAAsync(s);
        await s.Other.DeleteSeeingEverythingAsync(s.Server.Find(s.Mount.Id, "C")?.Id ?? throw new InvalidOperationException("C is gone already."));
        s.Server.PruneChanges(s.Mount.Id, s.Server.HeadSeq(s.Mount.Id));
        var deletes = s.Server.CallCount("DeleteNodeAsync");
        s.HoldFeed = false;
        await ReadToHeadAsync(s);
        Assert.Equal("hot", s.A.StateOf("B/first.txt"));
        Assert.Equal(s.Content, s.A.Read("B/first.txt"));
        Assert.False(s.A.Exists("C"));

        s.Go.SetResult();
        await TestDevice.EventuallyAsync(() => s.Server.Find(s.Mount.Id, "B/first.txt")?.Id == s.File, "the file still in B on the server");
        Assert.Equal(deletes, s.Server.CallCount("DeleteNodeAsync"));
    }
}
