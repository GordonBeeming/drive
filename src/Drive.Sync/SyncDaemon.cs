using System.Globalization;
using Drive.Contracts;
using Drive.Contracts.Client;
using Drive.Contracts.Errors;
using Drive.Sync.Control;
using Drive.Sync.Engine;
using Drive.Sync.Platform;
using Drive.Sync.Rules;
using Drive.Sync.State;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Drive.Sync;

/// <summary>Raised when another daemon already holds the state directory.</summary>
public sealed class DaemonAlreadyRunningException(string stateDirectory)
    : Exception($"Another sync daemon is already running with the state directory '{stateDirectory}'.");

/// <summary>
/// The sync daemon: one per user, holding a lock on its state directory, with one <see cref="MountEngine"/> per
/// attached mount and a control socket for the CLI. Start it, attach mounts, stop it; everything it has queued
/// survives in the state database.
/// </summary>
public sealed class SyncDaemon : IAsyncDisposable
{
    private readonly IDriveApi _api;
    private readonly IPlatformAdapterFactory _adapters;
    private readonly DriveSyncOptions _options;
    private readonly ILoggerFactory _loggerFactory;
    private readonly ILogger _log;
    private readonly Dictionary<MountId, MountEngine> _engines = [];
    private readonly SemaphoreSlim _mountsGate = new(1, 1);

    // Mounts whose detach is still tearing down. They are reserved until it finishes: an attach of the same mount in the
    // meantime would have its attachment, rows and adapter state removed by that teardown.
    private readonly HashSet<MountId> _detaching = [];

    /// <summary>Called with a step name between the steps of a detach; tests run a competing call from it.</summary>
    internal Func<string, Task>? Steps { get; set; }

    /// <summary>Given to each engine as it is made, so a test can hold a step that runs before it could reach the engine.</summary>
    internal Func<string, CancellationToken, Task>? EngineSteps { get; set; }

    private FileStream? _lockFile;
    private StateStore? _store;
    private SyncContext? _ctx;
    private DaemonControlServer? _control;
    private bool _started;
    private bool _disposed;

    /// <summary>Creates a daemon. Nothing runs until <see cref="StartAsync"/>.</summary>
    public SyncDaemon(IDriveApi api, IPlatformAdapterFactory adapters, DriveSyncOptions options, ILoggerFactory? loggerFactory = null)
    {
        ArgumentNullException.ThrowIfNull(api);
        ArgumentNullException.ThrowIfNull(adapters);
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        _api = api;
        _adapters = adapters;
        _options = options;
        _loggerFactory = loggerFactory ?? NullLoggerFactory.Instance;
        _log = _loggerFactory.CreateLogger<SyncDaemon>();
    }

    /// <summary>Where the control socket listens.</summary>
    public string ControlSocketPath =>
        Control.ControlSocketPath.Resolve(_options.StateDirectory, _options.SocketFallbackRoot ?? Path.GetTempPath()).Path;

    /// <summary>This device's id, known once the daemon has started.</summary>
    public DeviceId? DeviceId => _ctx?.DeviceId;

    /// <summary>
    /// Takes the state directory's lock, opens the state database, restarts every attached mount and opens the
    /// control socket. Mounts catch up in the background; await <see cref="WaitUntilReadyAsync"/> to wait for them.
    /// </summary>
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (_started)
        {
            throw new InvalidOperationException("The daemon is already started.");
        }

        UnicodeNames.RequireNormalization();

        var stateDirectory = Path.GetFullPath(_options.StateDirectory);
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(stateDirectory);
        }
        else
        {
            Directory.CreateDirectory(
                stateDirectory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        _lockFile = AcquireLock(stateDirectory);
        try
        {
            // A control socket the CLI cannot reach leaves the daemon unusable, so a socket path that cannot be made
            // to fit stops the start here, before anything else is running, instead of syncing with no way in.
            var socketPath = _options.EnableControlServer ? Control.ControlSocketPath.PrepareForServer(stateDirectory, _options.SocketFallbackRoot ?? Path.GetTempPath()) : null;

            _store = StateStore.Open(Path.Combine(stateDirectory, "state.db"));
            var deviceId = _options.DeviceId ?? (await _api.WhoAmIAsync(cancellationToken).ConfigureAwait(false)).DeviceId
                ?? throw new InvalidOperationException("The API session has no device; sign in as a device first.");

            var temp = Path.Combine(stateDirectory, "tmp");
            ClearDirectory(temp);
            _ctx = new SyncContext(_api, _store, _options, _loggerFactory, deviceId, temp);

            var attached = _store.ListAttachments();
            foreach (var orphan in OrphanedAdapterState(stateDirectory, attached))
            {
                DeleteAdapterState(orphan);
            }

            foreach (var attachment in attached)
            {
                StartEngine(attachment);
            }

            if (socketPath is not null)
            {
                _control = new DaemonControlServer(
                    socketPath, HandleControlAsync, _loggerFactory.CreateLogger("Drive.Sync.Control"));
                _control.Start();
            }

            _started = true;
        }
        catch
        {
            await ReleaseAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>Completes when every attached mount has caught up with the server and scanned its local tree.</summary>
    public async Task WaitUntilReadyAsync(CancellationToken cancellationToken)
    {
        MountEngine[] engines;
        await _mountsGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            lock (_engines)
            {
                engines = [.. _engines.Values];
            }
        }
        finally
        {
            _mountsGate.Release();
        }

        await Task.WhenAll(engines.Select(e => e.Ready)).WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Stops every mount gracefully, closes the socket and releases the lock. Queued work stays stored.</summary>
    public async Task StopAsync()
    {
        await ReleaseAsync().ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        await ReleaseAsync().ConfigureAwait(false);
        _mountsGate.Dispose();
    }

    private async Task ReleaseAsync()
    {
        if (_control is not null)
        {
            await _control.DisposeAsync().ConfigureAwait(false);
            _control = null;
        }

        MountEngine[] engines;
        await _mountsGate.WaitAsync().ConfigureAwait(false);
        try
        {
            lock (_engines)
            {
                engines = [.. _engines.Values];
                _engines.Clear();
            }
        }
        finally
        {
            _mountsGate.Release();
        }

        foreach (var engine in engines)
        {
            await engine.DisposeAsync().ConfigureAwait(false);
        }

        _store?.Dispose();
        _store = null;
        if (_lockFile is not null)
        {
            await _lockFile.DisposeAsync().ConfigureAwait(false);
            _lockFile = null;
        }

        _started = false;
    }

    private static IEnumerable<MountId> OrphanedAdapterState(string stateDirectory, IReadOnlyList<AttachmentRow> attached)
    {
        var root = Path.Combine(stateDirectory, "mounts");
        if (!Directory.Exists(root))
        {
            yield break;
        }

        var known = attached.Select(a => a.MountId).ToHashSet();
        foreach (var directory in Directory.EnumerateDirectories(root))
        {
            if (MountId.TryParse(Path.GetFileName(directory), CultureInfo.InvariantCulture, out var id) && !known.Contains(id))
            {
                yield return id;
            }
        }
    }

    private void DeleteAdapterState(MountId mount)
    {
        var directory = Path.Combine(Path.GetFullPath(_options.StateDirectory), "mounts", mount.ToString());
        try
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
        catch (IOException ex)
        {
            _log.LogWarning(ex, "Could not remove the left-over adapter state of mount {Mount}.", mount);
        }
    }

    private static FileStream AcquireLock(string stateDirectory)
    {
        try
        {
            return new FileStream(
                Path.Combine(stateDirectory, "daemon.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException)
        {
            throw new DaemonAlreadyRunningException(stateDirectory);
        }
    }

    private static void ClearDirectory(string directory)
    {
        if (Directory.Exists(directory))
        {
            Directory.Delete(directory, recursive: true);
        }

        Directory.CreateDirectory(directory);
    }

    private SyncContext Context => _ctx ?? throw new InvalidOperationException("The daemon is not started.");

    private MountEngine StartEngine(AttachmentRow attachment, bool initialAttach = false)
    {
        var context = Context;
        var adapterState = Path.Combine(
            Path.GetFullPath(_options.StateDirectory), "mounts", attachment.MountId.ToString());
        Directory.CreateDirectory(adapterState);
        var adapter = _adapters.Create(new PlatformAdapterContext(
            attachment.MountId, attachment.MountName, attachment.LocalPath, adapterState));
        var engine = new MountEngine(context, attachment, adapter, initialAttach) { Steps = EngineSteps };
        lock (_engines)
        {
            _engines[attachment.MountId] = engine;
        }

        engine.Start();
        return engine;
    }

    // ---- operations ----

    /// <summary>Attaches a mount, named by id or by name, at <paramref name="localPath"/> and waits until it is ready.</summary>
    public async Task<AttachResult> AttachAsync(string mount, string localPath, RuleSet? rules, CancellationToken cancellationToken)
    {
        var context = Context;
        var info = await ResolveMountAsync(mount, cancellationToken).ConfigureAwait(false);
        var fullPath = Path.GetFullPath(localPath);

        MountEngine engine;
        await _mountsGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            MountEngine[] current;
            lock (_engines)
            {
                current = [.. _engines.Values];
            }

            if (current.Any(e => e.MountId == info.Id))
            {
                throw new SyncRequestException(ControlErrors.BadRequest, $"Mount '{info.Name}' is already attached.");
            }

            lock (_engines)
            {
                if (_detaching.Contains(info.Id))
                {
                    throw new SyncRequestException(
                        ControlErrors.BadRequest, $"Mount '{info.Name}' is still being detached here; attach it again once that has finished.");
                }
            }

            if (current.Any(e => string.Equals(e.LocalPath, fullPath, StringComparison.Ordinal)))
            {
                throw new SyncRequestException(ControlErrors.BadRequest, $"'{fullPath}' already holds another mount.");
            }

            // No attachment row means whatever an adapter left for this mount is from a detach that did not finish.
            DeleteAdapterState(info.Id);
            var effective = _options.DefaultRules.WithDefaults().Merge(rules ?? new RuleSet());
            var row = new AttachmentRow(info.Id, info.Name, fullPath, info.RootNodeId, 0, false, effective, 0);
            context.Store.UpsertAttachment(row);
            try
            {
                engine = StartEngine(row, initialAttach: true);
            }
            catch
            {
                context.Store.DeleteAttachment(info.Id);
                throw;
            }
        }
        finally
        {
            _mountsGate.Release();
        }

        try
        {
            await engine.Ready.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await RollBackAttachAsync(engine).ConfigureAwait(false);
            throw;
        }

        return new AttachResult(info.Id, info.Name, fullPath);
    }

    /// <summary>
    /// A mount that never became ready leaves nothing behind: no attachment row, and whatever its adapter had made
    /// (a domain, a link) is taken away again.
    /// </summary>
    private async Task RollBackAttachAsync(MountEngine engine)
    {
        lock (_engines)
        {
            _engines.Remove(engine.MountId);
            _detaching.Add(engine.MountId);
        }

        try
        {
            await engine.StopAsync().ConfigureAwait(false);
            using var rollbackTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try
            {
                if (engine.Adapter is IAttachRollbackAdapter rollback)
                {
                    await rollback.RollbackAttachAsync(rollbackTimeout.Token).ConfigureAwait(false);
                }
                else if (engine.Adapter is IDetachableAdapter detachable)
                {
                    await detachable.DetachAsync(rollbackTimeout.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (rollbackTimeout.IsCancellationRequested)
            {
                _log.LogWarning("Platform cleanup for attaching '{Mount}' reached its time limit.", engine.MountName);
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
            {
                _log.LogWarning(ex, "Could not undo what attaching '{Mount}' had made.", engine.MountName);
            }

            await engine.DisposeAsync().ConfigureAwait(false);
            Context.Store.DeleteAttachment(engine.MountId);
        }
        finally
        {
            lock (_engines)
            {
                _detaching.Remove(engine.MountId);
            }
        }
    }

    /// <summary>
    /// Stops a mount and forgets its local state. Files in an ordinary folder stay where they are; an adapter that made
    /// a domain or link removes those. Refused, naming the files, while files have edits that were never uploaded,
    /// unless <paramref name="force"/> is set.
    /// </summary>
    public async Task<DetachResult> DetachAsync(string mount, CancellationToken cancellationToken, bool force = false)
    {
        MountEngine engine;
        await _mountsGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            engine = FindEngine(mount);
            var unsynced = engine.UnsyncedPaths();
            if (!force && engine.Adapter is IDetachableAdapter looking)
            {
                unsynced = [.. unsynced.Union(await looking.FindUnsyncedAsync(cancellationToken).ConfigureAwait(false)).Order(StringComparer.Ordinal)];
            }

            if (unsynced.Count > 0 && !force)
            {
                var shown = string.Join(", ", unsynced.Take(5));
                var more = unsynced.Count > 5 ? $" and {unsynced.Count - 5} more" : string.Empty;
                throw new SyncRequestException(
                    ControlErrors.BadRequest,
                    $"'{engine.MountName}' has edits that were not uploaded yet: {shown}{more}. Wait for them to upload, or detach with --force to give them up.");
            }

            lock (_engines)
            {
                _engines.Remove(engine.MountId);
                _detaching.Add(engine.MountId);
            }
        }
        finally
        {
            _mountsGate.Release();
        }

        try
        {
            if (Steps is { } steps)
            {
                await steps("detach:released").ConfigureAwait(false);
            }

            await engine.StopAsync().ConfigureAwait(false);
            var result = DetachResult.None;
            if (engine.Adapter is IDetachableAdapter detachable)
            {
                result = await detachable.DetachAsync(cancellationToken).ConfigureAwait(false);
            }

            // The attachment goes before the adapter's own state does. A kill in between leaves state nobody owns, which
            // the next start removes; the other order would leave an attachment whose local side is empty, which reads as
            // "the user deleted everything".
            Context.Store.DeleteAttachment(engine.MountId);
            await engine.DisposeAsync().ConfigureAwait(false);
            return result;
        }
        finally
        {
            lock (_engines)
            {
                _detaching.Remove(engine.MountId);
            }
        }
    }

    /// <summary>Drops a mount's local state and rebuilds it from the server, adopting files that already match.</summary>
    public async Task<string?> ResetAsync(string mount, CancellationToken cancellationToken)
    {
        MountEngine engine;
        MountEngine replacement;
        await _mountsGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            engine = FindEngine(mount);
            lock (_engines)
            {
                _engines.Remove(engine.MountId);
            }
        }
        finally
        {
            _mountsGate.Release();
        }

        await engine.DisposeAsync().ConfigureAwait(false);
        Context.Store.ResetMount(engine.MountId);
        var row = Context.Store.GetAttachment(engine.MountId)
            ?? throw new InvalidOperationException("The mount is no longer attached.");

        await _mountsGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            replacement = StartEngine(row);
        }
        finally
        {
            _mountsGate.Release();
        }

        if (replacement.Adapter is IPlatformAdapterStartupRecovery)
        {
            // Rebuilding a large mount can take longer than the provider timeout. Only bound the
            // wait for platform startup, leaving the engine running if macOS still needs consent.
            await Task.WhenAny(replacement.AdapterStarting, replacement.Ready)
                .WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await Task.WhenAny(replacement.AdapterStarted, replacement.Ready)
                    .WaitAsync(_options.InitialAttachTimeout, _options.TimeProvider, cancellationToken).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                // The reset is committed. Report its progress without aborting a multi-mount reset.
                return replacement.Error ?? "Check 'drive status' for progress.";
            }
        }

        await replacement.Ready.WaitAsync(cancellationToken).ConfigureAwait(false);
        return null;
    }

    /// <summary>Pulls a path, absolute or relative to <paramref name="mount"/>.</summary>
    public Task<PullResult> PullAsync(string? mount, string path, bool wait, CancellationToken cancellationToken)
    {
        var (engine, relative) = Resolve(mount, path);
        return engine.PullAsync(relative, wait, cancellationToken);
    }

    /// <summary>Evicts clean files at or under a path.</summary>
    public Task<EvictResult> EvictAsync(string? mount, string path, CancellationToken cancellationToken)
    {
        var (engine, relative) = Resolve(mount, path);
        return engine.EvictAsync(relative, cancellationToken);
    }

    /// <summary>Status of every mount and optionally one path.</summary>
    public DaemonStatus GetStatus(string? mount, string? path)
    {
        PathStatus? pathStatus = null;
        IEnumerable<MountEngine> engines;
        lock (_engines)
        {
            engines = [.. _engines.Values];
        }

        if (path is not null)
        {
            var (engine, relative) = Resolve(mount, path);
            pathStatus = engine.GetPathStatus(relative);
            engines = [engine];
        }
        else if (mount is not null)
        {
            engines = [FindEngine(mount)];
        }

        return new DaemonStatus(_options.DeviceName, DeviceId, [.. engines.Select(e => e.GetStatus())], pathStatus);
    }

    /// <summary>The rules of a mount.</summary>
    public RuleSet GetRules(string mount) => FindEngine(mount).GetRules();

    /// <summary>Changes the rules of a mount.</summary>
    public RuleSet SetRules(string mount, RuleSet update) => FindEngine(mount).SetRules(update);

    /// <summary>Re-queues failed transfers of a mount; returns how many.</summary>
    public int RetryFailed(string mount) => FindEngine(mount).RetryFailed();

    /// <summary>
    /// Applies the local deletions a mount is holding because they looked like a lost folder: whatever is still missing
    /// is deleted on the server. Returns how many nodes were deleted.
    /// </summary>
    public Task<int> ConfirmDeletesAsync(string mount, string held, CancellationToken cancellationToken) =>
        FindEngine(mount).ConfirmDeletesAsync(held, cancellationToken);

    /// <summary>Runs the cold-after pass now instead of waiting for its interval.</summary>
    public Task<int> RunColdSweepAsync(string mount, CancellationToken cancellationToken) =>
        FindEngine(mount).ColdSweepAsync(cancellationToken);

    private async Task<Contracts.Mounts.MountInfo> ResolveMountAsync(string mount, CancellationToken ct)
    {
        if (MountId.TryParse(mount, CultureInfo.InvariantCulture, out var id))
        {
            return await _api.GetMountAsync(id, ct).ConfigureAwait(false);
        }

        var all = await _api.ListMountsAsync(ct).ConfigureAwait(false);
        var matches = all.Items.Where(m => string.Equals(m.Name, mount, StringComparison.OrdinalIgnoreCase)).ToList();
        return matches.Count switch
        {
            1 => matches[0],
            0 => throw new SyncRequestException(ControlErrors.NotAttached, $"No mount named '{mount}'."),
            _ => throw new SyncRequestException(ControlErrors.BadRequest, $"More than one mount is named '{mount}'; use its id."),
        };
    }

    /// <summary>The engine of an attached mount, for tests that drive one step by step.</summary>
    internal MountEngine EngineFor(string mount) => FindEngine(mount);

    /// <summary>The active store, for tests that inject failures on the daemon's connection.</summary>
    internal StateStore StoreForTests => Context.Store;

    private MountEngine FindEngine(string mount)
    {
        lock (_engines)
        {
            if (MountId.TryParse(mount, CultureInfo.InvariantCulture, out var id) && _engines.TryGetValue(id, out var byId))
            {
                return byId;
            }

            var named = _engines.Values.Where(e => string.Equals(e.MountName, mount, StringComparison.OrdinalIgnoreCase)).ToList();
            return named.Count == 1
                ? named[0]
                : throw new SyncRequestException(ControlErrors.NotAttached, $"No attached mount matches '{mount}'.");
        }
    }

    /// <summary>Maps a request path (absolute under an attach path, or relative to a named mount) to an engine and a mount-relative path.</summary>
    private (MountEngine Engine, string Relative) Resolve(string? mount, string path)
    {
        List<MountEngine> engines;
        lock (_engines)
        {
            engines = [.. _engines.Values];
        }

        if (Path.IsPathRooted(path))
        {
            var full = Path.GetFullPath(path);
            foreach (var engine in engines)
            {
                foreach (var root in AttachRoots(engine.LocalPath))
                {
                    var relative = Path.GetRelativePath(root, full);
                    if (relative == ".")
                    {
                        return (engine, string.Empty);
                    }

                    if (!relative.StartsWith("..", StringComparison.Ordinal) && !Path.IsPathRooted(relative))
                    {
                        return (engine, relative.Replace('\\', '/'));
                    }
                }
            }

            throw new SyncRequestException(ControlErrors.NotAttached, $"'{path}' is not inside an attached mount.");
        }

        var target = mount is not null ? FindEngine(mount)
            : engines.Count == 1 ? engines[0]
            : throw new SyncRequestException(ControlErrors.BadRequest, "Say which mount the relative path belongs to.");
        var cleaned = path.Replace('\\', '/').Trim('/');
        if (cleaned.Split('/').Contains(".."))
        {
            throw new SyncRequestException(ControlErrors.BadRequest, "A path cannot contain '..'.");
        }

        return (target, cleaned == "." ? string.Empty : cleaned);
    }

    /// <summary>The attach path, and where it points when it is a link (the macOS mount path is a link).</summary>
    private static IEnumerable<string> AttachRoots(string localPath)
    {
        yield return localPath;
        FileSystemInfo? target = null;
        try
        {
            target = new DirectoryInfo(localPath).ResolveLinkTarget(returnFinalTarget: true);
        }
        catch (IOException)
        {
            // Not a link or not readable; the plain path is all there is.
        }

        if (target is not null)
        {
            yield return target.FullName;
        }
    }

    // ---- control ----

    private async Task<ControlResponse> HandleControlAsync(ControlRequest request, CancellationToken ct)
    {
        try
        {
            switch (request.Op)
            {
                case ControlOps.Status:
                    return new ControlResponse(true, Status: GetStatus(request.Mount, request.Path));

                case ControlOps.Pull:
                    return new ControlResponse(
                        true, Pull: await PullAsync(request.Mount, Required(request.Path, "path"), request.Wait, ct).ConfigureAwait(false));

                case ControlOps.Evict:
                    return new ControlResponse(
                        true, Evict: await EvictAsync(request.Mount, Required(request.Path, "path"), ct).ConfigureAwait(false));

                case ControlOps.Attach:
                    return new ControlResponse(
                        true,
                        Attach: await AttachAsync(Required(request.Mount, "mount"), Required(request.LocalPath, "localPath"), request.Rules, ct)
                            .ConfigureAwait(false));

                case ControlOps.Detach:
                    return new ControlResponse(true, Detach: await DetachAsync(Required(request.Mount, "mount"), ct, request.Force).ConfigureAwait(false));

                case ControlOps.ListRules:
                    return new ControlResponse(true, Rules: GetRules(Required(request.Mount, "mount")));

                case ControlOps.AddRules:
                    return new ControlResponse(true, Rules: FindEngine(Required(request.Mount, "mount")).SetRules(
                        request.Rules ?? throw new SyncRequestException(ControlErrors.BadRequest, "rules is required."), append: true));

                case ControlOps.SetCleanupRules:
                case ControlOps.SetRules:
                    return new ControlResponse(
                        true, Rules: SetRules(Required(request.Mount, "mount"), request.Rules ?? throw new SyncRequestException(ControlErrors.BadRequest, "rules is required.")));

                case ControlOps.Reset:
                    return new ControlResponse(true,
                        Message: await ResetAsync(Required(request.Mount, "mount"), ct).ConfigureAwait(false));

                case ControlOps.Retry:
                    RetryFailed(Required(request.Mount, "mount"));
                    return new ControlResponse(true);

                case ControlOps.ConfirmDeletes:
                    {
                        var deleted = await ConfirmDeletesAsync(Required(request.Mount, "mount"), Required(request.Held, "held"), ct).ConfigureAwait(false);
                        return new ControlResponse(true, Message: string.Create(CultureInfo.InvariantCulture, $"Deleted {deleted} files and folders."));
                    }

                default:
                    return new ControlResponse(false, ControlErrors.BadRequest, $"Unknown operation '{request.Op}'.");
            }
        }
        catch (SyncRequestException ex)
        {
            return new ControlResponse(false, ex.Code, ex.Message);
        }
        catch (PendingUploadException ex)
        {
            return new ControlResponse(false, ControlErrors.PendingUpload, ex.Message);
        }
        catch (DriveApiException ex)
        {
            return new ControlResponse(false, ex.Code, ex.Message);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.LogError(ex, "A control request failed: {Op}.", request.Op);
            return new ControlResponse(false, ControlErrors.Internal, "The daemon could not complete the request; see its log.");
        }
    }

    private static string Required(string? value, string name) =>
        string.IsNullOrWhiteSpace(value) ? throw new SyncRequestException(ControlErrors.BadRequest, $"{name} is required.") : value;
}
