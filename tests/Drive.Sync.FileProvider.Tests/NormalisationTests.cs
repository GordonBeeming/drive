using System.Text;
using Drive.Contracts;
using Drive.Sync.FileProvider.Tests.Support;
using Drive.Sync.FileProvider.Wire;
using Drive.Sync.Platform;
using Drive.Sync.Tests.Fakes;

namespace Drive.Sync.FileProvider.Tests;

/// <summary>
/// The system names a file decomposed while the folder on disk and a typed path are composed (or the other way round);
/// the folder poll must take them for one file, not register the second spelling as a new file.
/// </summary>
public sealed class NormalisationTests : IAsyncLifetime
{
    private const string Composed = "renamed note é.txt";
    private const string Decomposed = "renamed note é.txt";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "fn" + Guid.NewGuid().ToString("N")[..8]);
    private readonly SkewedTimeProvider _clock = new();
    private readonly List<LocalEvent> _events = [];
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
        var context = new PlatformAdapterContext(MountId.New(), "m", Path.Combine(_root, "link"), Path.Combine(_root, "state"));
        _adapter = (FileProviderAdapter)_factory.Create(context);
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

    /// <summary>Looks at the folder enough times, with enough time between looks, for a file that is not known to be registered.</summary>
    private async Task PollSettledAsync()
    {
        for (var i = 0; i < 4; i++)
        {
            await _adapter.PollNowAsync();
            _clock.Advance(TimeSpan.FromSeconds(2));
        }
    }

    private void WriteOnDisk(string name, byte[] content) => File.WriteAllBytes(_system.FullPath(name), content);

    private static byte[] Bytes(string text) => Encoding.UTF8.GetBytes(text);

    [Fact]
    public async Task A_file_the_system_names_decomposed_is_not_found_again_by_the_poll_under_its_composed_name_in_the_folder()
    {
        var created = await _client.CreateAsync(WireIds.Root, Decomposed, Bytes("one"));
        WriteOnDisk(Composed, Bytes("one"));
        lock (_events)
        {
            _events.Clear();
        }

        await PollSettledAsync();

        var children = await _client.ListAsync(WireIds.Root);
        Assert.Equal([created.Id], children.Select(c => c.Id));
        Assert.Equal(Composed, children.Single().Name);
        lock (_events)
        {
            Assert.DoesNotContain(_events, e => e.Kind == LocalEventKind.Created);
        }
    }

    [Fact]
    public async Task A_rename_to_a_decomposed_name_is_not_found_again_by_the_poll_under_the_composed_name_in_the_folder()
    {
        var created = await _client.CreateAsync(WireIds.Root, "note.txt", Bytes("two"));
        var reply = await _client.OkAsync(new WireRequest
        {
            Op = WireOps.Modify, Item = created.Id, Parent = WireIds.Root, Name = Decomposed, Fields = [WireFields.Name],
        });
        Assert.Equal(Composed, reply.Item?.Name);
        WriteOnDisk(Composed, Bytes("two"));
        lock (_events)
        {
            _events.Clear();
        }

        await PollSettledAsync();

        Assert.Equal([created.Id], (await _client.ListAsync(WireIds.Root)).Select(c => c.Id));
        lock (_events)
        {
            Assert.DoesNotContain(_events, e => e.Kind == LocalEventKind.Created);
        }
    }

    [Fact]
    public async Task A_file_the_system_names_composed_is_not_found_again_by_the_poll_under_its_decomposed_name_in_the_folder()
    {
        var created = await _client.CreateAsync(WireIds.Root, Composed, Bytes("three"));
        WriteOnDisk(Decomposed, Bytes("three"));
        lock (_events)
        {
            _events.Clear();
        }

        await PollSettledAsync();

        Assert.Equal([created.Id], (await _client.ListAsync(WireIds.Root)).Select(c => c.Id));
        lock (_events)
        {
            Assert.DoesNotContain(_events, e => e.Kind == LocalEventKind.Created);
        }
    }

    [Fact]
    public async Task A_create_under_the_other_spelling_of_a_name_that_is_taken_is_refused()
    {
        await _client.CreateAsync(WireIds.Root, Composed, Bytes("taken"));

        var (reply, _) = await _client.SendAsync(
            new WireRequest { Op = WireOps.Create, Parent = WireIds.Root, Name = Decomposed, Kind = WireKinds.File, HasContents = true }, Bytes("again"));

        Assert.False(reply.Ok);
        Assert.Equal(WireErrorCodes.Exists, reply.Error?.Code);
    }
}
