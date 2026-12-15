using System.Collections.Concurrent;
using Drive.Contracts.Mounts;
using Drive.Sync.Platform;
using Drive.Sync.Tests.Fakes;

namespace Drive.Sync.Tests;

/// <summary>A file another device is still uploading is not shown here until its first version has committed.</summary>
public sealed class FirstVersionTests : IAsyncLifetime
{
    private readonly FakeDriveServer _server = new();
    private readonly ConcurrentQueue<(string Method, string Path)> _calls = new();
    private MountInfo _mount = null!;
    private TestDevice _d = null!;

    public async Task InitializeAsync()
    {
        _mount = _server.CreateMount("shared");
        _d = await TestDevice.StartAsync(_server, "d");
        _d.BeforeAdapterCall = (method, path, _) =>
        {
            _calls.Enqueue((method, path));
            return Task.CompletedTask;
        };
        await _d.AttachAsync(_mount);
        await _d.Daemon.WaitUntilReadyAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));
    }

    public async Task DisposeAsync() => await _d.DisposeAsync();

    private int Calls(string method, string path) => _calls.Count(c => c.Method == method && c.Path == path);

    /// <summary>The feed is applied in order, so once a file committed after the change under test is here, that change has been applied.</summary>
    private async Task AfterFeedCaughtUpAsync()
    {
        var marker = "marker-" + Guid.NewGuid().ToString("N")[..6];
        await _server.SeedFileAsync(_mount.Id, marker, TestDevice.Random(100));
        await TestDevice.EventuallyAsync(() => _d.Exists(marker), "the marker file, which follows the change under test");
    }

    [Fact]
    public async Task A_file_with_no_committed_version_is_not_put_on_disk()
    {
        _server.SeedUncommittedFile(_mount.Id, "new.bin");

        await AfterFeedCaughtUpAsync();

        Assert.False(_d.Exists("new.bin"));
        Assert.Equal(0, Calls("MaterializePlaceholderAsync", "new.bin"));
    }

    [Fact]
    public async Task Its_first_commit_shows_it_once_with_the_real_size_and_version()
    {
        _server.SeedUncommittedFile(_mount.Id, "new.bin");
        await AfterFeedCaughtUpAsync();

        var content = TestDevice.Random(40_000);
        await _server.SeedFileAsync(_mount.Id, "new.bin", content);
        await TestDevice.EventuallyAsync(() => _d.Exists("new.bin"), "the file after its first commit");

        await _d.EventuallyStateAsync("new.bin", "placeholder");
        var status = _d.Daemon.GetStatus(null, _d.PathOf("new.bin")).Path;
        Assert.Equal(content.Length, status?.Size);
        Assert.Equal(1, status?.Version);
        Assert.Equal(1, Calls("MaterializePlaceholderAsync", "new.bin"));
        Assert.Equal(0, Calls("UpdatePlaceholderAsync", "new.bin"));
    }

    [Fact]
    public async Task A_rename_before_the_first_commit_shows_the_file_under_its_new_name()
    {
        _server.SeedUncommittedFile(_mount.Id, "old.bin");
        _server.RenameNode(_mount.Id, "old.bin", "renamed.bin");
        await AfterFeedCaughtUpAsync();

        await _server.SeedFileAsync(_mount.Id, "renamed.bin", TestDevice.Random(5_000));
        await TestDevice.EventuallyAsync(() => _d.Exists("renamed.bin"), "the renamed file");

        Assert.False(_d.Exists("old.bin"));
        Assert.Equal(0, Calls("MaterializePlaceholderAsync", "old.bin"));
        Assert.Equal(0, Calls("MoveAsync", "old.bin"));
    }

    [Fact]
    public async Task A_move_into_another_folder_before_the_first_commit_shows_the_file_there()
    {
        _server.SeedUncommittedFile(_mount.Id, "loose.bin");
        _server.RenameNode(_mount.Id, "loose.bin", "dir/loose.bin");
        await AfterFeedCaughtUpAsync();
        Assert.True(_d.Exists("dir"));
        Assert.False(_d.Exists("dir/loose.bin"));

        await _server.SeedFileAsync(_mount.Id, "dir/loose.bin", TestDevice.Random(5_000));

        await TestDevice.EventuallyAsync(() => _d.Exists("dir/loose.bin"), "the moved file");
        Assert.False(_d.Exists("loose.bin"));
    }

    [Fact]
    public async Task A_delete_before_the_first_commit_removes_nothing_and_leaves_no_error()
    {
        _server.SeedUncommittedFile(_mount.Id, "gone.bin");
        await AfterFeedCaughtUpAsync();
        _server.DeleteNode(_mount.Id, "gone.bin");

        await AfterFeedCaughtUpAsync();

        Assert.False(_d.Exists("gone.bin"));
        Assert.Equal(0, Calls("RemoveAsync", "gone.bin"));
        Assert.Equal("none", _d.StateOf("gone.bin"));
        var mount = _d.Daemon.GetStatus(null, null).Mounts[0];
        Assert.Null(mount.Error);
        Assert.Empty(mount.Failed);
    }

    [Fact]
    public async Task A_file_whose_maker_never_commits_stays_hidden_and_is_not_deleted_from_the_server()
    {
        _server.SeedUncommittedFile(_mount.Id, "stuck.bin");
        await AfterFeedCaughtUpAsync();

        // A full scan of the local tree runs at every start: a missing path must not read as the user deleting it.
        await _d.RestartAsync();
        await AfterFeedCaughtUpAsync();

        Assert.False(_d.Exists("stuck.bin"));
        Assert.NotNull(_server.Find(_mount.Id, "stuck.bin"));
        Assert.Equal(0, Calls("MaterializePlaceholderAsync", "stuck.bin"));
    }

    [Fact]
    public async Task A_file_hidden_when_the_daemon_stops_is_shown_by_its_first_commit_after_the_restart()
    {
        _server.SeedUncommittedFile(_mount.Id, "across.bin");
        await AfterFeedCaughtUpAsync();
        await _d.RestartAsync();
        Assert.False(_d.Exists("across.bin"));

        var content = TestDevice.Random(12_000);
        await _server.SeedFileAsync(_mount.Id, "across.bin", content);

        await TestDevice.EventuallyAsync(() => _d.Exists("across.bin"), "the file after the restart");
        await _d.EventuallyStateAsync("across.bin", "placeholder");
        Assert.Equal(content.Length, _d.Daemon.GetStatus(null, _d.PathOf("across.bin")).Path?.Size);
        Assert.Equal(1, Calls("MaterializePlaceholderAsync", "across.bin"));
    }

    [Fact]
    public async Task A_first_version_committed_while_the_daemon_was_stopped_shows_the_file_at_the_next_start()
    {
        _server.SeedUncommittedFile(_mount.Id, "missed.bin");
        await AfterFeedCaughtUpAsync();
        await _d.StopDaemonAsync();
        await _server.SeedFileAsync(_mount.Id, "missed.bin", TestDevice.Random(3_000));

        await _d.StartDaemonAsync();

        await TestDevice.EventuallyAsync(() => _d.Exists("missed.bin"), "the file after the start");
        Assert.Equal(1, Calls("MaterializePlaceholderAsync", "missed.bin"));
    }

    [Fact]
    public async Task A_committed_empty_file_is_shown()
    {
        await _server.SeedFileAsync(_mount.Id, "empty.txt", []);

        await TestDevice.EventuallyAsync(() => _d.Exists("empty.txt"), "the empty file");

        Assert.Equal(1, _d.Daemon.GetStatus(null, _d.PathOf("empty.txt")).Path?.Version);
        Assert.Equal(0, _d.LengthOf("empty.txt"));
    }

    [Fact]
    public async Task A_folder_is_shown_at_once_and_the_file_under_it_waits_for_its_first_version()
    {
        _server.SeedUncommittedFile(_mount.Id, "fresh/inside.bin");

        await TestDevice.EventuallyAsync(() => _d.Exists("fresh"), "the new folder");
        await AfterFeedCaughtUpAsync();
        Assert.False(_d.Exists("fresh/inside.bin"));

        await _server.SeedFileAsync(_mount.Id, "fresh/inside.bin", TestDevice.Random(2_000));

        await TestDevice.EventuallyAsync(() => _d.Exists("fresh/inside.bin"), "the file inside the folder");
    }

    [Fact]
    public async Task The_device_that_creates_a_file_is_not_given_a_placeholder_for_it()
    {
        var content = TestDevice.Random(30_000);
        _d.Write("mine.bin", content);

        await TestDevice.EventuallyAsync(() => _server.Find(_mount.Id, "mine.bin")?.Version?.Number == 1, "the upload");
        await _d.EventuallyStateAsync("mine.bin", "hot");

        Assert.Equal(content, _d.Read("mine.bin"));
        Assert.Equal(0, Calls("MaterializePlaceholderAsync", "mine.bin"));
        Assert.Equal(0, Calls("UpdatePlaceholderAsync", "mine.bin"));
    }

    [Fact]
    public async Task A_first_show_that_fails_is_done_again_when_the_feed_brings_the_same_change()
    {
        var failed = 0;
        _d.BeforeAdapterCall = (method, path, _) =>
        {
            _calls.Enqueue((method, path));
            return method == "MaterializePlaceholderAsync" && path == "flaky.bin" && Interlocked.Exchange(ref failed, 1) == 0
                ? throw new IOException("The folder is busy.")
                : Task.CompletedTask;
        };
        _server.SeedUncommittedFile(_mount.Id, "flaky.bin");
        await AfterFeedCaughtUpAsync();

        var content = TestDevice.Random(9_000);
        await _server.SeedFileAsync(_mount.Id, "flaky.bin", content);

        await TestDevice.EventuallyAsync(() => _d.Exists("flaky.bin"), "the file after the retry");
        await _d.EventuallyStateAsync("flaky.bin", "placeholder");
        Assert.Equal(1, failed);
        Assert.Equal(2, Calls("MaterializePlaceholderAsync", "flaky.bin"));
        Assert.Equal(content.Length, _d.Daemon.GetStatus(null, _d.PathOf("flaky.bin")).Path?.Size);
        Assert.Single(Directory.GetFiles(_d.Root, "flaky.bin"));
    }

    [Fact]
    public async Task A_file_held_back_by_a_name_clash_at_its_first_commit_follows_a_remote_rename_and_delete_once_it_is_shown()
    {
        await _server.SeedFileAsync(_mount.Id, "Twin.md", TestDevice.Random(500, 1));
        await TestDevice.EventuallyAsync(() => _d.Exists("Twin.md"), "the first of the twins");
        if (!File.Exists(_d.PathOf("tWIN.md")))
        {
            // A file system that tells the names apart never holds one back.
            return;
        }

        _server.SeedUncommittedFile(_mount.Id, "TWIN.md");
        await AfterFeedCaughtUpAsync();
        await _server.SeedFileAsync(_mount.Id, "TWIN.md", TestDevice.Random(700, 2));
        await _d.EventuallyStateAsync("TWIN.md", "collided");

        _server.DeleteNode(_mount.Id, "Twin.md");
        await _d.EventuallyStateAsync("TWIN.md", "placeholder");
        await TestDevice.EventuallyAsync(() => Directory.GetFiles(_d.Root, "*.md").Length == 1, "the held-back file on disk");

        _server.RenameNode(_mount.Id, "TWIN.md", "moved.md");
        await TestDevice.EventuallyAsync(() => File.Exists(_d.PathOf("moved.md")) && !File.Exists(_d.PathOf("TWIN.md")), "the shown file to follow the rename");

        _server.DeleteNode(_mount.Id, "moved.md");
        await TestDevice.EventuallyAsync(() => !File.Exists(_d.PathOf("moved.md")), "the shown file to follow the delete");
    }
}
