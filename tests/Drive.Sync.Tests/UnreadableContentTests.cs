using Drive.Contracts.Mounts;
using Drive.Sync.Platform;
using Drive.Sync.Tests.Fakes;

namespace Drive.Sync.Tests;

/// <summary>A platform that refuses to let a file be read says nothing about the file: it is looked at again, never judged.</summary>
public sealed class UnreadableContentTests : IAsyncLifetime
{
    private readonly FakeDriveServer _server = new();
    private MountInfo _mount = null!;
    private TestDevice _a = null!;
    private TestDevice _b = null!;
    private volatile bool _denied;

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

    private long VersionOf(string path) => _server.Find(_mount.Id, path)?.Version?.Number ?? 0;

    private static string[] ConflictCopies(TestDevice device) =>
        Directory.GetFiles(device.Root, "*(conflict*", SearchOption.AllDirectories);

    [Fact]
    public async Task An_edit_that_cannot_be_read_yet_is_uploaded_once_it_can_without_failing_or_making_a_conflict_copy()
    {
        _a.Write("doc.bin", TestDevice.Random(20_000, 1));
        await TestDevice.EventuallyAsync(() => VersionOf("doc.bin") == 1, "the first upload");
        await _a.EventuallyStateAsync("doc.bin", "hot");

        _a.BeforeAdapterCall = (method, path, _) =>
            _denied && method == nameof(IPlatformAdapter.OpenReadAsync) && path == "doc.bin"
                ? throw new UnauthorizedAccessException("Operation not permitted")
                : Task.CompletedTask;
        await _a.RestartAsync();
        _denied = true;
        var edited = TestDevice.Random(25_000, 2);
        _a.Write("doc.bin", edited);

        // Longer than the attempts a real failure is given (8, at most 400 ms apart in this setup).
        await Task.Delay(TimeSpan.FromSeconds(5));
        var mount = _a.Daemon.GetStatus(null, null).Mounts[0];
        Assert.Empty(mount.Failed);
        Assert.Empty(ConflictCopies(_a));
        Assert.Equal(1, VersionOf("doc.bin"));

        _denied = false;
        await TestDevice.EventuallyAsync(() => VersionOf("doc.bin") == 2, "the edit once the file can be read");
        Assert.Equal(edited, _server.ReadFile(_mount.Id, "doc.bin"));
        Assert.Empty(ConflictCopies(_a));
        Assert.Empty(_a.Daemon.GetStatus(null, null).Mounts[0].Failed);
    }

    [Fact]
    public async Task A_copy_that_cannot_be_compared_is_not_evicted_or_kept_as_a_conflict_copy_and_goes_when_it_can_be()
    {
        var content = TestDevice.Random(20_000, 3);
        _a.Write("shared.bin", content);
        await TestDevice.EventuallyAsync(() => VersionOf("shared.bin") == 1, "the upload");
        await _a.EventuallyStateAsync("shared.bin", "hot");
        await TestDevice.EventuallyAsync(() => _b.Exists("shared.bin"), "the placeholder on b");

        _denied = true;
        _a.BeforeAdapterCall = (method, path, _) =>
            _denied && method == nameof(IPlatformAdapter.EvictAsync) && path == "shared.bin"
                ? throw new LocalContentUnreadableException(path, new UnauthorizedAccessException("Operation not permitted"))
                : Task.CompletedTask;

        await _b.Daemon.PullAsync(null, _b.PathOf("shared.bin"), true, CancellationToken.None);
        await Task.Delay(TimeSpan.FromSeconds(2));

        Assert.Equal(content, _a.Read("shared.bin"));
        Assert.Empty(ConflictCopies(_a));
        Assert.Empty(ConflictCopies(_b));

        _denied = false;
        await _a.EventuallyStateAsync("shared.bin", "placeholder");
        Assert.Empty(ConflictCopies(_a));
        Assert.Equal(content, _server.ReadFile(_mount.Id, "shared.bin"));
    }

    [Fact]
    public async Task A_refusal_is_warned_about_once_per_path_and_again_after_the_path_has_read_successfully()
    {
        var log = new CapturingLoggerFactory();
        _a.LoggerFactory = log;
        _a.Write("noisy.bin", TestDevice.Random(20_000, 4));
        await TestDevice.EventuallyAsync(() => VersionOf("noisy.bin") == 1, "the first upload");
        await _a.EventuallyStateAsync("noisy.bin", "hot");

        // An adapter names the file by its absolute path; the engine keeps one key for it all the same.
        var absolute = _a.PathOf("noisy.bin");
        _a.BeforeAdapterCall = (method, path, _) =>
            _denied && method == nameof(IPlatformAdapter.OpenReadAsync) && path == "noisy.bin"
                ? throw new LocalContentUnreadableException(absolute, new UnauthorizedAccessException("Operation not permitted"))
                : Task.CompletedTask;
        await _a.RestartAsync();

        int Warnings() => log.Entries.Count(e => e.Level == Microsoft.Extensions.Logging.LogLevel.Warning && e.Message.Contains("cannot be read right now", StringComparison.Ordinal)
            && e.Message.Contains("noisy.bin", StringComparison.Ordinal));

        _denied = true;
        _a.Write("noisy.bin", TestDevice.Random(21_000, 5));
        await TestDevice.EventuallyAsync(() => Warnings() >= 1, "the first warning");
        await Task.Delay(TimeSpan.FromSeconds(3));
        Assert.Equal(1, Warnings());

        _denied = false;
        await TestDevice.EventuallyAsync(() => VersionOf("noisy.bin") == 2, "the edit once the file can be read");

        _denied = true;
        _a.Write("noisy.bin", TestDevice.Random(22_000, 6));
        await TestDevice.EventuallyAsync(() => Warnings() >= 2, "a new warning for the new refusal");
        await Task.Delay(TimeSpan.FromSeconds(2));
        Assert.Equal(2, Warnings());
        _denied = false;
        await TestDevice.EventuallyAsync(() => VersionOf("noisy.bin") == 3, "the last edit");
    }
}
