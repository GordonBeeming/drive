using Drive.Contracts;
using Drive.Contracts.Mounts;
using Drive.Contracts.Nodes;
using Drive.Contracts.Sync;
using Drive.Sync.Chunking;
using Drive.Sync.Tests.Fakes;

namespace Drive.Sync.Tests;

/// <summary>
/// A file this device holds hot, edited, while another device declares an upload of it just before the batch is declared.
/// The other device has to take the lease to do that, so what this device is left with is an edit made without the
/// lease: it is never committed over the other device's work, it never holds up the rest of its batch, and it ends as
/// a conflict copy whichever way the other device's upload ends.
/// </summary>
public sealed class BatchWaitTests : IAsyncLifetime
{
    private static readonly string[] Names = ["f1.txt", "f2.txt", "f3.txt", "f4.txt"];

    private readonly FakeDriveServer _server = new();
    private MountInfo _mount = null!;
    private TestDevice _a = null!;
    private FakeDriveApi _other = null!;
    private NodeInfo _f3 = null!;
    private UploadSessionId _session;
    private Dictionary<string, byte[]> _edits = null!;
    private byte[] _otherContent = null!;
    private FileChunks _otherChunks = null!;

    public async Task InitializeAsync()
    {
        _mount = _server.CreateMount("waits");
        _a = await TestDevice.StartAsync(_server, "a", tweak: o => o.QuietPeriod = TimeSpan.FromMilliseconds(500));
        await _a.AttachAsync(_mount);
        foreach (var name in Names)
        {
            _a.Write(name, TestDevice.Random(4000, seed: name[1]));
        }

        await TestDevice.EventuallyAsync(
            () => Names.All(n => Version(n) == 1 && _a.StateOf(n) == "hot"), "all four uploaded and clean");
        _f3 = _server.Find(_mount.Id, "f3.txt") ?? throw new InvalidOperationException();
        _other = _server.CreateClient(DeviceId.New());
        _session = UploadSessionId.New();
        _otherContent = TestDevice.Random(5000, seed: 77);
        _otherChunks = await new FastCdcChunker().ChunkAsync(new MemoryStream(_otherContent), CancellationToken.None);
        _edits = Names.ToDictionary(n => n, n => TestDevice.Random(6000, seed: n[1] + 100));

        // The other device takes f3 and declares its upload the moment before this device declares its batch.
        var declared = false;
        _server.Hook = async (_, call, ct) =>
        {
            if (call == "DeclareIntentsAsync" && !declared)
            {
                declared = true;
                await _other.RequestLeaseAsync(_f3.Id, ct);
                await _other.DeclareIntentAsync(
                    _f3.Id,
                    new DeclareIntentRequest(_session, 1, _otherChunks.Hash, _otherChunks.Size, ToRefs(_otherChunks)),
                    ct);
            }
        };
    }

    public async Task DisposeAsync() => await _a.DisposeAsync();

    private long Version(string path) => _server.Find(_mount.Id, path)?.Version?.Number ?? 0;

    private static List<ChunkRef> ToRefs(FileChunks chunks) => chunks.Chunks.Select(c => new ChunkRef(c.Hash, c.Length)).ToList();

    private async Task EditAllAsync()
    {
        foreach (var name in Names)
        {
            _a.Write(name, _edits[name]);
        }

        foreach (var name in new[] { "f1.txt", "f2.txt", "f4.txt" })
        {
            await TestDevice.EventuallyAsync(() => Version(name) == 2, $"{name} to commit despite f3 waiting");
            Assert.Equal(_edits[name], _server.ReadFile(_mount.Id, name));
        }
    }

    private string ConflictCopyOnServer() =>
        _server.AllPaths(_mount.Id).Single(p => p.StartsWith("f3 (conflict a", StringComparison.Ordinal));

    [Fact]
    public async Task While_the_other_device_is_uploading_the_file_the_rest_of_the_batch_commits_and_nothing_is_committed_over_it()
    {
        await EditAllAsync();

        Assert.Equal(1, Version("f3.txt"));
        Assert.DoesNotContain(_server.AllPaths(_mount.Id), p => p.Contains("conflict", StringComparison.Ordinal));
        Assert.Equal(1, _server.OpenSessions());
    }

    [Fact]
    public async Task When_the_other_device_gives_up_the_edit_is_kept_as_a_conflict_copy_and_the_original_is_untouched()
    {
        var original = _server.ReadFile(_mount.Id, "f3.txt");
        await EditAllAsync();

        await _other.AbortUploadAsync(_session, CancellationToken.None);

        await TestDevice.EventuallyAsync(
            () => _server.AllPaths(_mount.Id).Any(p => p.StartsWith("f3 (conflict a", StringComparison.Ordinal)),
            "the edit to be kept as a new file",
            context: () => _a.Dump(_server, _mount.Id));

        // The copy's node exists before its content is committed.
        await TestDevice.EventuallyAsync(() => Version(ConflictCopyOnServer()) == 1, "the copy's content to be committed");
        Assert.Equal(_edits["f3.txt"], _server.ReadFile(_mount.Id, ConflictCopyOnServer()));
        Assert.Equal(original, _server.ReadFile(_mount.Id, "f3.txt"));
        Assert.Equal(1, Version("f3.txt"));
        await _a.EventuallyStateAsync("f3.txt", "placeholder");
    }

    [Fact]
    public async Task When_the_other_device_commits_the_edit_becomes_a_conflict_copy_and_the_other_devices_version_stands()
    {
        await EditAllAsync();
        using (var pack = new MemoryStream())
        {
            var writer = new ChunkPackWriter();
            foreach (var chunk in _otherChunks.Chunks)
            {
                Assert.True(writer.TryAdd(chunk.Hash, _otherContent.AsMemory((int)chunk.Offset, chunk.Length)));
            }

            await writer.WriteToAsync(pack, CancellationToken.None);
            pack.Position = 0;
            await _other.UploadChunksAsync(_session, pack, CancellationToken.None);
        }

        await _other.CommitUploadAsync(_session, CancellationToken.None);

        await TestDevice.EventuallyAsync(
            () => _server.AllPaths(_mount.Id).Any(p => p.StartsWith("f3 (conflict a", StringComparison.Ordinal)),
            "the edit to be kept as a new file",
            context: () => _a.Dump(_server, _mount.Id));

        // The copy's node exists before its content is committed.
        await TestDevice.EventuallyAsync(() => Version(ConflictCopyOnServer()) == 1, "the copy's content to be committed");
        Assert.Equal(_edits["f3.txt"], _server.ReadFile(_mount.Id, ConflictCopyOnServer()));
        Assert.Equal(_otherContent, _server.ReadFile(_mount.Id, "f3.txt"));
        Assert.Equal(2, Version("f3.txt"));
        await _a.EventuallyStateAsync("f3.txt", "placeholder");
        await TestDevice.EventuallyAsync(
            () => _a.Exists("f3.txt") && _a.LengthOf("f3.txt") == 0, "f3 to show the other device's version as a placeholder");
    }
}
