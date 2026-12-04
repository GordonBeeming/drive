using Drive.Contracts;
using Drive.Contracts.Mounts;
using Drive.Contracts.Nodes;
using Drive.Sync.Rules;
using Drive.Sync.Tests.Fakes;

namespace Drive.Sync.Tests;

/// <summary>Server nodes the rules ignore are recorded but never shown; their empty paths are never deletions.</summary>
public sealed class IgnoredNodesTests : IAsyncLifetime
{
    private readonly FakeDriveServer _server = new();
    private MountInfo _mount = null!;
    private TestDevice _a = null!;
    private int _deletes;

    public async Task InitializeAsync()
    {
        _mount = _server.CreateMount("ignored");
        _server.Hook = (_, call, _) =>
        {
            if (call == "DeleteNodeAsync")
            {
                Interlocked.Increment(ref _deletes);
            }

            return Task.CompletedTask;
        };
        _a = await TestDevice.StartAsync(_server, "a");
    }

    public async Task DisposeAsync() => await _a.DisposeAsync();

    private static RuleSet IgnoringAlso(params string[] globs) =>
        new(IgnoreGlobs: [.. RuleSet.Defaults.IgnoreGlobs ?? [], .. globs]);

    private bool OnServer(string path) => _server.Find(_mount.Id, path) is not null;

    private async Task RestartAndSettleAsync()
    {
        await _a.RestartAsync();
        await TestDevice.EventuallyAsync(() => _a.Daemon.GetStatus(null, null).Mounts[0].QueueDepth == 0, "the queue to drain after the restart");
    }

    [Fact]
    public async Task Files_that_were_ignored_from_the_start_appear_when_the_rule_goes_and_are_never_deleted()
    {
        await _server.SeedFileAsync(_mount.Id, "logs/a.txt", TestDevice.Random(300, seed: 1));
        await _server.SeedFileAsync(_mount.Id, "logs/b.txt", TestDevice.Random(300, seed: 2));
        await _server.SeedFileAsync(_mount.Id, "keep.txt", TestDevice.Random(300, seed: 3));
        await _a.AttachAsync(_mount, IgnoringAlso("logs/"));
        Assert.False(_a.Exists("logs/a.txt"));

        _a.Daemon.SetRules(_mount.Id.ToString(), new RuleSet(IgnoreGlobs: RuleSet.Defaults.IgnoreGlobs));
        await TestDevice.EventuallyAsync(() => _a.StateOf("logs/a.txt") == "placeholder" && _a.StateOf("logs/b.txt") == "placeholder", "the files to appear");

        await RestartAndSettleAsync();
        Assert.True(OnServer("logs/a.txt") && OnServer("logs/b.txt") && OnServer("keep.txt"));
        Assert.Equal(0, Volatile.Read(ref _deletes));
        Assert.Equal("placeholder", _a.StateOf("logs/a.txt"));
    }

    [Fact]
    public async Task A_folder_another_device_moves_out_of_an_ignored_path_appears_with_everything_in_it()
    {
        await _server.SeedFileAsync(_mount.Id, "hidden/d/one.txt", TestDevice.Random(300, seed: 4));
        await _server.SeedFileAsync(_mount.Id, "hidden/d/sub/two.txt", TestDevice.Random(300, seed: 5));
        await _server.SeedFileAsync(_mount.Id, "shown/keep.txt", TestDevice.Random(300, seed: 6));
        await _a.AttachAsync(_mount, IgnoringAlso("hidden/"));
        var d = _server.Find(_mount.Id, "hidden/d") ?? throw new InvalidOperationException();
        var shown = _server.Find(_mount.Id, "shown") ?? throw new InvalidOperationException();
        var other = _server.CreateClient(DeviceId.New());

        await other.UpdateNodeAsync(d.Id, new UpdateNodeRequest("d", shown.Id), CancellationToken.None);

        await TestDevice.EventuallyAsync(
            () => _a.StateOf("shown/d/one.txt") == "placeholder" && _a.StateOf("shown/d/sub/two.txt") == "placeholder", "the moved folder's contents to appear");
        await RestartAndSettleAsync();
        Assert.True(OnServer("shown/d/one.txt") && OnServer("shown/d/sub/two.txt"));
        Assert.Equal(0, Volatile.Read(ref _deletes));
    }

    [Fact]
    public async Task A_folder_another_device_moves_into_an_ignored_path_keeps_its_files_and_nothing_is_uploaded_or_deleted()
    {
        await _server.SeedFileAsync(_mount.Id, "work/d/one.txt", TestDevice.Random(300, seed: 7));
        await _server.SeedFileAsync(_mount.Id, "work/d/two.txt", TestDevice.Random(300, seed: 8));
        await _a.AttachAsync(_mount, IgnoringAlso("archive/"));
        await _server.SeedFileAsync(_mount.Id, "archive/marker.txt", TestDevice.Random(100, seed: 9));
        await TestDevice.EventuallyAsync(() => _a.StateOf("work/d/two.txt") == "placeholder", "the files");
        var d = _server.Find(_mount.Id, "work/d") ?? throw new InvalidOperationException();
        var archive = _server.Find(_mount.Id, "archive") ?? throw new InvalidOperationException();
        var paths = _server.AllPaths(_mount.Id).Count;
        var other = _server.CreateClient(DeviceId.New());

        await other.UpdateNodeAsync(d.Id, new UpdateNodeRequest("d", archive.Id), CancellationToken.None);

        await TestDevice.EventuallyAsync(() => _a.StateOf("work/d") == "none", "the move to be applied");
        await RestartAndSettleAsync();
        Assert.False(_a.Exists("work/d/one.txt"));
        Assert.Equal(paths, _server.AllPaths(_mount.Id).Count);
        Assert.True(OnServer("archive/d/one.txt") && OnServer("archive/d/two.txt"));
        Assert.Equal(0, Volatile.Read(ref _deletes));
    }

    [Fact]
    public async Task Ignoring_files_that_are_on_disk_deletes_nothing_here_or_on_the_server()
    {
        await _a.AttachAsync(_mount);
        _a.Write("tmp/x.txt", TestDevice.Random(300, seed: 10));
        await TestDevice.EventuallyAsync(() => _server.Find(_mount.Id, "tmp/x.txt")?.Version?.Number == 1, "the upload");

        _a.Daemon.SetRules(_mount.Id.ToString(), IgnoringAlso("tmp/"));
        await RestartAndSettleAsync();

        Assert.True(_a.Exists("tmp/x.txt"));
        Assert.True(OnServer("tmp/x.txt"));
        Assert.Equal(0, Volatile.Read(ref _deletes));
    }
}
