using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Threading.Channels;
using Drive.Contracts.Nodes;
using Drive.Sync.Platform;
using Microsoft.Extensions.Logging;

namespace Drive.Sync.Folder;

/// <summary>Settings for <see cref="FolderAdapter"/>.</summary>
public sealed class FolderAdapterOptions
{
    /// <summary>How often the whole folder is compared with what was last seen, to catch events the watcher dropped.</summary>
    public TimeSpan ScanInterval { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>Whether to watch the folder for changes between scans.</summary>
    public bool UseWatcher { get; set; } = true;
}

/// <summary>Builds a <see cref="FolderAdapter"/> for each mount that is attached to an ordinary folder.</summary>
public sealed class FolderAdapterFactory : IPlatformAdapterFactory
{
    private readonly FolderAdapterOptions _options;
    private readonly ILoggerFactory? _loggerFactory;

    /// <summary>Creates the factory.</summary>
    public FolderAdapterFactory(FolderAdapterOptions? options = null, ILoggerFactory? loggerFactory = null)
    {
        _options = options ?? new FolderAdapterOptions();
        _loggerFactory = loggerFactory;
    }

    /// <inheritdoc />
    public IPlatformAdapter Create(PlatformAdapterContext context) =>
        new FolderAdapter(context, _options, _loggerFactory?.CreateLogger<FolderAdapter>());
}

/// <summary>
/// A <see cref="IPlatformAdapter"/> over an ordinary directory, for tests, the Aspire two-device setup and
/// headless machines. A placeholder is a zero-byte file recorded in a small index (see <see cref="FolderIndex"/>);
/// it is reported as not materialised, so it can never be mistaken for a real empty file and uploaded.
/// A file system watcher reports changes as they happen and a periodic scan finds the ones it dropped. Nothing
/// here can see another program open a file, so a cold file is pulled through the daemon's control API instead of
/// by opening it.
/// </summary>
/// <remarks>
/// Symbolic links are not synced. Files named <c>.drive-tmp-*</c> are the adapter's own staging files and are
/// never reported.
/// </remarks>
public sealed class FolderAdapter : IPlatformAdapter
{
    private const string TempPrefix = ".drive-tmp-";

    private readonly string _root;
    private readonly FolderIndex _index;
    private readonly FolderAdapterOptions _options;
    private readonly ILogger _log;
    private readonly object _snapshotLock = new();
    private readonly Channel<LocalEvent> _events = Channel.CreateUnbounded<LocalEvent>(
        new UnboundedChannelOptions { SingleReader = true });
    private readonly CancellationTokenSource _cts = new();


    private Dictionary<string, Entry> _snapshot = new(StringComparer.Ordinal);
    private ILocalEventSink? _sink;
    private FileSystemWatcher? _watcher;
    private Task? _pump;
    private Task? _scanLoop;

    private readonly record struct Entry(bool IsFolder, long Size, long MTimeTicks);

    /// <summary>Creates the adapter for a folder; it reports nothing until started.</summary>
    public FolderAdapter(PlatformAdapterContext context, FolderAdapterOptions options, ILogger? log = null)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(options);
        _root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(context.LocalPath));
        _options = options;
        _log = log ?? Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;
        Directory.CreateDirectory(_root);
        Directory.CreateDirectory(context.StateDirectory);
        _index = new FolderIndex(Path.Combine(context.StateDirectory, "folder-index.db"));
    }

    // ---- events ----

    /// <inheritdoc />
    public Task StartAsync(ILocalEventSink sink, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sink);
        _sink = sink;
        lock (_snapshotLock)
        {
            _snapshot = TakeSnapshot();
        }

        _pump = Task.Run(() => PumpAsync(sink, _cts.Token), CancellationToken.None);

        if (_options.UseWatcher)
        {
            var watcher = new FileSystemWatcher(_root)
            {
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size,
                InternalBufferSize = 64 * 1024,
            };
            watcher.Created += (_, e) => Guard(() => OnWatcher(LocalEventKind.Created, e.FullPath), e.FullPath);
            watcher.Changed += (_, e) => Guard(() => OnWatcher(LocalEventKind.Modified, e.FullPath), e.FullPath);
            watcher.Deleted += (_, e) => Guard(() => OnWatcher(LocalEventKind.Deleted, e.FullPath), e.FullPath);
            watcher.Renamed += (_, e) => Guard(() => OnRenamed(e.OldFullPath, e.FullPath), e.FullPath);
            watcher.Error += (_, e) =>
            {
                _log.LogWarning(e.GetException(), "The file watcher dropped events; scanning the folder.");
                _ = RunScanAsync();
            };
            watcher.EnableRaisingEvents = true;
            _watcher = watcher;
        }

        _scanLoop = Task.Run(() => ScanLoopAsync(_cts.Token), CancellationToken.None);
        return Task.CompletedTask;
    }

    private async Task PumpAsync(ILocalEventSink sink, CancellationToken ct)
    {
        try
        {
            await foreach (var localEvent in _events.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                try
                {
                    await sink.ReportAsync(localEvent, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _log.LogError(ex, "The engine could not take a local event for {Path}.", localEvent.Path);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Disposing.
        }
    }

    private async Task ScanLoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(_options.ScanInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                await RunScanAsync().ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Disposing.
        }
    }

    private Task RunScanAsync()
    {
        try
        {
            var current = TakeSnapshot();
            Dictionary<string, Entry> previous;
            lock (_snapshotLock)
            {
                previous = _snapshot;
                // The live snapshot is a copy: the scan reads `current` and `previous` with no lock while watcher
                // callbacks and engine calls keep updating the live one.
                _snapshot = new Dictionary<string, Entry>(current, StringComparer.Ordinal);
            }

            foreach (var (path, entry) in current)
            {
                if (!previous.TryGetValue(path, out var before))
                {
                    Post(LocalEventKind.Created, path);
                }
                else if (!entry.IsFolder && (before.Size != entry.Size || before.MTimeTicks != entry.MTimeTicks))
                {
                    Post(LocalEventKind.Modified, path);
                }
            }

            foreach (var path in previous.Keys)
            {
                if (!current.ContainsKey(path))
                {
                    Post(LocalEventKind.Deleted, path);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.LogWarning(ex, "A scan of {Root} failed and will run again.", _root);
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// Watcher callbacks run on thread-pool threads, where an exception ends the process. A failure to note one event
    /// is logged and the periodic scan finds the change instead.
    /// </summary>
    private void Guard(Action handler, string fullPath)
    {
        try
        {
            handler();
        }
        catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or IOException or UnauthorizedAccessException)
        {
            _log.LogError(ex, "Could not handle a file system event for {Path}; the next scan will pick the change up.", fullPath);
        }
    }

    private void OnWatcher(LocalEventKind kind, string fullPath)
    {
        if (!TryRelative(fullPath, out var rel) || IsStaging(rel) || _sink?.IsIgnored(rel) == true)
        {
            return;
        }

        if (kind == LocalEventKind.Modified && Directory.Exists(fullPath))
        {
            return;
        }

        Post(kind, rel);
    }

    internal void OnRenamed(string oldFullPath, string newFullPath)
    {
        var haveOld = TryRelative(oldFullPath, out var oldRel);
        var haveNew = TryRelative(newFullPath, out var newRel);
        if (!haveNew || IsStaging(newRel))
        {
            return;
        }

        if (!haveOld || IsStaging(oldRel))
        {
            Post(LocalEventKind.Created, newRel);
            return;
        }

        // The marks (placeholder stamps, clean records) are not touched here: they move when the engine has renamed the
        // node and tells the adapter so with MoveAsync. Until then they stay where they were, which is what lets the
        // engine recognise the move by identity after a restart as well, and a late report of a move the adapter made
        // itself cannot carry a mark onto the wrong file.
        lock (_snapshotLock)
        {
            if (!File.Exists(oldFullPath) && !Directory.Exists(oldFullPath))
            {
                RenameInSnapshot(oldRel, newRel);
            }
        }

        _events.Writer.TryWrite(new LocalEvent(LocalEventKind.Renamed, newRel, oldRel));
    }

    private void Post(LocalEventKind kind, string path) => _events.Writer.TryWrite(new LocalEvent(kind, path));

    private void RenameInSnapshot(string from, string to)
    {
        var moved = _snapshot.Where(kv => kv.Key == from || kv.Key.StartsWith(from + "/", StringComparison.Ordinal)).ToList();
        foreach (var (key, value) in moved)
        {
            _snapshot.Remove(key);
            _snapshot[to + key[from.Length..]] = value;
        }
    }

    // ---- placeholders and content ----

    /// <inheritdoc />
    public Task MaterializePlaceholderAsync(PlaceholderSpec spec, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(spec);
        var full = Resolve(spec.Path);
        if (spec.Kind == NodeKind.Folder)
        {
            if (File.Exists(full))
            {
                throw new IOException($"A file is in the way of the folder '{spec.Path}'.");
            }

            Directory.CreateDirectory(full);
            Remember(spec.Path);
            return Task.CompletedTask;
        }

        EnsureParent(full);
        var info = new FileInfo(full);
        if (info.Exists)
        {
            if (_index.GetPlaceholder(spec.Path) is null && info.Length > 0)
            {
                throw new IOException($"'{spec.Path}' holds a real file; refusing to replace it with a placeholder.");
            }

            if (info.Length > 0)
            {
                using var truncate = new FileStream(full, FileMode.Truncate, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            }
        }
        else
        {
            // The file appears already carrying its stamp: it is made beside its place, stamped, recorded, and then
            // moved in, so no one can move or copy a placeholder that does not yet say what it is.
            var staging = Path.Combine(Path.GetDirectoryName(full) ?? _root, TempPrefix + Guid.NewGuid().ToString("N"));
            using (new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
            }

            try
            {
                var fresh = StampPlaceholder(staging);
                _index.SetPlaceholder(spec.Path, spec.Size, spec.Version, fresh);
                _index.RemoveClean(spec.Path);
                File.Move(staging, full);
            }
            catch
            {
                _index.RemovePath(spec.Path);
                TryDelete(staging);
                throw;
            }

            Remember(spec.Path);
            return Task.CompletedTask;
        }

        var current = new FileInfo(full).LastWriteTimeUtc.Ticks;
        var stamp = _index.GetPlaceholderStamp(spec.Path) is var known && known > 0 && known == current ? known : StampPlaceholder(full);
        _index.SetPlaceholder(spec.Path, spec.Size, spec.Version, stamp);
        _index.RemoveClean(spec.Path);
        Remember(spec.Path);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task UpdatePlaceholderAsync(PlaceholderSpec spec, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(spec);
        // Only the index changes, and only while the zero-byte file is still there; a file that was moved or deleted
        // is not put back.
        var info = new FileInfo(Resolve(spec.Path));
        if (info.Exists && info.Length == 0 && _index.GetPlaceholder(spec.Path) is not null)
        {
            _index.SetPlaceholder(spec.Path, spec.Size, spec.Version, _index.GetPlaceholderStamp(spec.Path));
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public async Task HydrateAsync(string path, Stream content, long version, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(content);
        var full = Resolve(path);
        if (Directory.Exists(full))
        {
            throw new IOException($"'{path}' is a folder.");
        }

        EnsureParent(full);
        var staging = Path.Combine(Path.GetDirectoryName(full) ?? _root, TempPrefix + Guid.NewGuid().ToString("N"));
        try
        {
            await using (var output = new FileStream(
                staging, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, FileOptions.Asynchronous))
            {
                await content.CopyToAsync(output, cancellationToken).ConfigureAwait(false);
                await output.FlushAsync(cancellationToken).ConfigureAwait(false);
                output.Flush(flushToDisk: true);
            }

            // Checked as late as possible: a write that lands after the engine looked but before this point is kept.
            RefuseIfEdited(path, full);
            File.Move(staging, full, overwrite: true);
        }
        catch
        {
            TryDelete(staging);
            throw;
        }

        var info = new FileInfo(full);
        _index.RemovePlaceholder(path);
        _index.SetClean(path, info.Length, info.LastWriteTimeUtc.Ticks);
        Remember(path);
    }

    private void RefuseIfEdited(string path, string full)
    {
        var info = new FileInfo(full);
        if (!info.Exists)
        {
            return;
        }

        var edited = _index.GetPlaceholder(path) is not null
            ? info.Length != 0
            : _index.GetClean(path) is not { } clean || clean.Size != info.Length || clean.MTimeTicks != info.LastWriteTimeUtc.Ticks;
        if (edited)
        {
            throw new ConcurrentEditException(path);
        }
    }

    /// <inheritdoc />
    public Task EvictAsync(PlaceholderSpec placeholder, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(placeholder);
        var full = Resolve(placeholder.Path);
        if (File.Exists(full))
        {
            File.Delete(full);
        }

        return MaterializePlaceholderAsync(placeholder, cancellationToken);
    }

    /// <inheritdoc />
    public Task<bool> RemoveAsync(string path, CancellationToken cancellationToken)
    {
        var full = Resolve(path);
        if (File.Exists(full))
        {
            File.Delete(full);
            _index.RemoveTree(path);
            Forget(path);
            return Task.FromResult(true);
        }

        if (Directory.Exists(full))
        {
            if (Directory.EnumerateFileSystemEntries(full).Any())
            {
                return Task.FromResult(false);
            }

            Directory.Delete(full);
            _index.RemoveTree(path);
            Forget(path);
        }

        return Task.FromResult(true);
    }

    /// <inheritdoc />
    public Task MoveAsync(string fromPath, string toPath, CancellationToken cancellationToken)
    {
        var from = Resolve(fromPath);
        var to = Resolve(toPath);
        var sourceIsFile = File.Exists(from);
        var sourceIsFolder = Directory.Exists(from);
        if (!sourceIsFile && !sourceIsFolder)
        {
            // Already moved, or never there: replaying a move after a crash is not an error. When the file is at the
            // destination, the move was the user's and the adapter's marks still name the old path: they follow now.
            if (File.Exists(to) || Directory.Exists(to))
            {
                _index.MoveTree(fromPath, toPath);
                lock (_snapshotLock)
                {
                    RenameInSnapshot(fromPath, toPath);
                }
            }

            return Task.CompletedTask;
        }

        EnsureParent(to);
        if (sourceIsFile)
        {
            File.Move(from, to);
        }
        else
        {
            Directory.Move(from, to);
        }

        _index.MoveTree(fromPath, toPath);
        lock (_snapshotLock)
        {
            RenameInSnapshot(fromPath, toPath);
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task<Stream> OpenReadAsync(string path, CancellationToken cancellationToken)
    {
        var full = Resolve(path);
        var info = new FileInfo(full);
        if (!info.Exists)
        {
            throw new FileNotFoundException($"'{path}' does not exist.");
        }

        if (_index.GetPlaceholder(path) is not null && info.Length == 0)
        {
            throw new InvalidOperationException($"'{path}' is a placeholder and has no content to read.");
        }

        Stream stream = new FileStream(
            full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 81920, FileOptions.Asynchronous | FileOptions.SequentialScan);
        return Task.FromResult(stream);
    }

    /// <inheritdoc />
    public Task MarkCleanAsync(string path, CancellationToken cancellationToken)
    {
        var info = new FileInfo(Resolve(path));
        if (info.Exists)
        {
            _index.SetClean(path, info.Length, info.LastWriteTimeUtc.Ticks);
        }

        return Task.CompletedTask;
    }

    // ---- state ----

    /// <inheritdoc />
    public Task<LocalState> GetStateAsync(string path, CancellationToken cancellationToken) =>
        Task.FromResult(StateOf(path, Resolve(path)));

    private LocalState StateOf(string path, string full)
    {
        var dir = new DirectoryInfo(full);
        if (dir.Exists)
        {
            return dir.LinkTarget is null
                ? new LocalState(true, NodeKind.Folder, true, false, 0, new DateTimeOffset(dir.LastWriteTimeUtc, TimeSpan.Zero))
                : LocalState.Missing;
        }

        var info = new FileInfo(full);
        if (info.LinkTarget is not null)
        {
            return LocalState.Missing;
        }

        if (!info.Exists)
        {
            return StateOfMissing(path);
        }

        var modified = new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero);
        var ticks = info.LastWriteTimeUtc.Ticks;
        string? movedFrom = null;
        var placeholder = _index.GetPlaceholder(path);

        // A placeholder that was renamed carries its stamp with it, so a zero-byte file whose stamp belongs to a
        // placeholder that is no longer where it was is that placeholder, moved. Nothing here depends on timing.
        if (placeholder is null && info.Length == 0
            && _index.FindPlaceholderByStamp(ticks) is { } from && from != path && !PathExists(from))
        {
            movedFrom = from;
            placeholder = _index.GetPlaceholder(from);
        }

        if (placeholder is { } cold)
        {
            if (info.Length == 0)
            {
                return new LocalState(true, NodeKind.File, false, false, cold.Size, modified, movedFrom);
            }

            // Someone wrote into the placeholder: it is a real file now, with edits nothing has uploaded.
            if (movedFrom is null)
            {
                _index.RemovePlaceholder(path);
            }
        }

        var clean = _index.GetClean(path);
        if (clean is null && info.Length > 0)
        {
            // Likewise a hydrated file keeps its size and modification time through a rename.
            var moved = _index.FindCleanPaths(info.Length, ticks).Where(p => p != path && !PathExists(p)).ToList();
            if (moved.Count == 1)
            {
                movedFrom = moved[0];
                clean = _index.GetClean(moved[0]);
            }
        }

        var dirty = clean is null || clean.Value.Size != info.Length || clean.Value.MTimeTicks != ticks;
        return new LocalState(true, NodeKind.File, true, dirty, info.Length, modified, movedFrom);
    }

    /// <summary>
    /// A path with nothing at it. If the index remembers a file there, look for it elsewhere by the identity it
    /// carries: a placeholder's stamp, or a hydrated file's size and modification time. A file found is a move; no
    /// file found means the user deleted it, and the index forgets it.
    /// </summary>
    private LocalState StateOfMissing(string path)
    {
        if (_index.GetPlaceholder(path) is not null)
        {
            var stamp = _index.GetPlaceholderStamp(path);
            var found = stamp > 0 ? FindFile(info => info.Length == 0 && info.LastWriteTimeUtc.Ticks == stamp) : null;
            if (found is not null)
            {
                return LocalState.Missing with { MovedTo = found };
            }

            _index.RemovePath(path);
            return LocalState.Missing;
        }

        if (_index.GetClean(path) is { } clean)
        {
            var found = FindFile(info => info.Length == clean.Size && info.LastWriteTimeUtc.Ticks == clean.MTimeTicks);
            if (found is not null)
            {
                return LocalState.Missing with { MovedTo = found };
            }

            _index.RemovePath(path);
        }

        return LocalState.Missing;
    }

    private bool PathExists(string path)
    {
        var full = Resolve(path);
        return File.Exists(full) || Directory.Exists(full);
    }

    /// <summary>The first file with no index entry of its own that satisfies <paramref name="match"/>.</summary>
    private string? FindFile(Func<FileInfo, bool> match)
    {
        var pending = new Stack<string>();
        pending.Push(string.Empty);
        while (pending.TryPop(out var folder))
        {
            IEnumerable<FileSystemInfo> children;
            try
            {
                children = new DirectoryInfo(Resolve(folder)).EnumerateFileSystemInfos().ToList();
            }
            catch (DirectoryNotFoundException)
            {
                continue;
            }

            foreach (var child in children)
            {
                var rel = folder.Length == 0 ? child.Name : folder + "/" + child.Name;
                if (IsStaging(child.Name) || child.LinkTarget is not null || _sink?.IsIgnored(rel) == true)
                {
                    continue;
                }

                if (child is DirectoryInfo)
                {
                    pending.Push(rel);
                }
                else if (child is FileInfo file && match(file)
                    && _index.GetPlaceholder(rel) is null && _index.GetClean(rel) is null)
                {
                    return rel;
                }
            }
        }

        return null;
    }

    /// <summary>
    /// Gives a new placeholder file a modification time nothing else has, recorded in the index. A rename keeps the
    /// time, so it is what lets a moved placeholder be told from a new empty file.
    /// </summary>
    private long StampPlaceholder(string full)
    {
        var origin = new DateTime(2001, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        long ticks = 0;
        for (var attempt = 0; attempt < 8; attempt++)
        {
            var seconds = RandomNumberGenerator.GetInt32(1, int.MaxValue);
            var millis = RandomNumberGenerator.GetInt32(0, 1000);
            File.SetLastWriteTimeUtc(full, origin.AddSeconds(seconds).AddMilliseconds(millis));
            ticks = new FileInfo(full).LastWriteTimeUtc.Ticks;
            if (_index.FindPlaceholderByStamp(ticks) is null)
            {
                break;
            }
        }

        return ticks;
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<LocalEntry> EnumerateAsync(
        string folderPath, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var full = Resolve(folderPath);
        if (!Directory.Exists(full))
        {
            yield break;
        }

        foreach (var entry in new DirectoryInfo(full).EnumerateFileSystemInfos())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (IsStaging(entry.Name) || entry.LinkTarget is not null)
            {
                continue;
            }

            var rel = folderPath.Length == 0 ? entry.Name : folderPath + "/" + entry.Name;
            var state = StateOf(rel, entry.FullName);
            if (state.Exists)
            {
                yield return new LocalEntry(rel, state.Kind, state.IsMaterialized);
            }
        }

        await Task.CompletedTask.ConfigureAwait(false);
    }

    // ---- plumbing ----

    private string Resolve(string path)
    {
        if (path.Length == 0)
        {
            return _root;
        }

        foreach (var segment in path.Split('/'))
        {
            if (segment.Length == 0 || segment is "." or "..")
            {
                throw new ArgumentException($"'{path}' is not a mount-relative path.", nameof(path));
            }
        }

        return Path.Combine(_root, path.Replace('/', Path.DirectorySeparatorChar));
    }

    private bool TryRelative(string fullPath, out string relative)
    {
        relative = Path.GetRelativePath(_root, fullPath).Replace(Path.DirectorySeparatorChar, '/');
        return relative != "." && !relative.StartsWith("../", StringComparison.Ordinal) && relative != "..";
    }

    private static bool IsStaging(string relOrName) =>
        relOrName.StartsWith(TempPrefix, StringComparison.Ordinal)
        || relOrName.Contains("/" + TempPrefix, StringComparison.Ordinal);

    private void EnsureParent(string full)
    {
        var parent = Path.GetDirectoryName(full);
        if (parent is not null)
        {
            Directory.CreateDirectory(parent);
        }
    }

    /// <summary>Records the adapter's own change, so the next scan does not report it as one made by the user.</summary>
    private void Remember(string path)
    {
        var full = Resolve(path);
        var entry = Describe(full);
        if (entry is null)
        {
            return;
        }

        lock (_snapshotLock)
        {
            _snapshot[path] = entry.Value;
        }
    }

    private void Forget(string path)
    {
        lock (_snapshotLock)
        {
            _snapshot.Remove(path);
        }
    }

    private static Entry? Describe(string full)
    {
        var dir = new DirectoryInfo(full);
        if (dir.Exists)
        {
            return new Entry(true, 0, 0);
        }

        var info = new FileInfo(full);
        return info.Exists ? new Entry(false, info.Length, info.LastWriteTimeUtc.Ticks) : null;
    }

    private Dictionary<string, Entry> TakeSnapshot()
    {
        var snapshot = new Dictionary<string, Entry>(StringComparer.Ordinal);
        var pending = new Stack<string>();
        pending.Push(string.Empty);
        while (pending.TryPop(out var folder))
        {
            var full = Resolve(folder);
            DirectoryInfo directory = new(full);
            IEnumerable<FileSystemInfo> children;
            try
            {
                children = directory.EnumerateFileSystemInfos().ToList();
            }
            catch (DirectoryNotFoundException)
            {
                continue;
            }

            foreach (var child in children)
            {
                if (IsStaging(child.Name) || child.LinkTarget is not null)
                {
                    continue;
                }

                var rel = folder.Length == 0 ? child.Name : folder + "/" + child.Name;
                if (_sink?.IsIgnored(rel) == true)
                {
                    continue;
                }

                if (child is DirectoryInfo)
                {
                    snapshot[rel] = new Entry(true, 0, 0);
                    pending.Push(rel);
                }
                else if (child is FileInfo file)
                {
                    snapshot[rel] = new Entry(false, file.Length, file.LastWriteTimeUtc.Ticks);
                }
            }
        }

        return snapshot;
    }

    private void TryDelete(string file)
    {
        try
        {
            File.Delete(file);
        }
        catch (IOException ex)
        {
            _log.LogWarning(ex, "Could not delete the staging file {File}.", file);
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        _watcher?.Dispose();
        await _cts.CancelAsync().ConfigureAwait(false);
        _events.Writer.TryComplete();
        if (_scanLoop is not null)
        {
            await _scanLoop.ConfigureAwait(false);
        }

        if (_pump is not null)
        {
            await _pump.ConfigureAwait(false);
        }

        _index.Dispose();
        _cts.Dispose();
    }
}
