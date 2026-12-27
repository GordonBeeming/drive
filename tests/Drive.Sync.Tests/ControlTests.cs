using Drive.Contracts.Mounts;
using Drive.Sync.Control;
using Drive.Sync.Rules;
using Drive.Sync.Tests.Fakes;

namespace Drive.Sync.Tests;

public sealed class ControlTests : IAsyncLifetime
{
    private readonly FakeDriveServer _server = new();
    private MountInfo _mount = null!;
    private TestDevice _device = null!;
    private DaemonControlClient _client = null!;

    public async Task InitializeAsync()
    {
        _mount = _server.CreateMount("proj");
        _device = await TestDevice.StartAsync(_server, "dev");
        _client = await DaemonControlClient.ConnectAsync(_device.Daemon.ControlSocketPath, CancellationToken.None);
    }

    public async Task DisposeAsync()
    {
        await _client.DisposeAsync();
        await _device.DisposeAsync();
    }

    [Fact]
    public async Task The_socket_is_private_to_its_owner()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(_device.Daemon.ControlSocketPath));
        Assert.Equal(
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
            File.GetUnixFileMode(_device.StateDirectory));
        await Task.CompletedTask;
    }

    [Fact]
    public async Task Attach_status_pull_evict_rules_and_detach_round_trip_over_the_socket()
    {
        var content = TestDevice.Random(300_000);
        await _server.SeedFileAsync(_mount.Id, "src/main.cs", content);
        await _server.SeedFileAsync(_mount.Id, "src/util.cs", TestDevice.Random(1000));
        await _server.SeedFileAsync(_mount.Id, "proj.sln", TestDevice.Random(100));

        var attached = await _client.AttachAsync("proj", _device.Root, null, CancellationToken.None);
        Assert.Equal(_mount.Id, attached.MountId);

        var status = await _client.StatusAsync(null, null, CancellationToken.None);
        Assert.Equal("dev", status.DeviceName);
        var mountStatus = Assert.Single(status.Mounts);
        Assert.Equal("ready", mountStatus.State);
        Assert.Equal(3, mountStatus.FileStates["placeholder"]);
        Assert.Equal(301100, mountStatus.CloudOnlyBytes);
        Assert.Equal(0, mountStatus.LocalBytes);

        var pathStatus = await _client.StatusAsync(_device.PathOf("src/main.cs"), null, CancellationToken.None);
        Assert.Equal("placeholder", pathStatus.Path?.State);

        var pull = await _client.PullAsync(_device.PathOf("src/main.cs"), null, wait: true, CancellationToken.None);
        Assert.True(pull.Hydrated);
        Assert.Equal(content, _device.Read("src/main.cs"));
        await TestDevice.EventuallyAsync(
            async () => (await _client.StatusAsync(null, "proj", CancellationToken.None)).Mounts[0].FileStates["hot"] == 3, "the project to be pulled");

        var evict = await _client.EvictAsync(_device.PathOf("src"), null, CancellationToken.None);
        Assert.Equal(2, evict.Evicted);
        var mixed = Assert.Single((await _client.StatusAsync(null, "proj", CancellationToken.None)).Mounts);
        Assert.Equal(301000, mixed.CloudOnlyBytes);
        Assert.Equal(100, mixed.LocalBytes);
        Assert.Equal(0, _device.LengthOf("src/main.cs"));

        var rules = await _client.GetRulesAsync("proj", CancellationToken.None);
        Assert.Equal(RuleSet.Defaults.IgnoreGlobs, rules.IgnoreGlobs);
        var changed = await _client.SetRulesAsync("proj", new RuleSet(IgnoreGlobs: ["*.log"], ColdAfterDays: 3), CancellationToken.None);
        Assert.Equal(["*.log"], changed.IgnoreGlobs);
        Assert.Equal(3, changed.ColdAfterDays);
        var added = await _client.AddRulesAsync("proj", new RuleSet(IgnoreGlobs: ["*.log", "cache"]), CancellationToken.None);
        Assert.Equal(["*.log", "cache"], added.IgnoreGlobs);
        Assert.Equal(3, added.ColdAfterDays);
        Assert.Equal(RuleSet.Defaults.RootMarkers, changed.RootMarkers);
        Assert.Equal(3, (await _client.GetRulesAsync("proj", CancellationToken.None)).ColdAfterDays);

        var cleanup = await _client.SetRulesAsync("proj", new RuleSet(IgnoreGlobs: ["cache"], DeleteIgnoredAfterDays: 7), CancellationToken.None);
        Assert.Equal(7, cleanup.DeleteIgnoredAfterDays);
        Assert.Equal(["cache"], cleanup.IgnoreGlobs);
        await _client.DetachAsync("proj", CancellationToken.None);
        Assert.Empty((await _client.StatusAsync(null, null, CancellationToken.None)).Mounts);
    }

    [Fact]
    public async Task Refusals_carry_a_stable_error_code()
    {
        await _client.AttachAsync("proj", _device.Root, null, CancellationToken.None);

        var missing = await Assert.ThrowsAsync<ControlException>(
            () => _client.PullAsync(_device.PathOf("nope.txt"), null, true, CancellationToken.None));
        Assert.Equal(ControlErrors.PathNotFound, missing.Code);

        var outside = await Assert.ThrowsAsync<ControlException>(
            () => _client.PullAsync("/definitely/not/attached", null, true, CancellationToken.None));
        Assert.Equal(ControlErrors.NotAttached, outside.Code);

        var unknown = await Assert.ThrowsAsync<ControlException>(
            () => _client.SendAsync(new ControlRequest("no-such-op"), CancellationToken.None));
        Assert.Equal(ControlErrors.BadRequest, unknown.Code);
    }

    [Fact]
    public async Task Pulling_a_file_another_device_is_uploading_reports_pending_upload()
    {
        await _server.SeedFileAsync(_mount.Id, "busy.txt", TestDevice.Random(100));
        await _client.AttachAsync("proj", _device.Root, null, CancellationToken.None);
        var other = _server.CreateClient(Drive.Contracts.DeviceId.New());
        var node = _server.Find(_mount.Id, "busy.txt") ?? throw new InvalidOperationException("seed failed");
        await other.RequestLeaseAsync(node.Id, CancellationToken.None);
        var content = TestDevice.Random(64);
        var chunks = await new Drive.Sync.Chunking.FastCdcChunker().ChunkAsync(new MemoryStream(content), CancellationToken.None);
        await other.DeclareIntentAsync(
            node.Id,
            new Drive.Contracts.Sync.DeclareIntentRequest(
                Drive.Contracts.UploadSessionId.New(), 1, chunks.Hash, chunks.Size,
                chunks.Chunks.Select(c => new Drive.Contracts.Nodes.ChunkRef(c.Hash, c.Length)).ToList()),
            CancellationToken.None);

        var refused = await Assert.ThrowsAsync<ControlException>(
            () => _client.PullAsync(_device.PathOf("busy.txt"), null, true, CancellationToken.None));

        Assert.Equal(ControlErrors.PendingUpload, refused.Code);
    }

    [Fact]
    public async Task Reset_drops_local_state_and_adopts_files_that_already_match()
    {
        var content = TestDevice.Random(5000);
        await _server.SeedFileAsync(_mount.Id, "a.txt", content);
        await _client.AttachAsync("proj", _device.Root, null, CancellationToken.None);
        await _client.PullAsync(_device.PathOf("a.txt"), null, true, CancellationToken.None);
        var commits = _server.Commits;

        await _client.ResetAsync("proj", CancellationToken.None);

        var status = await _client.StatusAsync(_device.PathOf("a.txt"), null, CancellationToken.None);
        Assert.Equal("hot", status.Path?.State);
        Assert.Equal(content, _device.Read("a.txt"));
        Assert.Equal(commits, _server.Commits);
        Assert.Empty(Directory.GetFiles(_device.Root, "a (conflict*"));
    }

    [Fact]
    public async Task The_state_survives_a_daemon_restart_with_the_mount_still_attached()
    {
        await _server.SeedFileAsync(_mount.Id, "a.txt", TestDevice.Random(500));
        await _client.AttachAsync("proj", _device.Root, null, CancellationToken.None);
        await _client.DisposeAsync();

        await _device.StopDaemonAsync();
        await _device.StartDaemonAsync();
        await _device.Daemon.WaitUntilReadyAsync(CancellationToken.None);
        _client = await DaemonControlClient.ConnectAsync(_device.Daemon.ControlSocketPath, CancellationToken.None);

        var status = await _client.StatusAsync(null, null, CancellationToken.None);
        Assert.Single(status.Mounts);
    }
}
