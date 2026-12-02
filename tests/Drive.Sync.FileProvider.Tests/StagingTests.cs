using Drive.Contracts;
using Drive.Contracts.Nodes;
using Drive.Sync.FileProvider.Tests.Support;
using Drive.Sync.FileProvider.Wire;
using Drive.Sync.Platform;
using Drive.Sync.Tests.Fakes;

namespace Drive.Sync.FileProvider.Tests;

/// <summary>The staged copies of content, with a clock the test moves and a stand-in for the engine.</summary>
public sealed class StagingTests : IAsyncLifetime
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "fg" + Guid.NewGuid().ToString("N")[..8]);
    private readonly SkewedTimeProvider _clock = new();
    private FakeSystem _system = null!;
    private FileProviderAdapterFactory _factory = null!;
    private FileProviderAdapter _adapter = null!;
    private ExtensionClient _client = null!;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_root);
        _system = new FakeSystem(_root) { AutoDownload = false };
        _factory = FileProviderAdapterFactory.ForTesting(
            new FileProviderOptions { GroupContainer = _system.SocketDirectory, WatchDomainFolder = false, PollInterval = TimeSpan.FromHours(1) },
            _system, _system, null, _clock);
        _adapter = (FileProviderAdapter)_factory.Create(
            new PlatformAdapterContext(MountId.New(), "m", Path.Combine(_root, "link"), Path.Combine(_root, "state")));
        _client = new ExtensionClient(_system.SocketPath, _adapter.Domain);
        await _adapter.StartAsync(new QuietEngine(), CancellationToken.None);
    }

    public async Task DisposeAsync()
    {
        await _adapter.DisposeAsync();
        await _factory.DisposeAsync();
        Directory.Delete(_root, recursive: true);
    }

    private sealed class QuietEngine : ILocalEventSink
    {
        public bool IsIgnored(string path) => false;

        public Task ReportAsync(LocalEvent localEvent, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private async Task<string> HydratedAsync(string name, byte[] content)
    {
        await _adapter.MaterializePlaceholderAsync(new PlaceholderSpec(name, NodeKind.File, content.Length, 1), CancellationToken.None);
        await _adapter.HydrateAsync(name, new MemoryStream(content), 1, CancellationToken.None);
        return (await _client.ListAsync(WireIds.Root)).Single(i => i.Name == name).Id;
    }

    [Fact]
    public async Task A_sweep_that_read_an_expired_row_leaves_a_newer_pending_save_alone()
    {
        var id = await HydratedAsync("swept.bin", TestDevice.Random(500, 1));
        _clock.Advance(TimeSpan.FromHours(1));
        var saved = TestDevice.Random(600, 2);

        // A save lands between the sweep reading the expired row and the sweep clearing it.
        _adapter.SweepStaged(() => _client.ModifyContentsAsync(id, saved).GetAwaiter().GetResult());

        await using var stream = await _adapter.OpenReadAsync("swept.bin", CancellationToken.None);
        using var read = new MemoryStream();
        await stream.CopyToAsync(read);
        Assert.Equal(saved, read.ToArray());
    }

    [Fact]
    public async Task A_sweep_does_not_take_the_bytes_of_a_fetch_reply_that_is_being_written()
    {
        var content = TestDevice.Random(800, 3);
        var id = await HydratedAsync("pinned.bin", content);
        var reply = await _adapter.HandleAsync(new WireRequest { Op = WireOps.Fetch, Item = id }, Stream.Null, CancellationToken.None);
        Assert.True(reply.Header.Ok, reply.Header.Error?.Message);

        _clock.Advance(TimeSpan.FromHours(1));
        _adapter.SweepStaged();

        using var written = new MemoryStream();
        await (reply.WritePayload ?? throw new InvalidOperationException("No payload."))(written, CancellationToken.None);
        reply.Finished?.Invoke();
        Assert.Equal(content, written.ToArray());
    }
}
