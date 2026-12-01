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
