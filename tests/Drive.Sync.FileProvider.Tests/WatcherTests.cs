using Drive.Sync.FileProvider.Tests.Support;
using Microsoft.Extensions.Logging.Abstractions;

namespace Drive.Sync.FileProvider.Tests;

public sealed class WatcherTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "fw" + Guid.NewGuid().ToString("N")[..8]);

    public WatcherTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Fact]
    public async Task One_path_that_throws_does_not_stop_the_paths_after_it()
    {
        var seen = new List<string>();
        var gate = new object();
        await using var watcher = new DomainWatcher(
            _dir,
            TimeSpan.FromMilliseconds(50),
            (path, _) =>
            {
                lock (gate)
                {
                    seen.Add(path);
                }

                return path.EndsWith("bad.txt", StringComparison.Ordinal)
                    ? throw new Microsoft.Data.Sqlite.SqliteException("locked", 5)
                    : Task.CompletedTask;
            },
            _ => false,
            NullLogger.Instance);
        watcher.Start();

        // The file system's own events are not relied on (and not needed): the loop under test is what reacts to a noted path.
        watcher.Note(Path.Combine(_dir, "bad.txt"));
        await Wait.UntilAsync(() => { lock (gate) { return seen.Any(p => p.EndsWith("bad.txt", StringComparison.Ordinal)); } }, "the failing path to be looked at");
        watcher.Note(Path.Combine(_dir, "good.txt"));

        await Wait.UntilAsync(() => { lock (gate) { return seen.Any(p => p.EndsWith("good.txt", StringComparison.Ordinal)); } }, "the path after the failure");
    }
}
