using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Drive.Contracts;
using Drive.Contracts.Nodes;
using Drive.Sync.FileProvider.Catalog;
using Drive.Sync.FileProvider.Host;
using Drive.Sync.FileProvider.Native;
using Drive.Sync.FileProvider.Wire;
using Drive.Sync.Platform;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Drive.Sync.FileProvider;

/// <summary>
/// The macOS File Provider adapter for one mount. The system owns the user-visible folder under
/// <c>~/Library/CloudStorage</c>; the Swift extension reports what happens there over a socket, and this class
/// turns it into <see cref="LocalEvent"/>s for the engine and turns the engine's calls into what the extension
/// shows the system. It keeps a <see cref="ItemCatalog"/> of what the system has been told, because File Provider
/// wants stable item identifiers and a log of changes the system has not seen yet.
/// </summary>
/// <remarks>
/// Content never lives in the catalog. Bytes the engine downloads are staged until the system fetches them, and
/// bytes the extension hands over for upload are staged until the engine has uploaded them; edits made straight to
/// a file in the domain folder are read from there.
/// </remarks>
public sealed partial class FileProviderAdapter : IPlatformAdapter, IPlatformAdapterStartupRecovery, IDetachableAdapter, IAttachRollbackAdapter, IDomainRequestHandler
{
    private static readonly string[] SplitSeparator = ["/"];

    private readonly PlatformAdapterContext _context;
    private readonly FileProviderRuntime _runtime;
    private readonly ILogger _log;
    private readonly ItemCatalog _catalog;
    private readonly string _stagingDirectory;
    private readonly string _domain;
    private readonly CancellationTokenSource _cts = new();
    private readonly TaskCompletionSource<ILocalEventSink> _sinkReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly SemaphoreSlim _domainGate = new(1, 1);
    private readonly Dictionary<string, int> _fetching = [];
    private readonly Channel<string> _downloads = Channel.CreateUnbounded<string>(new UnboundedChannelOptions { SingleReader = true });
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> _modifyAttempts = new(StringComparer.Ordinal);
    private readonly Channel<string> _requestModification = Channel.CreateUnbounded<string>(new UnboundedChannelOptions { SingleReader = true });
    private readonly Signal _changeSignal = new();
    private readonly List<Task> _loops = [];

    // Files the system holds content for, with the size and modification time last seen. The file system events
    // that would announce an edit arrive seconds late and sometimes not at all, so these are polled.
    /// <summary>Test seams: let another writer in at the point named, where a stale decision used to be made.</summary>
    internal Action<string>? AfterPendingRead { get; set; }

    internal Action? BeforeDeleteRemoval { get; set; }

    internal Action? AfterHydrateCopy { get; set; }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (long Size, long Ticks)> _tracked = new(StringComparer.Ordinal);

    // Folders already read for unreported items, with the modification time they had; files seen but not yet
    // settled; and registered items that were missing at the last look.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, long> _scannedFolders = new(StringComparer.Ordinal);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (long Size, long Ticks, long FirstSeenMs)> _candidates = new(StringComparer.Ordinal);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> _vanished = new(StringComparer.Ordinal);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, long> _awaitingTrack = new(StringComparer.Ordinal);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> _downloadAttempts = new(StringComparer.Ordinal);

    // Items the system is changing at this adapter's request (taking their bytes, or putting them in place), with how
    // many such requests are open. Nothing says the system does that in one step as seen through ordinary file calls,
    // so what the folder shows of these items meanwhile is not taken as the user's work; each is looked at afresh once
    // the request has ended.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> _systemBusy = new(StringComparer.Ordinal);

    // How many such requests have begun for each item, ever. A look at a file that began before a request and ends
    // after it began saw the file at some unknown point of the system's work, so what it read is not recorded. The count
    // and the busy set change, and a look's result is recorded, only under _observeGate.
    private readonly Dictionary<string, long> _systemEpoch = new(StringComparer.Ordinal);
    private readonly object _observeGate = new();

    private string? _domainPath;
    private bool _domainAddRequested;

    /// <summary>
    /// Where the domain's folder was the last time this device knew. The domain outlives the daemon, and the engine reads
    /// the state of files during its catch-up, before the domain is looked up again; without the folder an edit made
    /// while the daemon was stopped would read as an untouched placeholder.
    /// </summary>
    private string? _knownFolder;

    private string? Folder => _domainPath ?? _knownFolder;
    private DomainWatcher? _watcher;
    private bool _disposed;
    private bool _detached;

    // Requests being served (and their after-reply callbacks). Disposal waits for them, so none touches a closed catalog.
    private readonly object _activeLock = new();
    private int _active;
    private TaskCompletionSource? _idle;

    internal FileProviderAdapter(PlatformAdapterContext context, FileProviderRuntime runtime)
    {
        _context = context;
        _runtime = runtime;
        _log = runtime.LoggerFactory.CreateLogger($"Drive.Sync.FileProvider.{context.MountName}");
        _domain = runtime.Options.DomainIdentifiers == DomainIdentifierSource.MountName ? context.MountName : context.MountId.ToString();
        Directory.CreateDirectory(context.StateDirectory);
        _stagingDirectory = Path.Combine(context.StateDirectory, "staging");
        Directory.CreateDirectory(_stagingDirectory);
        _catalog = ItemCatalog.Open(Path.Combine(context.StateDirectory, "fileprovider-catalog.db"));
        _knownFolder = _catalog.SavedDomainFolder;
    }

    private FileProviderOptions _options => _runtime.Options;

    private IHostBridge _host => _runtime.Host;

    bool IPlatformAdapterStartupRecovery.IsKnownStartupFailure(Exception exception) =>
        exception is HostTransportException or HostDomainFolderUnavailableException || FileProviderStartupErrorCode(exception) is not null;

    bool IPlatformAdapterStartupRecovery.IsRetryableStartupFailure(Exception exception)
    {
        if (exception is HostTransportException or HostDomainFolderUnavailableException)
        {
            return true;
        }

        var code = FileProviderStartupErrorCode(exception);
        return code is -2001 or -2003 or -2011 or -2012 or -2014;
    }

    bool IPlatformAdapterStartupRecovery.IsUserActionRequired(Exception exception) =>
        exception is not (HostTransportException or HostDomainFolderUnavailableException) &&
        FileProviderStartupErrorCode(exception) is -2001 or -2003 or -2004 or -2011 or -2014;

    string IPlatformAdapterStartupRecovery.StartupFailureMessage(Exception exception, bool initialAttach)
    {
        var code = FileProviderStartupErrorCode(exception);
        var detail = code switch
        {
            -2003 or -2004 => "macOS reported a File Provider version conflict. Check that only the installed Drive extension is enabled.",
            -2014 => "macOS cannot find the Drive File Provider extension. Check Drive under Login Items & Extensions in System Settings.",
            -2012 => "The Drive File Provider domain is temporarily unavailable.",
            _ when exception is HostTransportException => "Drive cannot reach its File Provider helper. Check that the Drive service is running.",
            _ when exception is HostDomainFolderUnavailableException => "macOS has not made the Drive File Provider folder available yet.",
            _ => "In System Settings, allow Drive under General, Login Items & Extensions, File Providers.",
        };

        if (initialAttach)
        {
            return detail + " Once resolved, run 'drive mount attach' again.";
        }

        return detail + (code == -2004
            ? " Restart the Drive service after resolving the conflict."
            : " This mount will retry automatically.");
    }

    string IPlatformAdapterStartupRecovery.StartupTimeoutMessage(bool initialAttach) => initialAttach
        ? "The Drive File Provider helper did not respond in time. Check that the Drive service is running, then run 'drive mount attach' again."
        : "The Drive File Provider helper did not respond in time. This mount will retry automatically.";

    private static int? FileProviderStartupErrorCode(Exception exception)
    {
        return HostHelperFailure.FindFileProviderCode(exception);
    }

    private IDomainFileSystem _fs => _runtime.FileSystem;

    private TimeProvider _time => _runtime.Time;

    /// <summary>
    /// True when this adapter started with an empty catalog because there was none. Everything the engine has stored for
    /// the mount is then simply not here yet, which is not the user removing it.
    /// </summary>
    public bool StateWasReset => _catalog.WasCreated;

    /// <inheritdoc />
    /// <remarks>
    /// The system owns the domain's folder, so there is no root to lose; what can be lost is the catalog. A catalog
    /// created on this open knows nothing of what was there, so its view is reported as reset and the engine puts the
    /// mount's items back instead of reading their absence as deletions. This adapter never infers a deletion from
    /// absence itself: deletions come from the extension's own delete callbacks.
    /// </remarks>
    public Task<LocalRootState> CheckRootAsync(CancellationToken cancellationToken) =>
        Task.FromResult(StateWasReset && !_viewEstablished
            ? new LocalRootState(LocalRootStatus.Reset, $"The File Provider catalog for '{_domain}' was created afresh.")
            : LocalRootState.ReadyState);

    /// <inheritdoc />
    /// <remarks>
    /// Called once the engine has filled a fresh catalog (a first attach, or after a reset view was rebuilt): from then on
    /// the catalog is this mount's view, and what it lacks is what the user removed.
    /// </remarks>
    public Task EstablishRootAsync(CancellationToken cancellationToken)
    {
        _viewEstablished = true;
        return Task.CompletedTask;
    }

    private volatile bool _viewEstablished;

    /// <summary>The File Provider domain identifier for this mount.</summary>
    public string Domain => _domain;

    /// <summary>The domain's user-visible folder once the domain exists; null before.</summary>
    public string? DomainPath => _domainPath;

    private long NowMs => _time.GetUtcNow().ToUnixTimeMilliseconds();

    // ---- lifecycle ----

    /// <inheritdoc />
    public async Task StartAsync(ILocalEventSink sink, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sink);

        // Refused before anything is made, so a path that cannot be linked leaves no domain behind.
        var existing = new FileInfo(Path.TrimEndingDirectorySeparator(_context.LocalPath));
        if (existing.LinkTarget is null && (existing.Exists || Directory.Exists(existing.FullName)))
        {
            throw new InvalidOperationException(NotALinkMessage(existing.FullName));
        }

        var path = await EnsureDomainAsync(cancellationToken).ConfigureAwait(false);
        EnsureLink(path);

        _loops.Add(Task.Run(() => SignalLoopAsync(_cts.Token), CancellationToken.None));
        _loops.Add(Task.Run(() => DownloadLoopAsync(_cts.Token), CancellationToken.None));
        _loops.Add(Task.Run(() => SweepLoopAsync(_cts.Token), CancellationToken.None));
        _loops.Add(Task.Run(() => ModifyRequestLoopAsync(_cts.Token), CancellationToken.None));
        _loops.Add(Task.Run(() => PollLoopAsync(sink, _cts.Token), CancellationToken.None));
        if (_options.WatchDomainFolder)
        {
            _watcher = new DomainWatcher(path, _options.WatchQuiet, OnWatchedPathAsync, sink.IsIgnored, _log, sink.NoteRetentionChange, sink.RetentionEventsLost);
            _watcher.Start();
        }

        _sinkReady.TrySetResult(sink);
        _changeSignal.Set();
        _loops.Add(Task.Run(() => ResolveErrorsAsync(_cts.Token), CancellationToken.None));
    }

    /// <summary>
    /// While the daemon was down the extension could not reach it and the system backed off. Telling it the problem
    /// is resolved makes it retry now instead of at the end of its backoff.
    /// </summary>
    private async Task ResolveErrorsAsync(CancellationToken ct)
    {
        var failures = 0;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await _host.ResolveErrorsAsync(_domain, ct).ConfigureAwait(false);
                return;
            }
            catch (HostTransportException ex) when (!ct.IsCancellationRequested)
            {
                var delay = TimeSpan.FromSeconds(Math.Min(30, Math.Pow(2, Math.Min(failures++, 5))));
                _log.LogWarning(ex, "Could not tell the system that {Domain} is reachable again; retrying in {Delay}.", _domain, delay);
                await Task.Delay(delay, _time, ct).ConfigureAwait(false);
            }
            catch (HostUnavailableException ex)
            {
                _log.LogWarning(ex, "Could not tell the system that {Domain} is reachable again.", _domain);
                return;
            }
        }
    }

    private async Task<string> EnsureDomainAsync(CancellationToken ct)
    {
        if (_domainPath is { } known)
        {
            return known;
        }

        await _domainGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_domainPath is { } again)
            {
                return again;
            }

            await _runtime.EnsureStartedAsync(ct).ConfigureAwait(false);

            // The system starts asking the extension about the domain the moment it exists. An answer of "no such
            // mount" would make it back off for minutes, so the handler is in place first.
            _runtime.Server.Register(_domain, this);
            _domainAddRequested = true;
            var path = await _host.AddDomainAsync(_domain, _context.MountName, ct).ConfigureAwait(false);
            _domainPath = Path.TrimEndingDirectorySeparator(path);
            _catalog.SavedDomainFolder = _domainPath;
            _log.LogInformation("Domain {Domain} is at {Path}.", _domain, _domainPath);
            return _domainPath;
        }
        finally
        {
            _domainGate.Release();
        }
    }

    /// <summary>
    /// Makes <see cref="PlatformAdapterContext.LocalPath"/> a link to the domain folder. Anything else already at
    /// that path is refused: importing an existing folder into the domain is not supported yet.
    /// </summary>
    private void EnsureLink(string domainPath)
    {
        var link = Path.TrimEndingDirectorySeparator(_context.LocalPath);
        if (string.Equals(link, domainPath, StringComparison.Ordinal))
        {
            return;
        }

        var existing = new FileInfo(link);
        if (existing.LinkTarget is { } target)
        {
            var resolved = Path.GetFullPath(target, Path.GetDirectoryName(link) ?? "/");
            if (string.Equals(Path.TrimEndingDirectorySeparator(resolved), domainPath, StringComparison.Ordinal))
            {
                return;
            }

            throw new InvalidOperationException(
                $"'{link}' is a link to '{target}', not to the Drive folder '{domainPath}'. Remove it or choose another path.");
        }

        if (existing.Exists || Directory.Exists(link))
        {
            throw new InvalidOperationException(NotALinkMessage(link));
        }

        var parent = Path.GetDirectoryName(link);
        if (!string.IsNullOrEmpty(parent))
        {
            Directory.CreateDirectory(parent);
        }

        Directory.CreateSymbolicLink(link, domainPath);
        _log.LogInformation("Linked {Link} to {Domain}.", link, domainPath);
    }

    private static string NotALinkMessage(string link) =>
        $"'{link}' already exists and is not a link to a Drive folder. Importing an existing folder into "
        + "a File Provider mount is not supported yet; move it aside or choose another path.";

    /// <summary>Registers a request as running. False once the adapter is disposing, when nothing new may start.</summary>
    private bool TryEnter()
    {
        lock (_activeLock)
        {
            if (_disposed)
            {
                return false;
            }

            _active++;
            return true;
        }
    }

    private void Exit()
    {
        lock (_activeLock)
        {
            if (--_active == 0)
            {
                _idle?.TrySetResult();
            }
        }
    }

    private Task WaitForRequestsAsync()
    {
        lock (_activeLock)
        {
            if (_active == 0)
            {
                return Task.CompletedTask;
            }

            _idle ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            return _idle.Task;
        }
    }

    /// <inheritdoc />
    public async Task<DetachResult> DetachAsync(CancellationToken cancellationToken)
    {
        _detached = true;
        if (!_runtime.IsStarted)
        {
            return DetachResult.None;
        }

        try
        {
            var domainPath = _domainPath ?? await _host.GetDomainPathAsync(_domain, cancellationToken).ConfigureAwait(false);
            var preserved = await RemoveDomainAsync(domainPath, cancellationToken).ConfigureAwait(false);
            return CompleteDetach(preserved);
        }
        catch (HostUnavailableException ex)
        {
            throw new IOException($"The File Provider helper could not detach domain '{_domain}'.", ex);
        }
    }

    /// <summary>The helper may have registered the domain before the wait for its folder timed out.
    /// Queue removal after that add even when no path came back. The helper orders mutations per domain.</summary>
    public async Task RollbackAttachAsync(CancellationToken cancellationToken)
    {
        _detached = true;
        if (!_runtime.IsStarted || !_domainAddRequested)
        {
            return;
        }

        try
        {
            var preserved = await RemoveDomainAsync(_domainPath, cancellationToken).ConfigureAwait(false);
            CompleteDetach(preserved);
        }
        catch (HostUnavailableException ex)
        {
            throw new IOException($"The File Provider helper could not roll back domain '{_domain}'.", ex);
        }
    }

    private async Task<string?> RemoveDomainAsync(string? domainPath, CancellationToken cancellationToken)
    {
        RemoveLink(domainPath);
        return await _host.RemoveDomainAsync(_domain, cancellationToken).ConfigureAwait(false);
    }

    private DetachResult CompleteDetach(string? preserved)
    {
        _log.LogInformation("Removed domain {Domain}.", _domain);
        if (preserved is not null)
        {
            _log.LogWarning("Changes the system had not uploaded for domain {Domain} were kept in {Path}.", _domain, preserved);
        }

        return new DetachResult(preserved);
    }

    /// <summary>Deletes the link this adapter made, and only a link that points into the domain's folder.</summary>
    private void RemoveLink(string? domainPath)
    {
        var link = Path.TrimEndingDirectorySeparator(_context.LocalPath);
        if (domainPath is null || new FileInfo(link).LinkTarget is not { } target)
        {
            return;
        }

        var resolved = Path.TrimEndingDirectorySeparator(Path.GetFullPath(target, Path.GetDirectoryName(link) ?? "/"));
        var domain = Path.TrimEndingDirectorySeparator(domainPath);
        if (string.Equals(resolved, domain, StringComparison.Ordinal)
            || resolved.StartsWith(domain + Path.DirectorySeparatorChar, StringComparison.Ordinal))
        {
            File.Delete(link);
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_runtime.IsStarted)
        {
            _runtime.Server.Unregister(_domain, this);
        }

        await _cts.CancelAsync().ConfigureAwait(false);
        _sinkReady.TrySetCanceled();
        _changeSignal.Set();
        _downloads.Writer.TryComplete();
        _requestModification.Writer.TryComplete();
        if (_watcher is not null)
        {
            await _watcher.DisposeAsync().ConfigureAwait(false);
        }

        foreach (var loop in _loops)
        {
            try
            {
                await loop.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Stopping.
            }
        }

        try
        {
            // A request that never reports it is finished must not keep a mount from stopping.
            await WaitForRequestsAsync().WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            _log.LogWarning("Requests for {Domain} were still running when it stopped.", _domain);
        }

        _catalog.Dispose();
        _cts.Dispose();
        _domainGate.Dispose();
        if (_detached)
        {
            // A later attach starts from the server's listing; the identifiers in this catalog belong to a domain that is gone.
            try
            {
                Directory.Delete(_context.StateDirectory, recursive: true);
            }
            catch (IOException ex)
            {
                _log.LogWarning(ex, "Could not delete the state of detached mount {Domain}.", _domain);
            }
        }
    }

    // ---- paths and rows ----

    private static string[] Split(string path) => path.Length == 0 ? [] : path.Split(SplitSeparator, StringSplitOptions.None);

    private static string NewProvisionalId() => "p" + Guid.NewGuid().ToString("N");

    /// <summary>
    /// Items the daemon finds in the folder before the system reports them get an identifier with this prefix and a
    /// change sequence of 0, which is how an item the system has never been told about is told apart from the rest.
    /// </summary>
    internal const string WatcherIdPrefix = "w";

    private static string NewWatcherId() => WatcherIdPrefix + Guid.NewGuid().ToString("N");

    private static bool IsUnconfirmed(ItemRow row) => row.ChangeSeq == 0 && row.Id.StartsWith(WatcherIdPrefix, StringComparison.Ordinal);

    private string LocalFile(string domainPath, string path) =>
        path.Length == 0 ? domainPath : Path.Combine(domainPath, path.Replace('/', Path.DirectorySeparatorChar));

    private static string ContentVersionOf(long serverVersion) => "s" + serverVersion.ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>
    /// A folder's content version moves whenever the engine changes what is in it. The system's delete of a folder carries the
    /// version of the folder it last placed on disk; a child the engine added after that makes the delete a stale one, which is
    /// refused (and the system puts the folder back and lists it), instead of taking a child that the person deleting the folder
    /// could not have seen. The catalog moves a folder the working set was already handed to a place after the child, so the
    /// next working-set request reports its new version; a folder it was never handed keeps its place ahead of its children.
    /// </summary>
    private void TouchFolder(string folderId)
    {
        if (folderId == ItemCatalog.RootId)
        {
            return;
        }

        _catalog.TouchFolder(folderId, "c" + Guid.NewGuid().ToString("N")[..12]);
    }

    private static string ContentVersionOfHash(string hash) => "h" + hash[..16];

    /// <summary>Finds or creates the folder rows down to <paramref name="folderPath"/>.</summary>
    private ItemRow EnsureFolder(string folderPath)
    {
        var current = _catalog.Get(ItemCatalog.RootId) ?? throw new InvalidOperationException("The catalog has no root.");
        foreach (var name in Split(folderPath))
        {
            var child = _catalog.FindChild(current.Id, name);
            if (child is { IsDirectory: true })
            {
                current = child;
                continue;
            }

            if (child is not null)
            {
                _catalog.RemoveSubtree(child.Id, tombstone: true);
            }

            var seq = _catalog.NextSeq();
            var folder = new ItemRow
            {
                Id = NewProvisionalId(),
                Parent = current.Id,
                Name = name,
                IsDirectory = true,
                ContentVersion = "s0",
                MetaVersion = seq,
                Mtime = NowMs / 1000.0,
                ChangeSeq = seq,
            };
            _catalog.Save(folder);
            current = folder;
        }

        return current;
    }

    // ---- content location ----

    private readonly record struct Source(string FilePath, long Size, long Ticks);

    /// <summary>
    /// Where the bytes of a file are right now: the domain folder when the system holds the content, otherwise a
    /// staged copy that has not expired. Null for a placeholder.
    /// </summary>
    private Source? SourceOf(ItemRow row, string path)
    {
        if (row.IsDirectory)
        {
            return null;
        }

        Source? disk = null;
        if (Folder is { } folder)
        {
            var full = LocalFile(folder, path);
            if (_fs.Stat(full) is { IsDirectory: false, IsDataless: false } info)
            {
                disk = new Source(full, info.Size, info.ModifiedTicks);
            }
        }

        Source? staged = null;
        if (row.StagedPath is { } stagedPath && StagedIsLive(row))
        {
            try
            {
                var file = new FileInfo(stagedPath);
                if (file.Exists)
                {
                    staged = new Source(stagedPath, file.Length, (file.LastWriteTimeUtc - DateTime.UnixEpoch).Ticks);
                }
            }
            catch (IOException)
            {
                return disk;
            }
        }

        // A save the system handed over is acknowledged, so it is the content until the folder shows something newer
        // (the folder poll supersedes it then). A folder copy that merely predates it must not be uploaded in its place;
        // a folder copy that is the same bytes (its stat is the one the hash was taken at) reads just as well.
        if (staged is not null && row.StagedKind == StagedKind.Pending)
        {
            return disk is { } d && row.HashedSize == d.Size && row.HashedTicks == d.Ticks ? disk : staged;
        }

        return disk ?? staged;
    }

    private bool StagedIsLive(ItemRow row) =>
        row.StagedKind == StagedKind.Pending || (row.StagedKind == StagedKind.Hydrated && row.StagedUntilMs > NowMs);

    /// <summary>
    /// A file the system is about to hold (it just fetched it, or just took it from the user) only appears in its
    /// folder a moment later. It is polled from the first look that finds it there.
    /// </summary>
    private void TrackSoon(string path) =>
        _awaitingTrack[path] = NowMs + (long)_options.HydratedHold.TotalMilliseconds;

    /// <summary>Marks items as being changed by the system until the returned scope ends.</summary>
    internal IDisposable BeginSystemOperation(IReadOnlyList<string> ids)
    {
        lock (_observeGate)
        {
            foreach (var id in ids)
            {
                _systemBusy.AddOrUpdate(id, 1, (_, n) => n + 1);
                _systemEpoch[id] = _systemEpoch.GetValueOrDefault(id) + 1;
            }
        }

        return new SystemOperation(this, ids);
    }

    private bool IsSystemBusy(string id) => _systemBusy.ContainsKey(id);

    /// <summary>Where an item's system requests stand, taken before a look at its file starts.</summary>
    private long SystemEpochOf(string id)
    {
        lock (_observeGate)
        {
            return _systemEpoch.GetValueOrDefault(id);
        }
    }

    /// <summary>
    /// Records what a look at a file found, unless the system was asked to change the file at any moment since the look
    /// began (<paramref name="epoch"/>) or is being asked now. Returns false when the look was set aside: nothing was
    /// recorded, and the file is looked at again once the system has finished.
    /// </summary>
    private bool PublishObservation(ItemRow row, long epoch, Func<ItemRow, ItemRow> change)
    {
        lock (_observeGate)
        {
            if (_systemBusy.ContainsKey(row.Id) || _systemEpoch.GetValueOrDefault(row.Id) != epoch)
            {
                return false;
            }

            UpdateIfObserved(row, change);
            return true;
        }
    }

    private void EndSystemOperation(IReadOnlyList<string> ids)
    {
        foreach (var id in ids)
        {
            int left;
            lock (_observeGate)
            {
                left = _systemBusy.AddOrUpdate(id, 0, (_, n) => n - 1);
                if (left <= 0)
                {
                    _systemBusy.TryRemove(id, out _);
                }
            }

            if (left > 0)
            {
                continue;
            }

            // Whatever the folder showed while the system worked was skipped; the file as it is now is looked at by the
            // next pass, from its first sighting.
            if (_catalog.PathOf(id) is { } path)
            {
                _tracked.TryRemove(path, out _);
                TrackSoon(path);
            }
        }
    }

    private sealed class SystemOperation(FileProviderAdapter adapter, IReadOnlyList<string> ids) : IDisposable
    {
        private int _ended;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _ended, 1) == 0)
            {
                adapter.EndSystemOperation(ids);
            }
        }
    }

    /// <summary>
    /// Whether a file in the domain folder is still exactly what was read a moment ago: there, holding content, with
    /// the same size and modification time. A file the system was replacing or emptying while it was read fails this,
    /// and what was read from it is not a state of the file anyone saved.
    /// </summary>
    private bool StillAsSeen(Source source) =>
        _fs.Stat(source.FilePath) is { IsDirectory: false, IsDataless: false } now
        && now.Size == source.Size
        && now.ModifiedTicks == source.Ticks;

    private void Track(string path, Source source)
    {
        if (source.FilePath.StartsWith(_stagingDirectory, StringComparison.Ordinal))
        {
            return;
        }

        _tracked[path] = (source.Size, source.Ticks);
    }

    private async Task<string> CurrentHashAsync(ItemRow row, Source source, CancellationToken ct) =>
        (await ObserveHashAsync(row, source, ct).ConfigureAwait(false)).Hash;

    /// <summary>
    /// The hash of a file's bytes as they are, and whether that look counts: a look made while the file changed under
    /// it, or while the system was taking or placing the file's bytes, is not recorded and is not reported as an edit.
    /// </summary>
    private async Task<(string Hash, bool Counts)> ObserveHashAsync(ItemRow row, Source source, CancellationToken ct)
    {
        if (row.CurrentHash is { } cached && row.HashedSize == source.Size && row.HashedTicks == source.Ticks)
        {
            return (cached, true);
        }

        var staged = source.FilePath.StartsWith(_stagingDirectory, StringComparison.Ordinal);
        var epoch = SystemEpochOf(row.Id);

        // The system gives a file it fetched the modification time the extension reported, to the millisecond. A file
        // that still has that time and size is the bytes the daemon served, so reading it all again to know that
        // (every hydrated file, at every start) is skipped.
        if (row.CurrentHash is { } served
            && string.Equals(served, row.CleanHash, StringComparison.Ordinal)
            && source.Size == row.Size
            && Math.Abs((source.Ticks / (double)TimeSpan.TicksPerSecond) - row.Mtime) < 0.002
            && !staged)
        {
            var counted = PublishObservation(row, epoch, r => r with { HashedSize = source.Size, HashedTicks = source.Ticks });
            return (served, counted);
        }

        var hash = await HashFileAsync(source.FilePath, ct).ConfigureAwait(false);

        // Tests use this to let the system start work on the file between the read and its recording.
        AfterObservedRead?.Invoke(row.Id);

        // Recorded only when the file is still what was read and the system was not asked to touch it meanwhile: bytes
        // read while it was being replaced or emptied are no content of the file, and recorded as its newest they would
        // turn a clean copy into an edit, or hide an edit from the next look.
        if (!staged && !StillAsSeen(source))
        {
            return (hash, false);
        }

        var counts = PublishObservation(row, epoch, r => r with { CurrentHash = hash, HashedSize = source.Size, HashedTicks = source.Ticks });
        return (hash, counts);
    }

    /// <summary>Test seam: runs between hashing a file and recording what was read.</summary>
    internal Action<string>? AfterObservedRead { get; set; }

    /// <summary>
    /// Changes a row only while it still holds the content generation the caller read: the same staged copy and the same
    /// newest hash. A decision made from a row read before a slow step (hashing a file, asking the system to evict) is
    /// about that generation, and a save the system delivered in the meantime is a newer one that the decision must not
    /// overwrite. Returns the changed row, or null when the item is gone or has moved on and nothing was changed.
    /// </summary>
    private ItemRow? UpdateIfObserved(ItemRow observed, Func<ItemRow, ItemRow> change)
    {
        ItemRow? applied = null;
        _catalog.Update(observed.Id, r =>
        {
            if (!HoldsSameContent(r, observed))
            {
                return r;
            }

            applied = change(r);
            return applied;
        });
        return applied;
    }

    private static bool HoldsSameContent(ItemRow current, ItemRow observed) =>
        current.StagedKind == observed.StagedKind
        && string.Equals(current.StagedPath, observed.StagedPath, StringComparison.Ordinal)
        && string.Equals(current.CurrentHash, observed.CurrentHash, StringComparison.Ordinal);

    // ---- IPlatformAdapter ----

    /// <summary>
    /// The system tells the extension when the user opens a file in an app that registers the use, and not when a program
    /// reads one (a build, a script), and the access time on the volume only moves while it is older than the
    /// modification time. The engine uses recorded device activity for marked projects on this platform.
    /// </summary>
    public bool ReportsAccess => false;

    /// <inheritdoc />
    public string? IgnoredCleanupRoot => DomainPath;

    /// <inheritdoc />
    public bool? CanInspectMaintenanceEntry(string fullPath) => _fs.Stat(fullPath) is { } entry ? !entry.IsDataless : null;

    /// <inheritdoc />
    public Task<LocalState> GetMaintenanceFileStateAsync(string path, CancellationToken cancellationToken)
    {
        if (_catalog.FindByPath(path) is not { IsDirectory: false } row)
        {
            return Task.FromResult(LocalState.Missing with { Unavailable = true });
        }

        var source = SourceOf(row, path);
        var dirty = row.StagedKind == StagedKind.Pending || source is { } present
            && (row.CleanHash is null || !string.Equals(row.CleanHash, row.CurrentHash, StringComparison.Ordinal)
                || row.HashedSize != present.Size || row.HashedTicks != present.Ticks);
        return Task.FromResult(new LocalState(true, NodeKind.File, source is not null, dirty, source?.Size ?? row.Size, default));
    }

    /// <inheritdoc />
    public Task MaterializePlaceholderAsync(PlaceholderSpec spec, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(spec);

        // Looking at the domain folder can wait on the system, which can be waiting on the extension, which needs the
        // catalog. So no file system call is made while the catalog is locked.
        var existing = spec.Kind == NodeKind.File && spec.Path.Length > 0 ? _catalog.FindByPath(spec.Path) : null;
        var hasLocalContent = existing is not null && HasLocalContent(existing, spec.Path);
        var changed = _catalog.InTransaction(() => MaterializeLocked(spec, hasLocalContent));
        if (changed)
        {
            NotifyChanged();
        }

        return Task.CompletedTask;
    }

    private bool MaterializeLocked(PlaceholderSpec spec, bool hasLocalContent)
    {
        var parts = Split(spec.Path);
        if (parts.Length == 0)
        {
            return false;
        }

        var parent = EnsureFolder(string.Join('/', parts[..^1]));
        var name = parts[^1];
        var engineId = spec.NodeId?.ToString();
        var existing = _catalog.FindChild(parent.Id, name);
        var isDir = spec.Kind == NodeKind.Folder;

        var changedKind = false;
        if (existing is not null && existing.IsDirectory != isDir)
        {
            _log.LogWarning("{Path} changed between file and folder; replacing what the system was shown.", spec.Path);
            _catalog.RemoveSubtree(existing.Id, tombstone: true);
            existing = null;
            changedKind = true;
        }

        if (existing is null)
        {
            // A node id names one item. When the node's file was moved aside (an edit kept as a conflict copy) that item
            // is the moved file and carries the user's bytes, so the placeholder that takes the name back is a new item.
            var taken = false;
            if (engineId is not null && _catalog.Get(engineId) is not null)
            {
                taken = true;
                _catalog.Update(engineId, r => r with { EngineId = null });
            }

            var seq = _catalog.NextSeq();
            _catalog.Save(new ItemRow
            {
                // The system is told the old item is gone and shown a new one, because it is not documented to take an item that
                // keeps its identifier and turns from a file into a folder.
                Id = engineId is null || taken || changedKind ? NewProvisionalId() : engineId,
                Parent = parent.Id,
                Name = name,
                IsDirectory = isDir,
                Size = isDir ? 0 : spec.Size,
                Version = spec.Version,
                ContentVersion = ContentVersionOf(spec.Version),
                MetaVersion = seq,
                Mtime = NowMs / 1000.0,
                ChangeSeq = seq,
                EngineId = engineId,
            });
            TouchFolder(parent.Id);
            return true;
        }

        var updated = existing with { EngineId = engineId ?? existing.EngineId };
        var changed = false;
        if (!isDir && !hasLocalContent && (existing.Size != spec.Size || existing.Version != spec.Version))
        {
            updated = updated with
            {
                Size = spec.Size,
                Version = spec.Version,
                ContentVersion = ContentVersionOf(spec.Version),
                KeepDownloaded = false,
                CleanHash = null,
                CurrentHash = null,
                ChangeSeq = _catalog.NextSeq(),
            };
            changed = true;
        }

        if (updated != existing)
        {
            _catalog.Save(updated);
        }

        return changed;
    }

    /// <summary>
    /// Whether the file holds a save the system delivered and the engine has not committed, or bytes in the folder that
    /// differ from what the server has.
    /// </summary>
    private async Task<bool> HoldsUnuploadedEditsAsync(ItemRow row, string path, CancellationToken ct)
    {
        if (row.StagedKind == StagedKind.Pending)
        {
            return true;
        }

        if (SourceOf(row, path) is not { } source)
        {
            return false;
        }

        var hash = await CurrentHashAsync(row, source, ct).ConfigureAwait(false);
        return row.CleanHash is null || !string.Equals(hash, row.CleanHash, StringComparison.Ordinal);
    }

    private bool HasLocalContent(ItemRow row, string path) => SourceOf(row, path) is not null;

    /// <inheritdoc />
    public async Task HydrateAsync(string path, Stream content, long version, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(content);
        var row = _catalog.FindByPath(path) ?? throw new FileNotFoundException($"'{path}' is not in the catalog.", path);
        if (row.IsDirectory)
        {
            throw new IOException($"'{path}' is a folder.");
        }

        // The seam: content is never installed over edits that are not recorded as uploaded.
        if (await HoldsUnuploadedEditsAsync(row, path, cancellationToken).ConfigureAwait(false))
        {
            throw new ConcurrentEditException(path);
        }

        var final = Path.Combine(_stagingDirectory, row.Id + ".h");
        var temp = Path.Combine(_stagingDirectory, Guid.NewGuid().ToString("N") + ".part");
        string hash;
        long length;
        try
        {
            await using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, FileOptions.Asynchronous))
            {
                (hash, length) = await ContentHash.CopyAsync(content, output, cancellationToken).ConfigureAwait(false);
            }

            File.Move(temp, final, overwrite: true);
        }
        catch
        {
            TryDelete(temp);
            throw;
        }

        var staged = new FileInfo(final);
        var ticks = (staged.LastWriteTimeUtc - DateTime.UnixEpoch).Ticks;
        var metadataChanged = false;

        // Tests use this to let a save land while the content was being copied.
        AfterHydrateCopy?.Invoke();

        // The copy took a while. A save the system delivered meanwhile replaced the generation this hydration started from,
        // and installing over it would orphan the save and let the engine commit it as an edit of the new version.
        var updated = UpdateIfObserved(row, r =>
        {
            metadataChanged = !r.KeepDownloaded || r.Version != version || r.Size != length;
            var seq = metadataChanged ? _catalog.NextSeq() : r.ChangeSeq;
            return r with
            {
                Size = length,
                Version = version,
                ContentVersion = ContentVersionOf(version),
                KeepDownloaded = true,
                CleanHash = hash,
                CurrentHash = hash,
                HashedSize = length,
                HashedTicks = ticks,
                StagedPath = final,
                StagedKind = StagedKind.Hydrated,
                StagedUntilMs = NowMs + (long)_options.HydratedHold.TotalMilliseconds,
                ChangeSeq = seq,
            };
        });

        if (updated is null)
        {
            // The staged file is the hydration's own only when the row did not take another generation's under the same name.
            if (_catalog.Get(row.Id) is not { } current)
            {
                TryDelete(final);
                throw new FileNotFoundException($"'{path}' was removed while it downloaded.", path);
            }

            if (!string.Equals(current.StagedPath, final, StringComparison.Ordinal))
            {
                TryDelete(final);
            }

            throw new ConcurrentEditException(path);
        }

        if (metadataChanged)
        {
            NotifyChanged();
        }

        bool fetching;
        lock (_fetching)
        {
            fetching = _fetching.ContainsKey(row.Id);
        }

        // A fetch the system itself started takes the staged copy as soon as it is written; a hydrate nobody asked
        // for (a project pull) has to ask the system to come and get it.
        if (!fetching)
        {
            _downloads.Writer.TryWrite(row.Id);
        }
    }

    /// <inheritdoc />
    public bool PrepareLocalPull(string path)
    {
        if (Folder is not { } folder || _fs.Stat(LocalFile(folder, path)) is not { IsDirectory: false } disk
            || _catalog.FindByPath(path) is not { IsDirectory: false } row || IsUnconfirmed(row)
            || row.StagedKind == StagedKind.Pending || !IsUploaded(row))
        {
            return false;
        }

        if (disk.IsDataless && SourceOf(row, path) is null)
        {
            return true;
        }

        if (!row.KeepDownloaded)
        {
            if (SetRetention(row, true) is null)
            {
                return false;
            }
        }

        if (disk.IsDataless)
        {
            _downloads.Writer.TryWrite(row.Id);
        }

        return false;
    }

    private ItemRow? SetRetention(ItemRow row, bool keep)
    {
        var updated = UpdateIfObserved(row, r => r with { KeepDownloaded = keep, ChangeSeq = _catalog.NextSeq() });
        if (updated is not null)
        {
            NotifyChanged();
        }

        return updated;
    }

    /// <inheritdoc />
    public Task EvictAsync(PlaceholderSpec placeholder, CancellationToken cancellationToken) =>
        EvictCoreAsync(placeholder, maintenance: false, cancellationToken);

    /// <inheritdoc />
    public Task EvictForMaintenanceAsync(PlaceholderSpec placeholder, (string Path, long Device, long Inode)? rootIdentity,
        CancellationToken cancellationToken) => EvictCoreAsync(placeholder, maintenance: true, cancellationToken);

    private async Task EvictCoreAsync(PlaceholderSpec placeholder, bool maintenance, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(placeholder);
        var row = _catalog.FindByPath(placeholder.Path);
        if (row is null || row.IsDirectory)
        {
            return;
        }

        if (row.StagedKind == StagedKind.Pending)
        {
            // Answering "done" would let the engine forget the content while the edit is still only here; failing makes it look
            // again, find the edit, and keep it.
            // The seam's "not evictable now": the engine looks at the file again instead of treating it as clean.
            throw new ConcurrentEditException(placeholder.Path);
        }

        var domainPath = await EnsureDomainAsync(cancellationToken).ConfigureAwait(false);
        var onDisk = _fs.Stat(LocalFile(domainPath, placeholder.Path));

        // The engine checked the file was clean a moment ago. A save in the time since would be removed with the
        // content, so the bytes are compared once more, as close to the removal as this side can get.
        if (onDisk is { IsDirectory: false, IsDataless: false }
            && !string.Equals(
                await HashFileAsync(LocalFile(domainPath, placeholder.Path), cancellationToken).ConfigureAwait(false),
                row.CleanHash, StringComparison.Ordinal))
        {
            throw new ConcurrentEditException(placeholder.Path);
        }

        var announce = IsUnconfirmed(row);
        if (announce)
        {
            // Automatic maintenance must go through macOS. Until the item is announced a path-only
            // deletion could race with an editor replacing the file after the hash check.
            if (maintenance)
            {
                throw new ConcurrentEditException(placeholder.Path);
            }

            // The system has not heard of this file yet, so it cannot be asked to evict it. The engine only evicts
            // clean files, so the bytes are on the server: removing them here and announcing the item as a
            // placeholder gives the same result.
            if (onDisk is { IsDirectory: false })
            {
                File.Delete(LocalFile(domainPath, placeholder.Path));
            }

            _tracked.TryRemove(placeholder.Path, out _);
        }
        else if (onDisk is { IsDirectory: false, IsDataless: false })
        {
            await EvictLocalAsync(row, domainPath, placeholder.Path, cancellationToken).ConfigureAwait(false);
        }

        // The system took the bytes while a save could have been delivered. Whatever the row holds now that it did not when
        // it was read is not this eviction's to clear, and not a placeholder either.
        var changed = false;
        var evicted = UpdateIfObserved(row, r =>
        {
            changed = announce || r.KeepDownloaded || r.Version != placeholder.Version || r.Size != placeholder.Size;
            return r with
            {
                StagedPath = null,
                StagedKind = StagedKind.None,
                StagedUntilMs = 0,
                CurrentHash = null,
                KeepDownloaded = false,
                CleanHash = null,
                HashedSize = -1,
                HashedTicks = -1,
                Size = placeholder.Size,
                Version = placeholder.Version,
                ContentVersion = ContentVersionOf(placeholder.Version),
                ChangeSeq = changed ? _catalog.NextSeq() : r.ChangeSeq,
            };
        });
        if (evicted is null)
        {
            throw new ConcurrentEditException(placeholder.Path);
        }

        if (row.StagedPath is { } staged)
        {
            TryDelete(staged);
        }

        if (changed)
        {
            NotifyChanged();
        }
    }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<long, TaskCompletionSource> _policyReplies = new();

    private async Task EvictLocalAsync(ItemRow row, string domainPath, string path, CancellationToken ct)
    {
        var full = LocalFile(domainPath, path);
        var release = row.KeepDownloaded;
        var served = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (release)
        {
            row = SetRetention(row, false) ?? throw new ConcurrentEditException(path);
            _policyReplies[row.ChangeSeq] = served;
        }

        try
        {
            using var operation = BeginSystemOperation([row.Id]);
            if (release)
            {
                // Send the policy before requesting eviction. Waiting for the background signal delay
                // here would block the mount's tree lock once per file.
                await _host.SignalWorkingSetAsync(_domain, ct).ConfigureAwait(false);
            }

            for (var attempt = 0; ; attempt++)
            {
                if (release)
                {
                    var disk = _fs.Stat(full);
                    if (disk is { IsDirectory: false, IsDataless: true })
                    {
                        return;
                    }

                    if (disk is not { IsDirectory: false } || _catalog.Get(row.Id) != row || !string.Equals(
                        await HashFileAsync(full, ct).ConfigureAwait(false), row.CleanHash, StringComparison.Ordinal))
                    {
                        throw new ConcurrentEditException(path);
                    }
                }

                var failures = await _host.EvictAsync(_domain, [row.Id], ct).ConfigureAwait(false);
                if (failures.Count == 0 || _fs.Stat(full) is { IsDirectory: false, IsDataless: true })
                {
                    return;
                }

                if (!release || attempt != 0)
                {
                    throw new IOException($"The system would not evict '{path}': {failures[0].Message}");
                }

                // A signal only schedules enumeration. On refusal, allow the extension to collect the
                // released item and macOS to process the reply. Never wait indefinitely for a lost page.
                try
                {
                    await served.Task.WaitAsync(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    _log.LogDebug("Working set did not request the policy for {Path} before retry.", path);
                }

                await Task.Delay(TimeSpan.FromMilliseconds(75), ct).ConfigureAwait(false);
            }
        }
        catch
        {
            if (release && _fs.Stat(full) is { IsDirectory: false, IsDataless: false }
                && _catalog.Get(row.Id) is { } current && current.ChangeSeq == row.ChangeSeq
                && current.CurrentHash == row.CurrentHash)
            {
                SetRetention(current, true);
            }

            throw;
        }
        finally
        {
            if (release)
            {
                _policyReplies.TryRemove(row.ChangeSeq, out _);
            }
        }
    }

    /// <inheritdoc />
    public async Task<bool> RemoveAsync(string path, CancellationToken cancellationToken)
    {
        var row = _catalog.FindByPath(path);
        if (row is null || row.Id == ItemCatalog.RootId)
        {
            return true;
        }

        // An edit that is only here (delivered by the system and not uploaded, or saved in the folder) must not go with the
        // row: the system would then be told the item is gone while it still holds the user's newest bytes, and it deletes
        // them. The engine keeps a file for which this fails and uploads it as a new one.
        if (!row.IsDirectory && await HoldsUnuploadedEditsAsync(row, path, cancellationToken).ConfigureAwait(false))
        {
            throw new ConcurrentEditException(path);
        }

        var delivered = false;
        var removedRows = _catalog.RemoveSubtreeIf(row.Id, tombstone: true, current =>
        {
            if (current.StagedKind == StagedKind.Pending)
            {
                delivered = true;
                return false;
            }

            return !current.IsDirectory || _catalog.Children(current.Id, null, 1).Count == 0;
        });
        if (delivered)
        {
            throw new ConcurrentEditException(path);
        }

        if (removedRows is null)
        {
            return false;
        }

        foreach (var removed in removedRows)
        {
            DeleteStaged(removed);
        }

        TouchFolder(row.Parent);
        NotifyChanged();
        return true;
    }

    /// <inheritdoc />
    public async Task MoveAsync(string fromPath, string toPath, CancellationToken cancellationToken)
    {
        // A file moved aside as a conflict copy holds an edit that exists nowhere else. The system renames its own copy
        // some time after the catalog says so, and until then the new path has no file, so the bytes are staged first.
        if (_catalog.FindByPath(fromPath) is { IsDirectory: false } moving && SourceOf(moving, fromPath) is { } content
            && !content.FilePath.StartsWith(_stagingDirectory, StringComparison.Ordinal))
        {
            var hash = await CurrentHashAsync(moving, content, cancellationToken).ConfigureAwait(false);
            if (!string.Equals(hash, moving.CleanHash, StringComparison.Ordinal))
            {
                await StagePendingCopyAsync(moving, content, hash, cancellationToken).ConfigureAwait(false);
            }
        }

        var moved = _catalog.InTransaction(() =>
        {
            var row = _catalog.FindByPath(fromPath);
            if (row is null)
            {
                return false;
            }

            var parts = Split(toPath);
            if (parts.Length == 0)
            {
                throw new IOException("A file cannot be moved onto the mount root.");
            }

            var parent = EnsureFolder(string.Join('/', parts[..^1]));
            var name = parts[^1];
            if (row.Parent == parent.Id && row.Name == name)
            {
                return false;
            }

            if (_catalog.FindChild(parent.Id, name) is { } occupant && occupant.Id != row.Id)
            {
                throw new IOException($"'{toPath}' already exists.");
            }

            var seq = _catalog.NextSeq();
            _catalog.Save(row with { Parent = parent.Id, Name = name, MetaVersion = seq, ChangeSeq = seq });
            return true;
        });

        if (moved)
        {
            NotifyChanged();
        }
    }

    /// <summary>Keeps an immutable copy of local bytes, named by their hash, as the pending content of an item.</summary>
    private async Task StagePendingCopyAsync(ItemRow row, Source content, string hash, CancellationToken ct)
    {
        var final = Path.Combine(_stagingDirectory, $"{row.Id}.{hash[..16]}.p");
        var temp = Path.Combine(_stagingDirectory, Guid.NewGuid().ToString("N") + ".part");
        try
        {
            await using (var input = new FileStream(content.FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 81920, FileOptions.Asynchronous))
            await using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, FileOptions.Asynchronous))
            {
                var (copied, _) = await ContentHash.CopyAsync(input, output, ct).ConfigureAwait(false);
                if (!string.Equals(copied, hash, StringComparison.Ordinal))
                {
                    throw new IOException($"'{row.Name}' changed while it was being kept; it will be looked at again.");
                }
            }

            File.Move(temp, final, overwrite: true);
        }
        catch
        {
            TryDelete(temp);
            throw;
        }

        string? old = null;
        _catalog.Update(row.Id, r =>
        {
            old = r.StagedPath is { } p && !string.Equals(p, final, StringComparison.Ordinal) ? p : null;
            return r with { StagedPath = final, StagedKind = StagedKind.Pending, CurrentHash = hash };
        });
        if (old is not null)
        {
            TryDelete(old);
        }
    }

    /// <inheritdoc />
    public Task<Stream> OpenReadAsync(string path, CancellationToken cancellationToken)
    {
        var row = _catalog.FindByPath(path) ?? throw new FileNotFoundException($"'{path}' does not exist.", path);
        var source = SourceOf(row, path) ?? throw new IOException($"'{path}' is a placeholder and has no content here.");
        Stream stream = new FileStream(
            source.FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 81920, FileOptions.Asynchronous);
        return Task.FromResult(stream);
    }

    /// <inheritdoc />
    public async Task<LocalState> GetStateAsync(string path, CancellationToken cancellationToken)
    {
        var row = _catalog.FindByPath(path);
        if (row is null)
        {
            return LocalState.Missing;
        }

        var modified = DateTimeOffset.FromUnixTimeMilliseconds((long)(row.Mtime * 1000));
        NodeId? nodeId = Guid.TryParse(row.EngineId, out var id) ? NodeId.From(id) : null;
        if (row.IsDirectory)
        {
            return new LocalState(true, NodeKind.Folder, true, false, 0, modified) { NodeId = nodeId };
        }

        var source = SourceOf(row, path);
        if (source is not { } found)
        {
            return new LocalState(true, NodeKind.File, false, false, row.Size, modified) { NodeId = nodeId };
        }

        Track(path, found);
        var hash = await CurrentHashAsync(row, found, cancellationToken).ConfigureAwait(false);
        var dirty = row.CleanHash is null || !string.Equals(hash, row.CleanHash, StringComparison.Ordinal);
        var fileModified = new DateTimeOffset(DateTime.UnixEpoch.AddTicks(found.Ticks), TimeSpan.Zero);
        return new LocalState(true, NodeKind.File, true, dirty, found.Size, fileModified, Generation: hash) { NodeId = nodeId };
    }

    /// <inheritdoc />
    public string? GetPathForNode(NodeId nodeId) =>
        _catalog.FindByEngineId(nodeId.ToString()) is { } row ? _catalog.PathOf(row.Id) : null;

    /// <inheritdoc />
    public void RecordNodeId(string path, NodeId nodeId)
    {
        var engineId = nodeId.ToString();
        _catalog.InTransaction(() =>
        {
            if (_catalog.FindByPath(path) is { } row && row.EngineId != engineId && _catalog.FindByEngineId(engineId) is null)
            {
                _catalog.Save(row with { EngineId = engineId });
            }
        });
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<LocalEntry> EnumerateAsync(
        string folderPath, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var folder = _catalog.FindByPath(folderPath);
        if (folder is not { IsDirectory: true })
        {
            yield break;
        }

        string? after = null;
        while (true)
        {
            var page = _catalog.Children(folder.Id, after, 500);
            foreach (var child in page)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var childPath = folderPath.Length == 0 ? child.Name : folderPath + "/" + child.Name;
                yield return new LocalEntry(
                    childPath,
                    child.IsDirectory ? NodeKind.Folder : NodeKind.File,
                    child.IsDirectory || SourceOf(child, childPath) is not null);
            }

            if (page.Count < 500)
            {
                yield break;
            }

            after = page[^1].Name;
            await Task.Yield();
        }
    }

    /// <inheritdoc />
    public async Task MarkCleanAsync(string path, CancellationToken cancellationToken) =>
        await MarkCleanCoreAsync(path, null, null, cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    /// <remarks>The generation this adapter reports is the content's hash, so it is checked against the same value.</remarks>
    public Task<bool> MarkCleanAsync(
        string path, Drive.Contracts.ContentHash committedHash, string? observedGeneration, CancellationToken cancellationToken) =>
        MarkCleanCoreAsync(path, committedHash.Hex, observedGeneration, cancellationToken);

    private async Task<bool> MarkCleanCoreAsync(string path, string? committed, string? observedGeneration, CancellationToken cancellationToken)
    {
        var row = _catalog.FindByPath(path);
        if (row is null || row.IsDirectory || SourceOf(row, path) is not { } source)
        {
            return true;
        }

        // What is read now is the file as it is at this moment. When the engine says which content it committed and the
        // file holds something else, a newer save landed while the upload finished: it is not the committed content, so
        // nothing is recorded and nothing staged is released.
        var hash = await CurrentHashAsync(row, source, cancellationToken).ConfigureAwait(false);
        if ((committed is not null && !string.Equals(hash, committed, StringComparison.OrdinalIgnoreCase))
            || (observedGeneration is not null && !string.Equals(hash, observedGeneration, StringComparison.Ordinal)))
        {
            return false;
        }

        var diskHasIt = Folder is { } folderPath
            && _fs.Stat(LocalFile(folderPath, path)) is { IsDirectory: false, IsDataless: false } onDisk
            && string.Equals(
                await HashFileAsync(LocalFile(folderPath, path), cancellationToken).ConfigureAwait(false), hash, StringComparison.Ordinal)
            && onDisk.Size == source.Size;
        string? discard = null;
        var applied = false;
        var notifySystem = false;
        _catalog.Update(row.Id, r =>
        {
            // The row may have moved on since it was read: only the generation that was confirmed is touched.
            if (r.CurrentHash is not null && !string.Equals(r.CurrentHash, hash, StringComparison.Ordinal) && r.StagedKind == StagedKind.Pending)
            {
                return r;
            }

            applied = true;
            var confirmsPending = r.StagedKind == StagedKind.Pending && string.Equals(r.CurrentHash, hash, StringComparison.Ordinal);
            var release = confirmsPending && diskHasIt;
            discard = release ? r.StagedPath : null;
            var next = r with
            {
                KeepDownloaded = true,
                CleanHash = hash,
                CurrentHash = hash,
                StagedPath = release ? null : r.StagedPath,
                StagedKind = release ? StagedKind.None : r.StagedKind,
            };

            // The item's "uploaded" flag turning true is a change the system only learns about by being told.
            notifySystem = !IsUnconfirmed(r) && (!r.KeepDownloaded || (!IsUploaded(r) && IsUploaded(next)));
            if (!notifySystem)
            {
                return next;
            }

            var seq = _catalog.NextSeq();
            return next with { ChangeSeq = seq };
        });

        if (discard is not null)
        {
            TryDelete(discard);
        }

        if (notifySystem)
        {
            NotifyChanged();
        }

        return applied;
    }

    // ---- helpers ----

    private void DeleteStaged(ItemRow row)
    {
        if (row.StagedPath is { } staged)
        {
            TryDelete(staged);
        }
    }

    /// <summary>
    /// Hashes a file in the domain folder. A refusal to read it is reported under the mount-relative path, the name the
    /// engine knows the file by, not the absolute one; a read that succeeds is what ends a refusal noted for that path.
    /// </summary>
    private async Task<string> HashFileAsync(string fullPath, CancellationToken ct)
    {
        var root = _domainPath;
        var relative = root is not null && fullPath.StartsWith(root, StringComparison.Ordinal)
            ? Path.GetRelativePath(root, fullPath).Replace(Path.DirectorySeparatorChar, '/')
            : fullPath;
        try
        {
            var hash = await ContentHash.OfFileAsync(fullPath, ct).ConfigureAwait(false);
            _unreadable.TryRemove(relative, out _);
            return hash;
        }
        catch (LocalContentUnreadableException ex)
        {
            throw new LocalContentUnreadableException(relative, ex.InnerException ?? ex);
        }
    }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _unreadable = new(StringComparer.Ordinal);

    /// <summary>Warns that a path cannot be read, once for as long as it stays unreadable.</summary>
    private void NoteUnreadable(string path, LocalContentUnreadableException ex)
    {
        if (_unreadable.TryAdd(path, 0))
        {
            _log.LogWarning(ex, "{Path} cannot be read right now; it is looked at again until it can be.", path);
        }
    }

    private void TryDelete(string file)
    {
        try
        {
            File.Delete(file);
        }
        catch (IOException ex)
        {
            _log.LogWarning(ex, "Could not delete the staged file {File}.", file);
        }
        catch (UnauthorizedAccessException ex)
        {
            _log.LogWarning(ex, "Could not delete the staged file {File}.", file);
        }
    }
}
