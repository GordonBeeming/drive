using Drive.Contracts;
using Drive.Contracts.Nodes;
using Drive.Sync.FileProvider.Tests.Support;
using Drive.Sync.FileProvider.Wire;
using Drive.Sync.Platform;
using Drive.Sync.Tests.Fakes;

namespace Drive.Sync.FileProvider.Tests;

/// <summary>
/// An edit that exists only on this device must survive the engine dropping the file (another device deleted it), whether
/// the drop comes while the daemon runs or in the catch-up of a restart, before the adapter has been started.
/// </summary>
public sealed class DroppedItemTests : IAsyncLifetime
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "fg" + Guid.NewGuid().ToString("N")[..8]);
    private readonly SkewedTimeProvider _clock = new();
    private readonly List<LocalEvent> _events = [];
    private FakeSystem _system = null!;
    private FileProviderAdapterFactory _factory = null!;
    private PlatformAdapterContext _context = null!;
    private FileProviderAdapter _adapter = null!;
    private ExtensionClient _client = null!;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_root);
        _system = new FakeSystem(_root) { AutoDownload = false };
        _factory = FileProviderAdapterFactory.ForTesting(
            new FileProviderOptions { GroupContainer = _system.SocketDirectory, WatchDomainFolder = false, PollInterval = TimeSpan.FromHours(1) },
            _system, _system, null, _clock);
        _context = new PlatformAdapterContext(MountId.New(), "m", Path.Combine(_root, "link"), Path.Combine(_root, "state"));
        _adapter = (FileProviderAdapter)_factory.Create(_context);
        _client = new ExtensionClient(_system.SocketPath, _adapter.Domain);
        await _adapter.StartAsync(new RecordingEngine(_events), CancellationToken.None);
    }

    public async Task DisposeAsync()
    {
        await _adapter.DisposeAsync();
        await _factory.DisposeAsync();
        Directory.Delete(_root, recursive: true);
    }

    private sealed class RecordingEngine(List<LocalEvent> events) : ILocalEventSink
    {
        public bool IsIgnored(string path) => false;

        public Task ReportAsync(LocalEvent localEvent, CancellationToken cancellationToken)
        {
            lock (events)
            {
                events.Add(localEvent);
            }

            return Task.CompletedTask;
        }
    }

    /// <summary>A file the engine hydrated and the system fetched: its bytes are in the folder and the staged copy is gone.</summary>
    private async Task<string> CleanFileAsync(string name, byte[] content)
    {
        await _adapter.MaterializePlaceholderAsync(new PlaceholderSpec(name, NodeKind.File, content.Length, 1), CancellationToken.None);
        await _adapter.HydrateAsync(name, new MemoryStream(content), 1, CancellationToken.None);
        await File.WriteAllBytesAsync(_system.FullPath(name), content);
        _clock.Advance(TimeSpan.FromHours(1));
        _adapter.SweepStaged();
        return (await _client.ListAsync(WireIds.Root)).Single(i => i.Name == name).Id;
    }

    [Fact]
    public async Task A_save_for_a_file_the_engine_dropped_is_kept_as_a_new_file_instead_of_being_answered_with_no_such_item()
    {
        var id = await CleanFileAsync("dropped.txt", TestDevice.Random(900, 71));
        Assert.True(await _adapter.RemoveAsync("dropped.txt", CancellationToken.None));
        var saved = TestDevice.Random(950, 72);

        var (reply, _) = await _client.SendAsync(
            new WireRequest { Op = WireOps.Modify, Item = id, Fields = [WireFields.Contents], Name = "dropped.txt", Parent = WireIds.Root }, saved);

        Assert.True(reply.Ok, reply.Error?.Message);
        Assert.Equal(id, reply.Item?.Id);
        await using var stream = await _adapter.OpenReadAsync("dropped.txt", CancellationToken.None);
        using var read = new MemoryStream();
        await stream.CopyToAsync(read);
        Assert.Equal(saved, read.ToArray());
        lock (_events)
        {
            Assert.Contains(_events, e => e.Kind == LocalEventKind.Created && e.Path == "dropped.txt");
        }
    }

    [Fact]
    public async Task A_file_with_a_delivered_save_is_not_removed_out_from_under_it()
    {
        var id = await CleanFileAsync("delivered.txt", TestDevice.Random(900, 73));
        var saved = TestDevice.Random(960, 74);
        await _client.ModifyContentsAsync(id, saved);

        await Assert.ThrowsAsync<ConcurrentEditException>(() => _adapter.RemoveAsync("delivered.txt", CancellationToken.None));

        await using var stream = await _adapter.OpenReadAsync("delivered.txt", CancellationToken.None);
        using var read = new MemoryStream();
        await stream.CopyToAsync(read);
        Assert.Equal(saved, read.ToArray());
    }

    [Fact]
    public async Task An_edit_made_in_the_folder_while_the_daemon_was_down_is_seen_before_the_adapter_is_started()
    {
        await CleanFileAsync("while-down.txt", TestDevice.Random(900, 75));
        await _adapter.DisposeAsync();
        var edited = TestDevice.Random(910, 76);
        await File.WriteAllBytesAsync(_system.FullPath("while-down.txt"), edited);

        // The engine applies a remote delete in its catch-up, before the adapter's own start.
        await using var restarted = (FileProviderAdapter)_factory.Create(_context);
        var state = await restarted.GetStateAsync("while-down.txt", CancellationToken.None);
        Assert.True(state.IsDirty);
        await Assert.ThrowsAsync<ConcurrentEditException>(() => restarted.RemoveAsync("while-down.txt", CancellationToken.None));
        Assert.Equal(edited, await File.ReadAllBytesAsync(_system.FullPath("while-down.txt")));
    }

    [Fact]
    public async Task A_save_that_lands_while_content_is_being_installed_is_not_overwritten_by_it()
    {
        var id = await CleanFileAsync("hydrating.txt", TestDevice.Random(800, 77));
        var saved = TestDevice.Random(820, 78);
        var arrived = 0;
        _adapter.AfterHydrateCopy = () =>
        {
            if (Interlocked.Exchange(ref arrived, 1) == 0)
            {
                _client.ModifyContentsAsync(id, saved).GetAwaiter().GetResult();
            }
        };

        await Assert.ThrowsAsync<ConcurrentEditException>(
            () => _adapter.HydrateAsync("hydrating.txt", new MemoryStream(TestDevice.Random(850, 79)), 2, CancellationToken.None));

        await using var stream = await _adapter.OpenReadAsync("hydrating.txt", CancellationToken.None);
        using var read = new MemoryStream();
        await stream.CopyToAsync(read);
        Assert.Equal(saved, read.ToArray());
    }

    [Fact]
    public async Task A_create_without_content_that_finds_the_file_the_poll_registered_keeps_the_found_bytes()
    {
        var found = TestDevice.Random(700, 80);
        await File.WriteAllBytesAsync(_system.FullPath("found.txt"), found);
        await _adapter.PollNowAsync();
        await _adapter.PollNowAsync();
        await Wait.UntilAsync(async () =>
        {
            await _adapter.PollNowAsync();
            return (await _client.ListAsync(WireIds.Root)).Any(i => i.Name == "found.txt");
        }, "the poll to register found.txt");

        var (reply, _) = await _client.SendAsync(new WireRequest
        {
            Op = WireOps.Create, Parent = WireIds.Root, Name = "found.txt", Kind = WireKinds.File, HasContents = false,
        });

        Assert.True(reply.Ok, reply.Error?.Message);
        await using var stream = await _adapter.OpenReadAsync("found.txt", CancellationToken.None);
        using var read = new MemoryStream();
        await stream.CopyToAsync(read);
        Assert.Equal(found, read.ToArray());
    }

    [Fact]
    public async Task A_node_that_turns_from_a_file_into_a_folder_reaches_the_system_under_a_new_identifier()
    {
        var node = NodeId.New();
        await _adapter.MaterializePlaceholderAsync(new PlaceholderSpec("morph", NodeKind.File, 10, 1, node), CancellationToken.None);
        var before = (await _client.ListAsync(WireIds.Root)).Single(i => i.Name == "morph");
        var anchor = await _client.AnchorAsync();

        await _adapter.MaterializePlaceholderAsync(new PlaceholderSpec("morph", NodeKind.Folder, 0, 1, node), CancellationToken.None);

        var after = (await _client.ListAsync(WireIds.Root)).Single(i => i.Name == "morph");
        Assert.NotEqual(before.Id, after.Id);
        var changes = await _client.ChangesAsync(anchor);
        Assert.Contains(before.Id, changes.Deleted ?? []);
    }
}
