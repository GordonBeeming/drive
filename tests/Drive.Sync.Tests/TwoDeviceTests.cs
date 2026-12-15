using Drive.Contracts.Mounts;
using Drive.Sync.Platform;
using Drive.Sync.Tests.Fakes;

namespace Drive.Sync.Tests;

public sealed class TwoDeviceTests : IAsyncLifetime
{
    private readonly FakeDriveServer _server = new();
    private MountInfo _mount = null!;
    private TestDevice _a = null!;
    private TestDevice _b = null!;

    public async Task InitializeAsync()
    {
        _mount = _server.CreateMount("shared");
        _a = await TestDevice.StartAsync(_server, "a");
        _b = await TestDevice.StartAsync(_server, "b");
        await _a.AttachAsync(_mount);
        await _b.AttachAsync(_mount);
    }

    public async Task DisposeAsync()
    {
        await _a.DisposeAsync();
        await _b.DisposeAsync();
    }

    private static string StateOf(TestDevice device, string rel) => device.StateOf(rel);

    private long VersionOf(string path) => _server.Find(_mount.Id, path)?.Version?.Number ?? 0;

    private async Task<byte[]> CreateOnAAsync(string rel, int length = 20_000)
    {
        var content = TestDevice.Random(length);
        _a.Write(rel, content);
        await TestDevice.EventuallyAsync(() => VersionOf(rel) == 1, $"{rel} on the server");
        await TestDevice.EventuallyAsync(() => StateOf(_a, rel) == "hot", $"{rel} clean on a");
        return content;
    }

    [Fact]
    public async Task A_file_created_on_one_device_shows_as_a_placeholder_on_the_other()
    {
        var content = await CreateOnAAsync("shared/notes.txt");

        // The placeholder is on disk a moment before b's engine stores its node (on purpose: a crash in between leaves a
        // placeholder nothing owns, never a stored node with a missing path), so the engine's answer is what is waited for.
        await TestDevice.EventuallyAsync(() => StateOf(_b, "shared/notes.txt") == "placeholder", "the placeholder on b");

        // The node is created with the declare and its version arrives with the commit, a feed page later.
        await TestDevice.EventuallyAsync(
            () => _b.Daemon.GetStatus(null, _b.PathOf("shared/notes.txt")).Path?.Size == content.Length, "the version's size on b");

        Assert.True(_b.Exists("shared/notes.txt"));
        Assert.Equal(0, _b.LengthOf("shared/notes.txt"));
        Assert.Equal(content.Length, _b.Daemon.GetStatus(null, _b.PathOf("shared/notes.txt")).Path?.Size);
    }

    [Fact]
    public async Task Pulling_on_the_second_device_evicts_the_clean_copy_on_the_first()
    {
        var content = await CreateOnAAsync("f.txt");
        await TestDevice.EventuallyAsync(() => _b.Exists("f.txt"), "the placeholder on b");

        await _b.Daemon.PullAsync(null, _b.PathOf("f.txt"), true, CancellationToken.None);

        Assert.Equal(content, _b.Read("f.txt"));
        await TestDevice.EventuallyAsync(() => StateOf(_a, "f.txt") == "placeholder", "a to give the file up");
        Assert.Equal(0, _a.LengthOf("f.txt"));
        Assert.Equal(_b.Id, _server.LeaseHolder(_mount.Id, "f.txt"));
    }

    [Fact]
    public async Task A_declared_upload_blocks_the_other_device_until_it_commits()
    {
        await CreateOnAAsync("doc.bin", 3 * 1024 * 1024);
        await TestDevice.EventuallyAsync(() => _b.Exists("doc.bin"), "the placeholder on b");
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blocked = 0;
        _server.Hook = async (device, call, ct) =>
        {
            if (device == _a.Id && call == "UploadMountChunksAsync")
            {
                Interlocked.Increment(ref blocked);
                await gate.Task.WaitAsync(ct);
            }
        };
        var edited = TestDevice.Random(3 * 1024 * 1024);

        _a.Write("doc.bin", edited);
        await TestDevice.EventuallyAsync(() => Volatile.Read(ref blocked) > 0, "a to declare and start uploading");

        var refused = await Assert.ThrowsAsync<PendingUploadException>(
            () => _b.Daemon.PullAsync(null, _b.PathOf("doc.bin"), true, CancellationToken.None));
        Assert.Equal("doc.bin", refused.Path);
        Assert.Equal("placeholder", StateOf(_b, "doc.bin"));

        gate.SetResult();
        await TestDevice.EventuallyAsync(() => VersionOf("doc.bin") == 2, "a to commit version 2");
        await TestDevice.EventuallyAsync(
            async () =>
            {
                try
                {
                    await _b.Daemon.PullAsync(null, _b.PathOf("doc.bin"), true, CancellationToken.None);
                    return true;
                }
                catch (PendingUploadException)
                {
                    return false;
                }
            },
            "b to be able to pull");
        Assert.Equal(edited, _b.Read("doc.bin"));
    }

    /// <summary>
    /// What a device upgraded from an earlier revision holds: that revision put an empty placeholder on disk for a node
    /// whose first version had not committed, and recorded it as shown.
    /// </summary>
    private async Task GiveLegacyEmptyPlaceholderAsync(TestDevice device, string path, Drive.Contracts.NodeId id)
    {
        await TestDevice.EventuallyAsync(() => device.StateOf(path) == "placeholder", $"{device.Name} to know {path}");
        await (device.Adapters?.Latest ?? throw new InvalidOperationException("No adapter."))
            .MaterializePlaceholderAsync(new PlaceholderSpec(path, Drive.Contracts.Nodes.NodeKind.File, 0, 0, id), CancellationToken.None);
        device.Daemon.EngineFor(_mount.Id.ToString()).Store.SetShown(_mount.Id, id, true);
    }

    [Fact]
    public async Task A_new_file_that_is_not_committed_yet_is_not_shown_and_never_opened_as_an_empty_file()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blocked = 0;
        _server.Hook = async (device, call, ct) =>
        {
            if (device == _a.Id && call == "CommitUploadsAsync")
            {
                Interlocked.Increment(ref blocked);
                await gate.Task.WaitAsync(ct);
            }
        };
        var content = TestDevice.Random(20_000);

        _a.Write("fresh.txt", content);
        await TestDevice.EventuallyAsync(() => Volatile.Read(ref blocked) > 0, "a to declare and start committing");

        // b knows the node from its creation and has no version for it yet: it is recorded, not put on disk.
        await TestDevice.EventuallyAsync(() => StateOf(_b, "fresh.txt") == "placeholder", "the node on b");
        var shown = _b.Daemon.GetStatus(null, _b.PathOf("fresh.txt")).Path;
        Assert.Equal(0, shown?.Version);
        Assert.Equal(0, shown?.Size);
        Assert.False(_b.Exists("fresh.txt"));

        // The node was made together with a's declared lease, so an open on b is told to wait, not handed an empty file.
        var refused = await Assert.ThrowsAsync<PendingUploadException>(
            () => _b.Daemon.PullAsync(null, _b.PathOf("fresh.txt"), true, CancellationToken.None));
        Assert.Equal("fresh.txt", refused.Path);
        Assert.Equal("placeholder", StateOf(_b, "fresh.txt"));
        Assert.False(_b.Exists("fresh.txt"));
        Assert.Equal(_a.Id, _server.LeaseHolder(_mount.Id, "fresh.txt"));

        gate.SetResult();
        await TestDevice.EventuallyAsync(
            () => _b.Daemon.GetStatus(null, _b.PathOf("fresh.txt")).Path?.Size == content.Length, "the version's size on b");
        await _b.Daemon.PullAsync(null, _b.PathOf("fresh.txt"), true, CancellationToken.None);
        Assert.Equal(content, _b.Read("fresh.txt"));
    }

    [Fact]
    public async Task A_file_whose_maker_has_not_committed_it_is_never_leased_here_or_opened_as_an_empty_file()
    {
        // Made on another device that holds no declared upload for it (its session was aborted, or its intent lapsed).
        var makerId = Drive.Contracts.DeviceId.New();
        var maker = _server.CreateClient(makerId);
        var node = await maker.CreateNodeAsync(
            _mount.Id, new Drive.Contracts.Nodes.CreateNodeRequest(Drive.Contracts.NodeId.New(), _mount.RootNodeId, "unsent.txt", Drive.Contracts.Nodes.NodeKind.File),
            CancellationToken.None);
        await TestDevice.EventuallyAsync(() => StateOf(_b, "unsent.txt") == "placeholder", "the node on b");

        var refused = await Assert.ThrowsAsync<PendingUploadException>(
            () => _b.Daemon.PullAsync(null, _b.PathOf("unsent.txt"), true, CancellationToken.None));
        Assert.Equal("unsent.txt", refused.Path);
        Assert.Equal("placeholder", StateOf(_b, "unsent.txt"));
        Assert.False(_b.Exists("unsent.txt"));
        Assert.Null(_server.LeaseHolder(_mount.Id, "unsent.txt"));

        // Its maker is still granted it, to upload what it holds.
        Assert.Equal(makerId, (await maker.RequestLeaseAsync(node.Id, CancellationToken.None)).DeviceId);
    }

    [Fact]
    public async Task A_device_given_a_lease_before_the_maker_was_recorded_keeps_its_edit_as_a_conflict_copy_and_the_maker_takes_the_file()
    {
        var makerId = Drive.Contracts.DeviceId.New();
        var maker = _server.CreateClient(makerId);
        var node = await maker.CreateNodeAsync(
            _mount.Id, new Drive.Contracts.Nodes.CreateNodeRequest(Drive.Contracts.NodeId.New(), _mount.RootNodeId, "held.txt", Drive.Contracts.Nodes.NodeKind.File),
            CancellationToken.None);
        await GiveLegacyEmptyPlaceholderAsync(_b, "held.txt", node.Id);

        // Under the old rules b was given the lease and an empty copy; the upgrade then recorded the maker.
        _server.WithNode(node.Id, (_, n) => n.CreatedBy = _b.Id);
        await _b.Daemon.PullAsync(null, _b.PathOf("held.txt"), true, CancellationToken.None);
        _server.WithNode(node.Id, (_, n) => n.CreatedBy = makerId);
        Assert.Equal("hot", StateOf(_b, "held.txt"));

        // b edits what it believes it holds: the server will not take it as the maker's file, so it waits.
        var edit = TestDevice.Random(800, seed: 6);
        File.WriteAllBytes(_b.PathOf("held.txt"), edit);
        await TestDevice.EventuallyAsync(() => _server.CallCount("DeclareIntentsAsync") > 0, "b to try to upload");
        Assert.Null(_server.Find(_mount.Id, "held.txt")?.Version);
        Assert.Empty(_b.Daemon.GetStatus(null, null).Mounts[0].Failed);

        // The maker takes the file back; b's edit is kept beside it as a new file, and nothing of b's became the maker's file.
        await maker.RequestLeaseAsync(node.Id, CancellationToken.None);
        string? copy = null;
        await TestDevice.EventuallyAsync(
            () => (copy = Directory.GetFiles(_b.Root, "held (conflict b *).txt").Select(Path.GetFileName).FirstOrDefault()) is not null
                && _server.Find(_mount.Id, copy!)?.Version?.Number == 1,
            "b's edit to go up as a conflict copy");
        Assert.Equal(edit, _server.ReadFile(_mount.Id, copy!));
        Assert.Null(_server.Find(_mount.Id, "held.txt")?.Version);
        Assert.Equal(makerId, _server.LeaseHolder(_mount.Id, "held.txt"));
    }

    [Fact]
    public async Task A_lease_taken_while_a_refused_declare_is_in_flight_still_ends_in_a_conflict_copy()
    {
        var makerId = Drive.Contracts.DeviceId.New();
        var maker = _server.CreateClient(makerId);
        var node = await maker.CreateNodeAsync(
            _mount.Id, new Drive.Contracts.Nodes.CreateNodeRequest(Drive.Contracts.NodeId.New(), _mount.RootNodeId, "inflight.txt", Drive.Contracts.Nodes.NodeKind.File),
            CancellationToken.None);
        await GiveLegacyEmptyPlaceholderAsync(_b, "inflight.txt", node.Id);
        _server.WithNode(node.Id, (_, n) => n.CreatedBy = _b.Id);
        await _b.Daemon.PullAsync(null, _b.PathOf("inflight.txt"), true, CancellationToken.None);
        _server.WithNode(node.Id, (_, n) => n.CreatedBy = makerId);

        // b's first declare is held until the maker has taken the lease and b has read that from its feed; the declare
        // is then refused as pending, the same answer it would get without the lease change.
        var held = 0;
        _server.Hook = async (device, call, ct) =>
        {
            if (device == _b.Id && call == "DeclareIntentsAsync" && Interlocked.Exchange(ref held, 1) == 0)
            {
                await maker.RequestLeaseAsync(node.Id, ct);
                var head = _server.HeadSeq(_mount.Id);
                await TestDevice.EventuallyAsync(() => _b.Daemon.GetStatus(null, null).Mounts[0].Cursor >= head, "b to read the lease change");
            }
        };
        var edit = TestDevice.Random(700, seed: 9);
        File.WriteAllBytes(_b.PathOf("inflight.txt"), edit);

        string? copy = null;
        await TestDevice.EventuallyAsync(
            () => (copy = Directory.GetFiles(_b.Root, "inflight (conflict b *).txt").Select(Path.GetFileName).FirstOrDefault()) is not null
                && _server.Find(_mount.Id, copy!)?.Version?.Number == 1,
            "b's edit to go up as a conflict copy");
        Assert.Equal(1, held);
        Assert.Equal(edit, _server.ReadFile(_mount.Id, copy!));
        Assert.Null(_server.Find(_mount.Id, "inflight.txt")?.Version);
        Assert.Equal(makerId, _server.LeaseHolder(_mount.Id, "inflight.txt"));
    }

    [Fact]
    public async Task A_lease_taken_just_as_a_refused_upload_goes_back_to_dirty_still_ends_in_a_conflict_copy()
    {
        var makerId = Drive.Contracts.DeviceId.New();
        var maker = _server.CreateClient(makerId);
        var node = await maker.CreateNodeAsync(
            _mount.Id, new Drive.Contracts.Nodes.CreateNodeRequest(Drive.Contracts.NodeId.New(), _mount.RootNodeId, "reset.txt", Drive.Contracts.Nodes.NodeKind.File),
            CancellationToken.None);
        await GiveLegacyEmptyPlaceholderAsync(_b, "reset.txt", node.Id);
        _server.WithNode(node.Id, (_, n) => n.CreatedBy = _b.Id);
        await _b.Daemon.PullAsync(null, _b.PathOf("reset.txt"), true, CancellationToken.None);
        _server.WithNode(node.Id, (_, n) => n.CreatedBy = makerId);
        var engine = _b.Daemon.EngineFor(_mount.Id.ToString());

        // b's declare is refused as pending. Just before its upload goes back to dirty, the maker takes the lease and b
        // reads that from its feed, which marks the uploading row.
        var held = 0;
        engine.BeforeIdleReset = id =>
        {
            if (id != node.Id || Interlocked.Exchange(ref held, 1) != 0)
            {
                return;
            }

            Task.Run(async () =>
            {
                await maker.RequestLeaseAsync(node.Id, CancellationToken.None);
                var head = _server.HeadSeq(_mount.Id);
                await TestDevice.EventuallyAsync(() => _b.Daemon.GetStatus(null, null).Mounts[0].Cursor >= head, "b to read the lease change");
            }).GetAwaiter().GetResult();
        };
        var edit = TestDevice.Random(650, seed: 11);
        File.WriteAllBytes(_b.PathOf("reset.txt"), edit);

        string? copy = null;
        await TestDevice.EventuallyAsync(
            () => (copy = Directory.GetFiles(_b.Root, "reset (conflict b *).txt").Select(Path.GetFileName).FirstOrDefault()) is not null
                && _server.Find(_mount.Id, copy!)?.Version?.Number == 1,
            "b's edit to go up as a conflict copy");
        Assert.Equal(1, held);
        Assert.Equal(edit, _server.ReadFile(_mount.Id, copy!));
        Assert.Equal(makerId, _server.LeaseHolder(_mount.Id, "reset.txt"));
    }

    [Fact]
    public async Task A_reader_is_not_handed_an_empty_file_for_a_file_with_no_version()
    {
        await using var reader = await TestDevice.StartAsync(_server, "reader", role: MountRole.Reader);
        await reader.AttachAsync(_mount);
        var maker = _server.CreateClient(Drive.Contracts.DeviceId.New());
        await maker.CreateNodeAsync(
            _mount.Id, new Drive.Contracts.Nodes.CreateNodeRequest(Drive.Contracts.NodeId.New(), _mount.RootNodeId, "unsent.txt", Drive.Contracts.Nodes.NodeKind.File),
            CancellationToken.None);
        await TestDevice.EventuallyAsync(() => reader.StateOf("unsent.txt") == "placeholder", "the node on the reader");

        var refused = await Assert.ThrowsAsync<PendingUploadException>(
            () => reader.Daemon.PullAsync(null, reader.PathOf("unsent.txt"), true, CancellationToken.None));
        Assert.Equal("unsent.txt", refused.Path);
        Assert.Equal("placeholder", reader.StateOf("unsent.txt"));
        Assert.False(reader.Exists("unsent.txt"));
    }

    [Fact]
    public async Task A_download_of_the_newest_version_is_not_thrown_away_when_the_feed_announces_that_same_version_during_it()
    {
        await CreateOnAAsync("doc.bin", 200_000);
        await TestDevice.EventuallyAsync(() => _b.Exists("doc.bin"), "the placeholder on b");
        var feedGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var feedHeld = 0;
        var announced = 0;
        _server.Hook = async (device, call, ct) =>
        {
            if (device != _b.Id)
            {
                return;
            }

            if (call == "GetChangesAsync")
            {
                Interlocked.Increment(ref feedHeld);
                await feedGate.Task.WaitAsync(ct);
            }
            else if (call == "GetVersionChunksAsync")
            {
                // b is hydrating version 2 now, and has not yet read the feed: let the feed deliver version 2 while
                // the download is still in progress.
                feedGate.TrySetResult();
                var until = DateTime.UtcNow.AddSeconds(20);
                while (DateTime.UtcNow < until && _b.Daemon.GetStatus(null, null).Mounts[0].Cursor < _server.HeadSeq(_mount.Id))
                {
                    await Task.Delay(50, ct);
                }

                Interlocked.Exchange(ref announced, 1);
            }
        };
        _a.Write("poke.txt", TestDevice.Random(100));
        await TestDevice.EventuallyAsync(() => Volatile.Read(ref feedHeld) > 0, "b's feed to be held");
        var edited = TestDevice.Random(200_000);
        _a.Write("doc.bin", edited);
        await TestDevice.EventuallyAsync(() => VersionOf("doc.bin") == 2, "a to commit version 2");

        await _b.Daemon.PullAsync(null, _b.PathOf("doc.bin"), true, CancellationToken.None);

        Assert.Equal(1, Volatile.Read(ref announced));
        Assert.Equal(edited, _b.Read("doc.bin"));
        Assert.Equal("hot", StateOf(_b, "doc.bin"));
    }

    [Fact]
    public async Task An_offline_edit_on_a_file_whose_lease_was_taken_becomes_a_conflict_copy_uploaded_as_a_new_file()
    {
        var original = await CreateOnAAsync("f.txt");
        await TestDevice.EventuallyAsync(() => _b.Exists("f.txt"), "the placeholder on b");
        await _b.Daemon.PullAsync(null, _b.PathOf("f.txt"), true, CancellationToken.None);
        await TestDevice.EventuallyAsync(() => StateOf(_a, "f.txt") == "placeholder", "a to give the file up");

        await _b.StopDaemonAsync();
        await _a.Daemon.PullAsync(null, _a.PathOf("f.txt"), true, CancellationToken.None);
        var edit = TestDevice.Random(4321);
        File.WriteAllBytes(_b.PathOf("f.txt"), edit);

        await _b.StartDaemonAsync();
        await _b.Daemon.WaitUntilReadyAsync(CancellationToken.None);

        var conflictName = "";
        await TestDevice.EventuallyAsync(
            () =>
            {
                conflictName = Directory.GetFiles(_b.Root, "f (conflict b *).txt").Select(Path.GetFileName).FirstOrDefault() ?? "";
                return conflictName.Length > 0;
            },
            "the conflict copy next to the file");
        Assert.Equal(edit, _b.Read(conflictName));
        await TestDevice.EventuallyAsync(() => VersionOf(conflictName) == 1, "the conflict copy on the server");
        Assert.Equal(edit, _server.ReadFile(_mount.Id, conflictName));
        Assert.Equal(original, _server.ReadFile(_mount.Id, "f.txt"));
        Assert.Equal(1, VersionOf("f.txt"));
        await _b.EventuallyStateAsync("f.txt", "placeholder");
        Assert.Equal(0, _b.LengthOf("f.txt"));
        await TestDevice.EventuallyAsync(() => _a.Exists(conflictName), "the conflict copy to reach a as a placeholder");
    }

    [Fact]
    public async Task A_clean_copy_whose_lease_was_taken_while_offline_is_evicted_without_a_conflict()
    {
        await CreateOnAAsync("g.txt");
        await TestDevice.EventuallyAsync(() => _b.Exists("g.txt"), "the placeholder on b");
        await _b.Daemon.PullAsync(null, _b.PathOf("g.txt"), true, CancellationToken.None);
        await TestDevice.EventuallyAsync(() => StateOf(_a, "g.txt") == "placeholder", "a to give the file up");
        await _b.StopDaemonAsync();
        await _a.Daemon.PullAsync(null, _a.PathOf("g.txt"), true, CancellationToken.None);

        await _b.StartDaemonAsync();
        await _b.Daemon.WaitUntilReadyAsync(CancellationToken.None);

        await TestDevice.EventuallyAsync(() => StateOf(_b, "g.txt") == "placeholder", "b to evict its clean copy");
        Assert.Empty(Directory.GetFiles(_b.Root, "g (conflict*"));
    }

    [Fact]
    public async Task A_local_file_with_the_name_a_server_file_takes_is_kept_as_a_conflict_copy()
    {
        _b.Write("clash.txt", TestDevice.Random(777, seed: 1));
        await _server.SeedFileAsync(_mount.Id, "clash.txt", TestDevice.Random(555, seed: 2));

        await TestDevice.EventuallyAsync(
            () => Directory.GetFiles(_b.Root, "clash (conflict b *).txt").Length == 1, "b to keep its own file as a conflict copy");

        var conflict = Directory.GetFiles(_b.Root, "clash (conflict b *).txt")[0];
        Assert.Equal(TestDevice.Random(777, seed: 1), File.ReadAllBytes(conflict));
        await _b.EventuallyStateAsync("clash.txt", "placeholder");
        await TestDevice.EventuallyAsync(
            () => _server.AllPaths(_mount.Id).Any(p => p.StartsWith("clash (conflict b", StringComparison.Ordinal)), "the copy on the server");
    }
}
