using Drive.Contracts;
using Drive.Contracts.Nodes;
using Drive.Sync.FileProvider.Tests.Support;
using Drive.Sync.FileProvider.Wire;
using Drive.Sync.Platform;

namespace Drive.Sync.FileProvider.Tests;

/// <summary>The adapter driven directly, with a stand-in for the engine that answers when the test says so.</summary>
public sealed class FetchTests : IAsyncLifetime
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ff" + Guid.NewGuid().ToString("N")[..8]);
    private FakeSystem _system = null!;
    private FileProviderAdapterFactory _factory = null!;
    private FileProviderAdapter _adapter = null!;
    private ScriptedEngine _engine = null!;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_root);
        _system = new FakeSystem(_root);
        _factory = FileProviderAdapterFactory.ForTesting(
            new FileProviderOptions { GroupContainer = _system.SocketDirectory, WatchDomainFolder = false, PollInterval = TimeSpan.FromHours(1) },
            _system, _system);
        _adapter = (FileProviderAdapter)_factory.Create(
            new PlatformAdapterContext(MountId.New(), "m", Path.Combine(_root, "link"), Path.Combine(_root, "state")));
        _engine = new ScriptedEngine(_adapter);
        await _adapter.StartAsync(_engine, CancellationToken.None);
    }

    public async Task DisposeAsync()
    {
        await _adapter.DisposeAsync();
        await _factory.DisposeAsync();
        Directory.Delete(_root, recursive: true);
    }

    private sealed class ScriptedEngine(IPlatformAdapter adapter) : ILocalEventSink
    {
        public int Opens { get; private set; }

        /// <summary>Opens that are answered without content before one downloads it, as an engine does when a download lost a race.</summary>
        public int EmptyAnswers { get; set; }

        public byte[] Content { get; set; } = [];

        public bool IsIgnored(string path) => false;

        public async Task ReportAsync(LocalEvent localEvent, CancellationToken cancellationToken)
        {
            if (localEvent.Kind != LocalEventKind.OpenedCold)
            {
                return;
            }

            Opens++;
            if (Opens <= EmptyAnswers)
            {
                return;
            }

            await adapter.HydrateAsync(localEvent.Path, new MemoryStream(Content), 1, cancellationToken);
        }
    }

    private async Task<string> PlaceholderAsync(string name, int size)
    {
        await _adapter.MaterializePlaceholderAsync(new PlaceholderSpec(name, NodeKind.File, size, 1), CancellationToken.None);
        return (await new ExtensionClient(_system.SocketPath, _adapter.Domain).ListAsync(WireIds.Root)).Single(i => i.Name == name).Id;
    }

    [Fact]
    public async Task An_open_the_engine_answers_without_content_is_asked_again_until_it_downloads()
    {
        var id = await PlaceholderAsync("raced.bin", 300);
        _engine.Content = TestDeviceBytes(300);
        _engine.EmptyAnswers = 2;

        var (reply, payload) = await new ExtensionClient(_system.SocketPath, _adapter.Domain).SendAsync(new WireRequest { Op = WireOps.Fetch, Item = id });

        Assert.True(reply.Ok, reply.Error?.Message);
        Assert.Equal(_engine.Content, payload);
        Assert.Equal(3, _engine.Opens);
    }

    [Fact]
    public async Task An_open_that_never_gets_content_ends_as_unavailable_not_as_a_hang()
    {
        var id = await PlaceholderAsync("never.bin", 300);
        _engine.EmptyAnswers = int.MaxValue;

        var (reply, _) = await new ExtensionClient(_system.SocketPath, _adapter.Domain).SendAsync(new WireRequest { Op = WireOps.Fetch, Item = id });

        Assert.False(reply.Ok);
        Assert.Equal(WireErrorCodes.Unavailable, reply.Error?.Code);
        Assert.Equal(6, _engine.Opens);
    }

    private static byte[] TestDeviceBytes(int length)
    {
        var data = new byte[length];
        new Random(77).NextBytes(data);
        return data;
    }
}
