using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;
using Drive.Contracts;
using Drive.Contracts.Nodes;
using Drive.Sync.Platform;
using Microsoft.Extensions.Logging;
using Microsoft.Win32.SafeHandles;

namespace Drive.Sync.Folder;

/// <summary>Settings for <see cref="FolderAdapter"/>.</summary>
public sealed class FolderAdapterOptions
{
    /// <summary>How often the whole folder is compared with what was last seen, to catch events the watcher dropped.</summary>
    public TimeSpan ScanInterval { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>Whether to watch the folder for changes between scans.</summary>
    public bool UseWatcher { get; set; } = true;

    /// <summary>
    /// Whether names that differ only in case or Unicode normalisation are one file here. Null (the default) asks the
    /// file system the mount lives on. Tests set it to get the same behaviour on every platform.
    /// </summary>
    public bool? FoldNames { get; set; }

    /// <summary>
    /// Whether the file system records reads in a file's access time well enough to tell a file in use from a cold one.
    /// Null (the default) asks the file system the mount lives on. Tests set it to get the same behaviour everywhere.
    /// </summary>
    public bool? AccessTimes { get; set; }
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
/// <para>Symbolic links are not synced, and no operation follows one: see <see cref="FolderFs"/>. Files named
/// <c>.drive-tmp-*</c> are the adapter's own staging files and are never reported; <c>.drive-mount-id</c> at the root
/// says which mount the folder belongs to.</para>
/// <para>Every change to a file is ordered so a crash at any step leaves something the next start reads correctly:
/// the index records what a file is about to become before the file changes (a hydrated file's clean size and time,
/// an evicted file's placeholder mark), and the content itself is swapped in with one atomic rename. A half-finished
/// hydrate or evict therefore reads as the old clean file or the new one, never as a missing path and never as an
/// edit.</para>
/// </remarks>
public sealed class FolderAdapter : IPlatformAdapter
{
    /// <inheritdoc />
    public string? IgnoredCleanupRoot => _root;

    private const string TempPrefix = ".drive-tmp-";
    private const string MarkerName = ".drive-mount-id";
    private const string MountMetaKey = "mount";

    private readonly string _root;
    private readonly string _mountId;
    private readonly FolderFs _fs;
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
    private (bool Case, bool Normalization)? _folding;
    private bool? _accessTimes;

    // Set once the adapter starts reporting and the engine starts changing files. Recovering interrupted replacements
    // after that could see a journal written a moment before its file moves and drop it; it only runs before.
    private volatile bool _started;

    private readonly record struct Entry(bool IsFolder, long Size, long MTimeTicks);

    /// <summary>
    /// Creates the adapter for a folder; it reports nothing until started. It does not create the folder: a mount
    /// folder that is missing (an unmounted volume) must stay missing until <see cref="EstablishRootAsync"/> says otherwise.
    /// </summary>
    public FolderAdapter(PlatformAdapterContext context, FolderAdapterOptions options, ILogger? log = null)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(options);
        _root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(context.LocalPath));
        _mountId = context.MountId.ToString();
        _fs = new FolderFs(_root);
        _options = options;
        _log = log ?? Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;
        Directory.CreateDirectory(context.StateDirectory);
        _index = new FolderIndex(Path.Combine(context.StateDirectory, "folder-index.db"));
    }

    /// <summary>The file system layer, for tests that interleave a change with an operation.</summary>
    internal FolderFs FileSystem => _fs;

    /// <summary>
    /// Called with a step name at each point of a multi-step change ("evict:marked", "hydrate:recorded", ...). A test
    /// throws from it to stand in for the process being killed there.
    /// </summary>
    internal Action<string>? Step { get; set; }

    // ---- the mount root ----

    /// <inheritdoc />
    public Task<LocalRootState> CheckRootAsync(CancellationToken cancellationToken)
    {
        if (!_fs.RootExists())
        {
            return Task.FromResult(new LocalRootState(
                LocalRootStatus.Missing, $"The mount folder '{_root}' is missing (an unmounted volume, or a folder that was moved or deleted)."));
        }

        string? marker;
        try
        {
            marker = ReadMarker();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Task.FromResult(new LocalRootState(LocalRootStatus.Missing, $"The mount folder '{_root}' cannot be read: {ex.Message}"));
        }

        if (marker is null)
        {
            if (_index.GetMeta(MountMetaKey) is null && _index.HasEntries() && RootHasEntries())
            {
                // Written by a build from before root markers: the index and the folder both hold this mount's files,
                // so the folder is the one that was attached. It is marked now instead of being refused.
                _log.LogInformation("Marking {Root} as the folder of mount {Mount}.", _root, _mountId);
                WriteMarker();
                _index.SetMeta(MountMetaKey, _mountId);
                return Task.FromResult(LocalRootState.ReadyState);
            }

            return Task.FromResult(new LocalRootState(
                LocalRootStatus.Unmarked,
                $"The folder '{_root}' does not carry this mount's mark ({MarkerName}); it may have been replaced or restored from elsewhere."));
        }

        if (!string.Equals(marker, _mountId, StringComparison.Ordinal))
        {
            return Task.FromResult(new LocalRootState(LocalRootStatus.Foreign, $"The folder '{_root}' belongs to another mount ({marker})."));
        }

        if (!_started)
        {
            RecoverAsides();
        }

        return Task.FromResult(_index.GetMeta(MountMetaKey) == _mountId
            ? LocalRootState.ReadyState
            : new LocalRootState(LocalRootStatus.Reset, $"The adapter's records for '{_root}' were lost; rebuilding them from the server."));
    }

    /// <inheritdoc />
    public Task EstablishRootAsync(CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(_root);
        var marker = ReadMarker();
        if (marker is not null && !string.Equals(marker, _mountId, StringComparison.Ordinal))
        {
            throw new IOException($"The folder '{_root}' belongs to another mount ({marker}). Choose another folder, or delete {MarkerName} in it to reuse it.");
        }

        if (marker is null)
        {
            WriteMarker();
        }

        if (!_started)
        {
            RecoverAsides();
        }

        _index.SetMeta(MountMetaKey, _mountId);
        return Task.CompletedTask;
    }

    private string? ReadMarker()
    {
        if (_fs.Stat(MarkerName) is not { IsFolder: false })
        {
            return null;
        }

        using var handle = _fs.OpenRead(MarkerName);
        using var stream = new FileStream(handle, FileAccess.Read, 256);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd().Trim();
    }

    private void WriteMarker()
    {
        var staging = TempPrefix + Guid.NewGuid().ToString("N");
        try
        {
            using (var handle = _fs.CreateNew(staging))
            using (var stream = new FileStream(handle, FileAccess.Write, 256))
            {
                stream.Write(Encoding.UTF8.GetBytes(_mountId + "\n"));
                stream.Flush(flushToDisk: true);
            }

            _fs.ReplaceOwn(staging, MarkerName);
        }
        catch
        {
            TryUnlink(staging);
            throw;
        }
    }

    private bool RootHasEntries() =>
        new DirectoryInfo(_root).EnumerateFileSystemInfos().Any(e => !IsInternal(e.Name));

    /// <inheritdoc />
    public string NameKey(string name)
    {
        var (foldCase, foldNormalization) = _folding ??= ProbeFolding();
        var key = foldNormalization ? name.Normalize(NormalizationForm.FormC) : name;
        return foldCase ? key.ToUpperInvariant() : key;
    }

    /// <inheritdoc />
    public bool FoldsNormalization => (_folding ??= ProbeFolding()).Normalization;

    /// <summary>Asks the file system under the root whether it treats case and normalisation variants as one name.</summary>
    private (bool Case, bool Normalization) ProbeFolding()
    {
        if (_options.FoldNames is { } fold)
        {
            return (fold, fold);
        }

        if (!_fs.RootExists())
        {
            return (true, true);
        }

        // Both spellings are written out, not derived with Normalize: the probe must hold whatever the runtime can do.
        var stem = TempPrefix + "probe-" + Guid.NewGuid().ToString("N")[..8] + "a";
        var probe = stem + "\u00E9";
        try
        {
            using (_fs.CreateNew(probe))
            {
            }

            var foldsCase = _fs.Stat(probe.ToUpperInvariant()) is not null;
            var foldsNormalization = _fs.Stat(stem + "e\u0301") is not null;
            return (foldsCase, foldsNormalization);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.LogWarning(ex, "Could not ask {Root} how it compares names; treating names that differ in case as one.", _root);
            return (true, true);
        }
        finally
        {
            TryUnlink(probe);
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// True when the file system moves a file's access time on a read that comes long after the last one. Linux's
    /// default (relatime) does, at most once a day, which is fine against an age counted in days. APFS by default moves
    /// it only while it is older than the last modification, so a file read every day still shows the first read after
    /// its last change. There and under noatime, age-based eviction uses local activity in marked projects.
    /// </remarks>
    public bool ReportsAccess => MaintenanceAccessTimes == true;

    /// <inheritdoc />
    public bool? MaintenanceAccessTimes
    {
        get
        {
            if (_accessTimes is { } known)
            {
                return known;
            }

            // Asked again next time when the folder could not be asked now (missing, unreadable): a guess would stick.
            var probed = ProbeAccessTimes();
            if (probed is { } answer)
            {
                _accessTimes = answer;
            }

            return probed;
        }
    }

    /// <summary>
    /// Reads a file whose access time is two days old but newer than its last change, and looks whether the read moved
    /// it. Null when the file system could not be asked.
    /// </summary>
    private bool? ProbeAccessTimes()
    {
        if (_options.AccessTimes is { } configured)
        {
            return configured;
        }

        if (!_fs.RootExists())
        {
            return null;
        }

        var probe = TempPrefix + "atime-" + Guid.NewGuid().ToString("N")[..8];
        try
        {
            var now = DateTime.UtcNow;
            using (var handle = _fs.CreateNew(probe))
            {
                RandomAccess.Write(handle, "x"u8, 0);
                File.SetLastWriteTimeUtc(handle, now - TimeSpan.FromDays(3));
                File.SetLastAccessTimeUtc(handle, now - TimeSpan.FromDays(2));
            }

            using (var handle = _fs.OpenRead(probe))
            {
                var buffer = new byte[1];
                _ = RandomAccess.Read(handle, buffer, 0);
            }

            return _fs.Stat(probe) is { ATimeTicks: > 0 } found ? found.ATimeTicks > (now - TimeSpan.FromDays(1)).Ticks : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.LogWarning(ex, "Could not ask {Root} whether it records reads; not evicting files for age for now.", _root);
            return null;
        }
        finally
        {
            TryUnlink(probe);
        }
    }

    // ---- events ----

    /// <inheritdoc />
    public Task StartAsync(ILocalEventSink sink, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sink);
        _sink = sink;
        _started = true;
        lock (_snapshotLock)
        {
            // Nothing of the adapter's own is in flight before it starts, so staging files left by a crash can go.
            _snapshot = TakeSnapshot(removeStaging: true);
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
                sink.RetentionEventsLost();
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
            if (!_fs.RootExists())
            {
                // A root that went away (an ejected volume, a moved folder) says nothing about the files in it: no
                // deletions are posted and the last snapshot is kept, so the files' return is not reported as new.
                return Task.CompletedTask;
            }

            var current = TakeSnapshot(removeStaging: false);
            if (!_fs.RootExists())
            {
                // It went while the walk ran: what the walk missed is not gone, and the last full snapshot is kept.
                return Task.CompletedTask;
            }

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
        if (!TryRelative(fullPath, out var rel) || IsInternalPath(rel))
        {
            return;
        }

        if (kind == LocalEventKind.Modified && Directory.Exists(fullPath))
        {
            return;
        }

        _sink?.NoteRetentionChange(rel);
        if (_sink?.IsIgnored(rel) != true)
        {
            Post(kind, rel);
        }
    }

    internal void OnRenamed(string oldFullPath, string newFullPath)
    {
        var haveOld = TryRelative(oldFullPath, out var oldRel);
        var haveNew = TryRelative(newFullPath, out var newRel);
        if (haveOld && !IsInternalPath(oldRel))
        {
            _sink?.NoteRetentionChange(oldRel);
        }

        if (!haveNew || IsInternalPath(newRel))
        {
            return;
        }

        _sink?.NoteRetentionChange(newRel);
        if (!haveOld || IsInternalPath(oldRel))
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
        var existing = _fs.Stat(spec.Path);
        if (spec.Kind == NodeKind.Folder)
        {
            if (existing is { IsFolder: false })
            {
                throw new IOException($"A file is in the way of the folder '{spec.Path}'.");
            }

            _fs.CreateDirectory(spec.Path);
            Remember(spec.Path);
            return Task.CompletedTask;
        }

        long stamp;
        if (existing is { } entry)
        {
            if (entry.IsFolder)
            {
                throw new IOException($"A folder is in the way of the file '{spec.Path}'.");
            }

            if (entry.Length > 0)
            {
                // Content here is either a real file or bytes someone wrote into a placeholder. Neither is replaced:
                // the only copy of an edit is never emptied.
                throw _index.GetPlaceholder(spec.Path) is not null
                    ? new ConcurrentEditException(spec.Path)
                    : new IOException($"'{spec.Path}' holds a real file; refusing to replace it with a placeholder.");
            }

            var known = _index.GetPlaceholderStamp(spec.Path);
            if (known > 0 && known == entry.MTimeTicks)
            {
                stamp = known;
            }
            else
            {
                using var handle = _fs.OpenRead(spec.Path);
                stamp = StampPlaceholder(handle);
            }
        }
        else
        {
            // A new placeholder appears already carrying its stamp and its record: it is made beside its place,
            // stamped, recorded, and only then renamed in, so nothing can move or copy one that does not yet say what
            // it is. The rename refuses to replace anything that appeared at the path meanwhile.
            var staging = StagingBeside(spec.Path);
            try
            {
                using (var handle = _fs.CreateNew(staging))
                {
                    stamp = StampPlaceholder(handle);
                }

                _index.SetPlaceholder(spec.Path, spec.Size, spec.Version, stamp);
                _index.RemoveClean(spec.Path);
                Step?.Invoke("placeholder:recorded");
                _fs.Rename(staging, spec.Path);
            }
            catch
            {
                _index.RemovePath(spec.Path);
                TryUnlink(staging);
                throw;
            }

            Remember(spec.Path);
            return Task.CompletedTask;
        }

        _index.SetPlaceholder(spec.Path, spec.Size, spec.Version, stamp);
        _index.RemoveClean(spec.Path);
        Remember(spec.Path);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task UpdatePlaceholderAsync(PlaceholderSpec spec, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(spec);

        // Only the record changes, and only while the zero-byte placeholder is still there: one that was moved or
        // deleted is not put back, and one that has been written into is left for the engine to settle.
        if (_fs.Stat(spec.Path) is not { IsFolder: false } entry || _index.GetPlaceholder(spec.Path) is null)
        {
            return Task.CompletedTask;
        }

        if (entry.Length > 0)
        {
            throw new ConcurrentEditException(spec.Path);
        }

        _index.SetPlaceholder(spec.Path, spec.Size, spec.Version, _index.GetPlaceholderStamp(spec.Path));
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public async Task HydrateAsync(string path, Stream content, long version, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(content);
        if (_fs.Stat(path) is { IsFolder: true })
        {
            throw new IOException($"'{path}' is a folder.");
        }

        var staging = StagingBeside(path);
        var previousClean = _index.GetClean(path);
        var recorded = false;
        try
        {
            long length;
            long mtime;
            string hash;
            long stagedIno;
            // Beside a file that is there: a folder the user deleted meanwhile is not made again for it.
            var handle = _fs.CreateNew(staging, createParents: false);
            await using (var output = new FileStream(handle, FileAccess.Write, 81920))
            {
                using var hasher = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
                var buffer = new byte[81920];
                int read;
                while ((read = await content.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
                {
                    hasher.AppendData(buffer, 0, read);
                    await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                }

                await output.FlushAsync(cancellationToken).ConfigureAwait(false);
                output.Flush(flushToDisk: true);
                length = output.Length;
                mtime = File.GetLastWriteTimeUtc(handle).Ticks;
                hash = Convert.ToHexStringLower(hasher.GetHashAndReset());
                stagedIno = FolderFs.IdentityOf(handle).Ino;
            }

            // Checked as late as possible: a write that lands after the engine looked but before this point is kept.
            RefuseIfEdited(path);
            var expected = _fs.Stat(path);
            var stamp = _index.GetPlaceholder(path) is not null ? _index.GetPlaceholderStamp(path) : (long?)null;
            var clean = _index.GetClean(path);

            // The clean record goes first and the content second: a crash between them leaves the old file (a
            // placeholder, or the old clean copy, which then reads as changed and is hashed, never lost). Which file
            // object it is gets recorded once it is in place.
            _index.SetClean(path, new CleanRecord(length, mtime, stagedIno, 0, hash));
            recorded = true;
            Step?.Invoke("hydrate:recorded");

            // Replaced only if what is there is still the placeholder or the clean copy that was checked: an editor's
            // save that lands at any moment is moved back, never overwritten.
            // Nothing there means the user deleted or moved the placeholder: it is not brought back.
            var outcome = ReplaceContent(staging, path, expected, (displaced, open) =>
                (displaced is { IsFolder: false, Length: 0 } d && stamp == d.MTimeTicks)
                || DisplacedIsClean(clean, displaced, open));
            if (outcome == ReplaceOutcome.Refused)
            {
                throw new ConcurrentEditException(path);
            }
        }
        catch
        {
            TryUnlink(staging);
            if (recorded)
            {
                RestoreClean(path, previousClean);
            }

            throw;
        }

        Step?.Invoke("hydrate:swapped");
        _index.RemovePlaceholder(path);
        RecordIdentity(path);
        Remember(path);
    }

    /// <summary>Adds which file object is at <paramref name="path"/> to its clean record, when it is still the recorded content.</summary>
    private void RecordIdentity(string path, FolderFs? guardedFs = null)
    {
        if ((guardedFs ?? _fs).Stat(path) is { IsFolder: false } entry && _index.GetClean(path) is { } clean
            && clean.Size == entry.Length && clean.MTimeTicks == entry.MTimeTicks
            && (clean.Ino == 0 || clean.Ino == entry.Ino))
        {
            _index.SetClean(path, clean with { Ino = entry.Ino, CTimeTicks = entry.CTimeTicks });
        }
    }

    /// <summary>
    /// Whether an entry just moved out of the way (read through <paramref name="open"/>) is the clean copy and may go. Length
    /// and time are not proof: a save can put both back. It must be the same file object, and its bytes must hash to
    /// what was recorded; without a recorded hash it is not known, and stays.
    /// </summary>
    private static bool DisplacedIsClean(CleanRecord? clean, FsEntry? displaced, Func<Stream> open)
    {
        if (clean is not { Hash: { } hash } k || displaced is not { IsFolder: false, IsOther: false } d
            || k.Size != d.Length || k.MTimeTicks != d.MTimeTicks || (k.Ino != 0 && k.Ino != d.Ino))
        {
            return false;
        }

        using var stream = open();
        var actual = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(stream));
        return string.Equals(actual, hash, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Swaps <paramref name="staging"/> in for <paramref name="path"/> through <see cref="FolderFs.ReplaceChecked"/>,
    /// with the aside name journalled first so a crash between its steps is finished by <see cref="RecoverAsides"/>.
    /// </summary>
    private ReplaceOutcome ReplaceContent(string staging, string path, FsEntry? expected, Func<FsEntry?, Func<Stream>, bool> displacedIsExpected, FolderFs? guardedFs = null)
    {
        var fs = guardedFs ?? _fs;
        var aside = AsideBeside(path);
        _index.AddAside(aside, path, expected?.Length ?? -1, expected?.MTimeTicks ?? -1, ino: expected?.Ino ?? 0);
        try
        {
            Step?.Invoke("replace:journalled");
            return fs.ReplaceChecked(staging, path, aside, displacedIsExpected);
        }
        catch
        {
            // Failed part way and put back: the clean copy was moved twice, which moved its change time, and nothing
            // judged its content. The record follows it when it is still the same object, length and time.
            RecordIdentity(path, fs);
            throw;
        }
        finally
        {
            if (fs.Stat(aside) is null)
            {
                _index.RemoveAside(aside);
            }
        }
    }

    /// <summary>
    /// Finishes replacements a crash interrupted. A displaced entry whose name is empty goes back; one whose name holds
    /// the new file is removed only if it is exactly what was checked before the swap, and otherwise is kept under a
    /// visible recovered name. Runs before anything reads the tree.
    /// </summary>
    private void RecoverAsides()
    {
        foreach (var (aside, target, size, mtime, removing, ino) in _index.ListAsides())
        {
            if (_fs.Stat(aside) is { IsFolder: false } displaced)
            {
                var expected = displaced.Length == size && displaced.MTimeTicks == mtime && (ino == 0 || displaced.Ino == ino);
                if (removing && expected)
                {
                    // A removal of the checked entry that stopped halfway: finish it.
                    _fs.Unlink(aside);
                }
                else if (_fs.Stat(target) is null)
                {
                    _fs.Rename(aside, target);
                    RecordIdentity(target);
                }
                else if (expected)
                {
                    _fs.Unlink(aside);
                }
                else
                {
                    var slash = target.LastIndexOf('/');
                    var leaf = slash < 0 ? target : target[(slash + 1)..];
                    var recovered = FolderFs.RecoveredName(leaf);
                    _fs.Rename(aside, slash < 0 ? recovered : target[..slash] + "/" + recovered);
                    _log.LogWarning("Kept content found beside {Path} after an interrupted replace as {Recovered}.", target, recovered);
                }
            }

            _index.RemoveAside(aside);
        }
    }

    private void RestoreClean(string path, CleanRecord? previous)
    {
        if (previous is { } clean)
        {
            _index.SetClean(path, clean);
        }
        else
        {
            _index.RemoveClean(path);
        }
    }

    private void RefuseIfEdited(string path)
    {
        if (_fs.Stat(path) is not { IsFolder: false } entry)
        {
            return;
        }

        var edited = _index.GetPlaceholder(path) is not null ? entry.Length != 0 : !MatchesClean(path, entry);
        if (edited)
        {
            throw new ConcurrentEditException(path);
        }
    }

    /// <summary>
    /// Whether the file at <paramref name="path"/> is still the clean copy: the same file object, unchanged since it was
    /// recorded. A record without the file object (from before it was kept, or a hydrate interrupted after the swap)
    /// does not match, so the file is hashed and recorded again rather than taken on its length and time.
    /// </summary>
    private bool MatchesClean(string path, FsEntry entry) =>
        _index.GetClean(path) is { } clean && clean.Size == entry.Length && clean.MTimeTicks == entry.MTimeTicks
        && clean.Ino != 0 && clean.Ino == entry.Ino && (clean.CTimeTicks == 0 || clean.CTimeTicks == entry.CTimeTicks);

    /// <inheritdoc />
    public Task EvictAsync(PlaceholderSpec placeholder, CancellationToken cancellationToken)
        => EvictCore(placeholder, _fs, cancellationToken);

    /// <inheritdoc />
    public Task EvictForMaintenanceAsync(PlaceholderSpec placeholder, (string Path, long Device, long Inode)? rootIdentity,
        CancellationToken cancellationToken)
        => EvictCore(placeholder, rootIdentity is { } root
            ? new FolderFs(root.Path, followRootLink: false, expectedRoot: (root.Device, root.Inode))
            : _fs, cancellationToken);

    private Task EvictCore(PlaceholderSpec placeholder, FolderFs fs, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(placeholder);
        var path = placeholder.Path;
        var entry = fs.Stat(path);
        if (entry is null)
        {
            // The user deleted or moved it after the engine looked; a placeholder made here would bring it back.
            return Task.CompletedTask;
        }

        if (entry is { IsFolder: false, Length: 0 } && _index.GetPlaceholder(path) is not null)
        {
            // Already a placeholder: evicting again is making sure it is current.
            if (fs != _fs)
            {
                return Task.CompletedTask;
            }

            return MaterializePlaceholderAsync(placeholder, cancellationToken);
        }

        if (entry.Value.IsFolder)
        {
            throw new IOException($"'{path}' is a folder.");
        }

        if (!MatchesClean(path, entry.Value))
        {
            throw new ConcurrentEditException(path);
        }

        var staging = StagingBeside(path);
        var marked = false;
        try
        {
            long stamp;
            using (var handle = fs.CreateNew(staging, createParents: false))
            {
                stamp = StampPlaceholder(handle);
            }

            // The placeholder's mark is recorded before the content goes, and the clean record stays until after: a
            // crash before the swap leaves a clean file (the mark on a file with content is dropped as "written
            // into", and the clean record then matches); a crash after leaves a recognised placeholder.
            _index.SetPlaceholder(path, placeholder.Size, placeholder.Version, stamp);
            marked = true;
            Step?.Invoke("evict:marked");

            // The last look before the content goes: a write since the engine checked is kept.
            if (fs.Stat(path) is not { IsFolder: false } now || !MatchesClean(path, now))
            {
                throw new ConcurrentEditException(path);
            }

            // And the swap itself checks again what it displaces, so a save that replaces the file after that look
            // (an editor's atomic rename) goes back where it was instead of being overwritten.
            var clean = _index.GetClean(path);
            var outcome = ReplaceContent(staging, path, now, (displaced, open) => DisplacedIsClean(clean, displaced, open), fs);
            if (outcome == ReplaceOutcome.Refused)
            {
                throw new ConcurrentEditException(path);
            }
        }
        catch
        {
            TryUnlink(staging, fs);
            if (marked)
            {
                _index.RemovePlaceholder(path);
            }

            throw;
        }

        Step?.Invoke("evict:swapped");
        _index.RemoveClean(path);
        Remember(path, fs);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task<bool> RemoveAsync(string path, CancellationToken cancellationToken)
    {
        var entry = _fs.Stat(path);
        if (entry is null)
        {
            // Missing, or a link this adapter never follows: nothing of the mount's is there.
            return Task.FromResult(true);
        }

        if (!entry.Value.IsFolder)
        {
            var stamp = _index.GetPlaceholder(path) is not null ? _index.GetPlaceholderStamp(path) : (long?)null;
            var placeholder = stamp is not null && entry.Value.Length == 0;
            if (!placeholder && !MatchesClean(path, entry.Value))
            {
                throw new ConcurrentEditException(path);
            }

            // Removed only if what is there at the moment of removal is still the placeholder or the clean copy: a
            // save that replaced the file after the look above is put back, never deleted.
            var aside = AsideBeside(path);
            var expected = entry.Value;
            var clean = _index.GetClean(path);
            _index.AddAside(aside, path, expected.Length, expected.MTimeTicks, removing: true, ino: expected.Ino);
            ReplaceOutcome outcome;
            try
            {
                outcome = _fs.RemoveChecked(path, aside, (displaced, open) => placeholder
                    ? displaced is { IsFolder: false, IsOther: false, Length: 0 } p && p.MTimeTicks == expected.MTimeTicks && p.Ino == expected.Ino
                    : DisplacedIsClean(clean, displaced, open));
            }
            finally
            {
                if (_fs.Stat(aside) is null)
                {
                    _index.RemoveAside(aside);
                }
            }

            if (outcome == ReplaceOutcome.Refused)
            {
                throw new ConcurrentEditException(path);
            }

            _index.RemoveTree(path);
            Forget(path);
            return Task.FromResult(true);
        }

        if (!_fs.RemoveEmptyDirectory(path))
        {
            return Task.FromResult(false);
        }

        _index.RemoveTree(path);
        Forget(path);
        return Task.FromResult(true);
    }

    /// <inheritdoc />
    public Task MoveAsync(string fromPath, string toPath, CancellationToken cancellationToken)
    {
        if (_fs.Stat(fromPath) is null)
        {
            // Already moved, or never there: replaying a move after a crash is not an error. When something is at the
            // destination, the move was the user's and the adapter's marks still name the old path: they follow now.
            if (_fs.Stat(toPath) is not null)
            {
                _index.MoveTree(fromPath, toPath);

                // The user's rename moved the change time of the same file object; its length and time say whether it
                // was also written.
                RecordIdentity(toPath);
                lock (_snapshotLock)
                {
                    RenameInSnapshot(fromPath, toPath);
                }
            }

            return Task.CompletedTask;
        }

        var wasClean = _fs.Stat(fromPath) is { IsFolder: false } before && MatchesClean(fromPath, before);
        string? journalled = null;
        try
        {
            _fs.Rename(fromPath, toPath, aside =>
            {
                journalled = aside;
                _index.AddAside(aside, fromPath, -1, -1);
            });
        }
        finally
        {
            if (journalled is not null && _fs.Stat(journalled) is null)
            {
                _index.RemoveAside(journalled);
            }
        }

        _index.MoveTree(fromPath, toPath);

        // A rename moves the file's change time; a copy that was clean a moment ago is still the same object and bytes.
        if (wasClean)
        {
            RecordIdentity(toPath);
        }
        lock (_snapshotLock)
        {
            RenameInSnapshot(fromPath, toPath);
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task<Stream> OpenReadAsync(string path, CancellationToken cancellationToken)
    {
        if (_fs.Stat(path) is not { IsFolder: false } entry)
        {
            throw new FileNotFoundException($"'{path}' does not exist.");
        }

        if (_index.GetPlaceholder(path) is not null && entry.Length == 0)
        {
            throw new InvalidOperationException($"'{path}' is a placeholder and has no content to read.");
        }

        var handle = _fs.OpenRead(path);
        try
        {
            Stream stream = new FileStream(handle, FileAccess.Read, 81920);
            return Task.FromResult(stream);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// The clean record is written with the size and time the generation names, not with what is read now. A save that
    /// lands after the check therefore still reads as changed, so the check and the record cannot be split by a write.
    /// </remarks>
    public Task<bool> MarkCleanAsync(string path, ContentHash committedHash, string? observedGeneration, CancellationToken cancellationToken)
    {
        if (observedGeneration is null || _fs.Stat(path) is not { IsFolder: false } entry
            || !string.Equals(GenerationOf(entry), observedGeneration, StringComparison.Ordinal)
            || (_index.GetPlaceholder(path) is not null && entry.Length == 0))
        {
            return Task.FromResult(false);
        }

        _index.SetClean(path, new CleanRecord(entry.Length, entry.MTimeTicks, entry.Ino, entry.CTimeTicks, committedHash.Hex));
        _index.RemovePlaceholder(path);
        return Task.FromResult(true);
    }

    /// <inheritdoc />
    public Task MarkCleanAsync(string path, CancellationToken cancellationToken)
    {
        if (_fs.Stat(path) is { IsFolder: false } entry)
        {
            // No hash to keep: a later replacement of this file is checked by its file object alone, and refused when
            // that is not enough to tell.
            _index.SetClean(path, new CleanRecord(entry.Length, entry.MTimeTicks, entry.Ino, entry.CTimeTicks, null));
        }

        return Task.CompletedTask;
    }

    // ---- state ----

    /// <inheritdoc />
    public Task<LocalState> GetStateAsync(string path, CancellationToken cancellationToken) =>
        Task.FromResult(StateOf(path, _fs.Stat(path)));

    /// <inheritdoc />
    public Task<LocalState> GetMaintenanceFileStateAsync(string path, CancellationToken cancellationToken)
    {
        var found = _fs.Stat(path);
        if (found is null)
        {
            // Looking for the missing inode could scan the whole mount for each file.
            return Task.FromResult(LocalState.Missing with { Unavailable = _fs.Access(path.Contains('/') ? path[..path.LastIndexOf('/')] : string.Empty) == FolderAccess.Unavailable });
        }

        return Task.FromResult(StateOf(path, found, listing: true));
    }

    private LocalState StateOf(string path, FsEntry? found, bool listing = false)
    {
        if (found is not { } entry)
        {
            return StateOfMissing(path);
        }

        if (entry.IsFolder)
        {
            return new LocalState(true, NodeKind.Folder, true, false, 0, new DateTimeOffset(entry.MTimeTicks, TimeSpan.Zero));
        }

        var modified = new DateTimeOffset(entry.MTimeTicks, TimeSpan.Zero);
        var ticks = entry.MTimeTicks;
        string? movedFrom = null;
        var placeholder = _index.GetPlaceholder(path);

        // A placeholder that was renamed carries its stamp with it, so a zero-byte file whose stamp belongs to a
        // placeholder that is no longer where it was is that placeholder, moved. Nothing here depends on timing, and
        // nothing is re-keyed: the marks follow when the engine calls MoveAsync.
        if (placeholder is null && entry.Length == 0
            && _index.FindPlaceholderByStamp(ticks) is { } from && from != path && !PathExists(from))
        {
            movedFrom = from;
            placeholder = _index.GetPlaceholder(from);
        }

        // A record kept for a path that is empty now and then holds an empty file with another time is not that
        // placeholder: a new empty file is never taken for one, so it is not mistaken for content the server has.
        if (placeholder is not null && movedFrom is null && entry.Length == 0
            && _index.GetPlaceholderStamp(path) is var own and > 0 && own != ticks)
        {
            if (!listing)
            {
                _index.RemovePlaceholder(path);
            }

            placeholder = null;
        }

        if (placeholder is { } cold)
        {
            if (entry.Length == 0)
            {
                return new LocalState(true, NodeKind.File, false, false, cold.Size, modified, movedFrom, Generation: GenerationOf(entry));
            }

            // Someone wrote into the placeholder: it is a real file now. If its size and time are a recorded clean
            // copy (an evict or hydrate interrupted halfway) it is that copy; otherwise it holds bytes nothing uploaded.
            if (!listing && movedFrom is null)
            {
                _index.RemovePlaceholder(path);
            }
        }

        var clean = _index.GetClean(path);
        if (clean is null && entry.Length > 0)
        {
            // Likewise a hydrated file keeps its size and modification time through a rename.
            var moved = _index.FindCleanPaths(entry.Length, ticks).Where(p => p != path && !PathExists(p)).ToList();
            if (moved.Count > 1 && entry.Ino != 0)
            {
                // Files written within one timestamp tick share size and time; a rename keeps the file object, so the
                // inode tells which of them this is.
                moved = moved.Where(p => _index.GetClean(p) is { Ino: var recorded } && recorded == entry.Ino).ToList();
            }

            if (moved.Count == 1)
            {
                movedFrom = moved[0];
                clean = _index.GetClean(moved[0]);
            }
        }

        // Clean only while it is the recorded file object, unchanged; a file that moved here changed its change time by
        // moving, so for it the object and its length and time decide. Anything else is hashed by the engine.
        var dirty = clean is not { } k || k.Size != entry.Length || k.MTimeTicks != ticks || k.Ino == 0 || k.Ino != entry.Ino
            || (movedFrom is null && k.CTimeTicks != 0 && k.CTimeTicks != entry.CTimeTicks);
        return new LocalState(
            true, NodeKind.File, true, dirty, entry.Length, modified, movedFrom, Generation: GenerationOf(entry),
            AccessedAt: entry.ATimeTicks > 0 && ReportsAccess ? new DateTimeOffset(entry.ATimeTicks, TimeSpan.Zero) : null);
    }

    /// <summary>
    /// A path with nothing at it. If the index remembers a file there, look for it elsewhere by the identity it
    /// carries: a placeholder's stamp, or a hydrated file's size and modification time. A file found is a move; no
    /// file found means the user deleted it, and the index forgets it.
    /// </summary>
    private LocalState StateOfMissing(string path)
    {
        // Nothing seen can mean nothing there, or a folder on the way that cannot be read right now (permissions, an
        // I/O error, a volume going away). Only the first is an absence; the second is unknown and forgets nothing.
        var slash = path.LastIndexOf('/');
        if (_fs.Access(slash < 0 ? string.Empty : path[..slash]) == FolderAccess.Unavailable)
        {
            return LocalState.Missing with { Unavailable = true };
        }

        if (_index.GetPlaceholder(path) is not null)
        {
            var stamp = _index.GetPlaceholderStamp(path);
            var found = stamp > 0 ? FindFile((_, info) => info.Length == 0 && info.LastWriteTimeUtc.Ticks == stamp) : null;
            return found is not null ? LocalState.Missing with { MovedTo = found } : LocalState.Missing;
        }

        // The record is kept: a missing path is not yet a deletion (the engine may hold it, or the root may be going
        // away), and a file put back must still be known for what it was. A record that no longer fits what turns up at
        // the path later is dropped then.
        if (_index.GetClean(path) is { } clean)
        {
            var found = FindFile((rel, info) => info.Length == clean.Size && info.LastWriteTimeUtc.Ticks == clean.MTimeTicks
                && (clean.Ino == 0 || _fs.Stat(rel)?.Ino == clean.Ino));
            if (found is not null)
            {
                return LocalState.Missing with { MovedTo = found };
            }
        }

        return LocalState.Missing;
    }

    private bool PathExists(string path) => _fs.Stat(path) is not null;

    /// <summary>The folder adapter's content generation: a file's length and modification time, the same pair its clean record keeps.</summary>
    private static string GenerationOf(FsEntry entry) =>
        string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{entry.Length}:{entry.MTimeTicks}:{entry.Ino}:{entry.CTimeTicks}");

    /// <summary>The first file with no index entry of its own that satisfies <paramref name="match"/>.</summary>
    private string? FindFile(Func<string, FileInfo, bool> match)
    {
        var pending = new Stack<string>();
        pending.Push(string.Empty);
        while (pending.TryPop(out var folder))
        {
            IEnumerable<FileSystemInfo> children;
            try
            {
                children = new DirectoryInfo(_fs.FullPath(folder)).EnumerateFileSystemInfos().ToList();
            }
            catch (DirectoryNotFoundException)
            {
                continue;
            }

            foreach (var child in children)
            {
                var rel = folder.Length == 0 ? child.Name : folder + "/" + child.Name;
                if (IsInternal(child.Name) || child.LinkTarget is not null || _sink?.IsIgnored(rel) == true)
                {
                    continue;
                }

                if (child is DirectoryInfo)
                {
                    pending.Push(rel);
                }
                else if (child is FileInfo file && match(rel, file)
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
    private long StampPlaceholder(SafeFileHandle handle)
    {
        var origin = new DateTime(2001, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        long ticks = 0;
        for (var attempt = 0; attempt < 8; attempt++)
        {
            var seconds = RandomNumberGenerator.GetInt32(1, int.MaxValue);
            var millis = RandomNumberGenerator.GetInt32(0, 1000);
            File.SetLastWriteTimeUtc(handle, origin.AddSeconds(seconds).AddMilliseconds(millis));
            ticks = File.GetLastWriteTimeUtc(handle).Ticks;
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
        if (_fs.Stat(folderPath) is not { IsFolder: true })
        {
            yield break;
        }

        foreach (var entry in new DirectoryInfo(_fs.FullPath(folderPath)).EnumerateFileSystemInfos())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (IsInternal(entry.Name) || entry.LinkTarget is not null)
            {
                continue;
            }

            var rel = folderPath.Length == 0 ? entry.Name : folderPath + "/" + entry.Name;
            // A scan can see the old bytes after eviction records a placeholder but before the swap.
            // Only the later check under the engine's tree lock may discard a mismatched mark.
            var state = StateOf(rel, FolderFs.StatLeaf(entry.FullName), listing: true);
            if (state.Exists)
            {
                yield return new LocalEntry(rel, state.Kind, state.IsMaterialized);
            }
        }

        await Task.CompletedTask.ConfigureAwait(false);
    }

    // ---- plumbing ----

    private bool TryRelative(string fullPath, out string relative)
    {
        relative = Path.GetRelativePath(_root, fullPath).Replace(Path.DirectorySeparatorChar, '/');
        return relative != "." && !relative.StartsWith("../", StringComparison.Ordinal) && relative != "..";
    }

    private static bool IsInternal(string name) =>
        name.StartsWith(TempPrefix, StringComparison.Ordinal) || name == MarkerName;

    private static bool IsInternalPath(string rel) =>
        rel == MarkerName
        || rel.StartsWith(TempPrefix, StringComparison.Ordinal)
        || rel.Contains("/" + TempPrefix, StringComparison.Ordinal);

    /// <summary>A private name beside <paramref name="path"/> for an entry of the user's moved out of the way; see <see cref="FolderFs.AsideName"/>.</summary>
    private static string AsideBeside(string path)
    {
        var slash = path.LastIndexOf('/');
        var name = FolderFs.AsideName();
        return slash < 0 ? name : path[..slash] + "/" + name;
    }

    private static string StagingBeside(string path)
    {
        var slash = path.LastIndexOf('/');
        var name = TempPrefix + Guid.NewGuid().ToString("N");
        return slash < 0 ? name : path[..slash] + "/" + name;
    }

    /// <summary>Records the adapter's own change, so the next scan does not report it as one made by the user.</summary>
    private void Remember(string path, FolderFs? guardedFs = null)
    {
        if ((guardedFs ?? _fs).Stat(path) is not { } entry)
        {
            return;
        }

        lock (_snapshotLock)
        {
            _snapshot[path] = new Entry(entry.IsFolder, entry.IsFolder ? 0 : entry.Length, entry.IsFolder ? 0 : entry.MTimeTicks);
        }
    }

    private void Forget(string path)
    {
        lock (_snapshotLock)
        {
            _snapshot.Remove(path);
        }
    }

    private Dictionary<string, Entry> TakeSnapshot(bool removeStaging)
    {
        var snapshot = new Dictionary<string, Entry>(StringComparer.Ordinal);
        var pending = new Stack<string>();
        pending.Push(string.Empty);
        while (pending.TryPop(out var folder))
        {
            IEnumerable<FileSystemInfo> children;
            try
            {
                children = new DirectoryInfo(_fs.FullPath(folder)).EnumerateFileSystemInfos().ToList();
            }
            catch (DirectoryNotFoundException)
            {
                continue;
            }

            foreach (var child in children)
            {
                var rel = folder.Length == 0 ? child.Name : folder + "/" + child.Name;
                if (child.LinkTarget is not null)
                {
                    continue;
                }

                if (IsInternal(child.Name))
                {
                    if (removeStaging && child is FileInfo file && child.Name.StartsWith(TempPrefix, StringComparison.Ordinal))
                    {
                        ClearLeftover(rel, folder, file);
                    }

                    continue;
                }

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

    /// <summary>
    /// A private file a crash left behind, after recovery has put back everything journalled. The adapter's own staging
    /// holds nothing that is not on the server or recorded elsewhere, and goes. An entry of the user's that was moved
    /// aside and is not in the journal is unrecognised: if it has content it is kept under a visible name, never deleted.
    /// </summary>
    private void ClearLeftover(string rel, string folder, FileInfo file)
    {
        if (!file.Name.StartsWith(FolderFs.AsidePrefix, StringComparison.Ordinal) || file.Length == 0)
        {
            TryUnlink(rel);
            return;
        }

        var recovered = FolderFs.RecoveredName("drive-recovered");
        var target = folder.Length == 0 ? recovered : folder + "/" + recovered;
        try
        {
            _fs.Rename(rel, target);
            _log.LogWarning("Kept an unrecognised file found under a private name as {Path}.", target);
        }
        catch (IOException ex)
        {
            _log.LogError(ex, "Could not move the unrecognised file {Path} to a visible name; it is left where it is.", rel);
        }
    }

    private void TryUnlink(string rel, FolderFs? guardedFs = null)
    {
        try
        {
            (guardedFs ?? _fs).Unlink(rel);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.LogWarning(ex, "Could not delete the staging file {File}.", rel);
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
