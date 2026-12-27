using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace Drive.Sync.FileProvider;

/// <summary>
/// Watches the user-visible folder of a domain and reports the paths whose content may have changed once they have
/// been quiet for a moment. The system reports edits to the extension on its own schedule, which can be minutes
/// away; the daemon is not sandboxed and sees the file system events straight away.
/// </summary>
internal sealed class DomainWatcher : IAsyncDisposable
{
    private readonly string _root;
    private readonly TimeSpan _quiet;
    private readonly Func<string, CancellationToken, Task> _onPath;
    private readonly Func<string, bool> _isIgnored;
    private readonly Action<string> _noteRetentionChange;
    private readonly Action? _retentionEventsLost;
    private readonly ILogger _log;
    private readonly ConcurrentDictionary<string, long> _lastEvent = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _cts = new();
    private FileSystemWatcher? _watcher;
    private Task? _loop;

    public DomainWatcher(
        string root, TimeSpan quiet, Func<string, CancellationToken, Task> onPath, Func<string, bool> isIgnored, ILogger log, Action<string>? noteRetentionChange = null, Action? retentionEventsLost = null)
    {
        _root = Path.TrimEndingDirectorySeparator(root);
        _quiet = quiet;
        _onPath = onPath;
        _isIgnored = isIgnored;
        _noteRetentionChange = noteRetentionChange ?? IgnoreRetentionChange;
        _retentionEventsLost = retentionEventsLost;
        _log = log;
    }

    public void Start()
    {
        var watcher = new FileSystemWatcher(_root)
        {
            IncludeSubdirectories = true,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size,
            InternalBufferSize = 64 * 1024,
        };
        watcher.Created += (_, e) => Note(e.FullPath);
        watcher.Changed += (_, e) => Note(e.FullPath);
        watcher.Deleted += (_, e) => Note(e.FullPath, retentionOnly: true);
        watcher.Renamed += (_, e) =>
        {
            Note(e.OldFullPath, retentionOnly: true);
            Note(e.FullPath);
        };
        watcher.Error += (_, e) =>
        {
            _retentionEventsLost?.Invoke();
            _log.LogWarning(e.GetException(), "The domain folder watcher dropped events.");
        };
        watcher.EnableRaisingEvents = true;
        _watcher = watcher;
        _loop = Task.Run(() => RunAsync(_cts.Token), CancellationToken.None);
    }

    /// <summary>Notes a path as changed; used by the file system events and by tests.</summary>
    internal void Note(string fullPath, bool retentionOnly = false)
    {
        var relative = Path.GetRelativePath(_root, fullPath).Replace(Path.DirectorySeparatorChar, '/');
        if (relative is "." or "" || relative.StartsWith("../", StringComparison.Ordinal))
        {
            return;
        }

        _noteRetentionChange(relative);
        if (retentionOnly || _isIgnored(relative))
        {
            return;
        }

        _log.LogDebug("File system event for {Path}.", relative);
        _lastEvent[relative] = Environment.TickCount64;
    }

    private static void IgnoreRetentionChange(string _) { }

    private async Task RunAsync(CancellationToken ct)
    {
        var tick = TimeSpan.FromMilliseconds(Math.Max(20, _quiet.TotalMilliseconds / 3));
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(tick, ct).ConfigureAwait(false);
                var now = Environment.TickCount64;
                foreach (var (path, last) in _lastEvent)
                {
                    if (now - last < _quiet.TotalMilliseconds || !_lastEvent.TryRemove(new KeyValuePair<string, long>(path, last)))
                    {
                        continue;
                    }

                    try
                    {
                        await _onPath(path, ct).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        // One path that cannot be looked at (a locked catalog, an unreadable file) must not end the loop for
                        // every path after it.
                        _log.LogWarning(ex, "Could not look at {Path} after a change.", path);
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Stopping.
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _cts.CancelAsync().ConfigureAwait(false);
        _watcher?.Dispose();
        if (_loop is not null)
        {
            await _loop.ConfigureAwait(false);
        }

        _cts.Dispose();
    }
}
