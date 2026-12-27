using System.Collections.Concurrent;
using Drive.Contracts;
using Drive.Sync.Engine;
using Drive.Sync.FileProvider.Catalog;
using Drive.Sync.FileProvider.Host;
using Drive.Sync.FileProvider.Native;
using Drive.Sync.Platform;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace Drive.Sync.FileProvider;

public sealed partial class FileProviderAdapter
{
    private const int DownloadBatch = 200;
    private const int DownloadsInFlight = 4;
    private const int MaxDownloadAttempts = 5;

    /// <summary>Tells the system, soon, that the catalog has changes it has not seen.</summary>
    private void NotifyChanged() => _changeSignal.Set();

    private async Task SignalLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await _changeSignal.WaitAsync(ct).ConfigureAwait(false);
                // A burst of changes (the first listing of a mount) becomes one signal.
                await Task.Delay(_options.SignalDelay, _time, ct).ConfigureAwait(false);
                try
                {
                    await _host.SignalWorkingSetAsync(_domain, ct).ConfigureAwait(false);
                }
                catch (HostUnavailableException ex)
                {
                    _log.LogWarning(ex, "Could not tell the system about changes in {Domain}; will try again.", _domain);
                    await Task.Delay(TimeSpan.FromSeconds(2), _time, ct).ConfigureAwait(false);
                    _changeSignal.Set();
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Stopping.
        }
    }

    /// <summary>Batches the engine's hydrations into download requests, so a project pull is a few calls.</summary>
    private async Task DownloadLoopAsync(CancellationToken ct)
    {
        using var inFlight = new SemaphoreSlim(DownloadsInFlight);
        var running = new List<Task>();
        try
        {
            var reader = _downloads.Reader;
            while (await reader.WaitToReadAsync(ct).ConfigureAwait(false))
            {
                var batch = await ReadBatchAsync(reader, DownloadBatch, TimeSpan.FromMilliseconds(40), ct).ConfigureAwait(false);
                if (batch.Count == 0)
                {
                    continue;
                }

                await inFlight.WaitAsync(ct).ConfigureAwait(false);
                running.RemoveAll(t => t.IsCompleted);
                running.Add(Task.Run(() => RequestDownloadsAsync(batch, inFlight, ct), CancellationToken.None));
            }
        }
        catch (OperationCanceledException)
        {
            // Stopping.
        }

        await Task.WhenAll(running).ConfigureAwait(false);
    }

    private async Task RequestDownloadsAsync(List<string> ids, SemaphoreSlim inFlight, CancellationToken ct)
    {
        try
        {
            IReadOnlyList<HostItemFailure> failures;
            using (BeginSystemOperation(ids))
            {
                failures = await _host.RequestDownloadAsync(_domain, ids, ct).ConfigureAwait(false);
            }

            foreach (var id in ids.Except(failures.Select(f => f.ItemId)))
            {
                _downloadAttempts.TryRemove(id, out _);
            }

            foreach (var failure in failures)
            {
                // Most often the system has not been told about the item yet; it will have been shortly.
                var attempt = _downloadAttempts.AddOrUpdate(failure.ItemId, 1, (_, n) => n + 1);
                if (attempt >= MaxDownloadAttempts)
                {
                    _downloadAttempts.TryRemove(failure.ItemId, out _);
                    _log.LogWarning("The system could not download {Item}: {Message}", failure.ItemId, failure.Message);
                    continue;
                }

                _ = RetryDownloadLaterAsync(failure.ItemId, attempt, ct);
            }
        }
        catch (HostUnavailableException ex)
        {
            // The staged copies expire on their own; the next open downloads through fetch.
            _log.LogWarning(ex, "Could not ask the system to download {Count} items.", ids.Count);
        }
        catch (OperationCanceledException)
        {
            // Stopping.
        }
        finally
        {
            inFlight.Release();
        }
    }

    private async Task RetryModifyLaterAsync(string id, int attempt, CancellationToken ct)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(3 * attempt), _time, ct).ConfigureAwait(false);
            if (_catalog.Get(id) is not null)
            {
                _requestModification.Writer.TryWrite(id);
            }
        }
        catch (OperationCanceledException)
        {
            // Stopping.
        }
    }

    private async Task RetryDownloadLaterAsync(string id, int attempt, CancellationToken ct)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(3 * attempt), _time, ct).ConfigureAwait(false);
            if (_catalog.Get(id) is { } row && row.StagedKind == StagedKind.Hydrated && StagedIsLive(row))
            {
                _downloads.Writer.TryWrite(id);
            }
        }
        catch (OperationCanceledException)
        {
            // Stopping.
        }
    }

    /// <summary>Takes what is queued, waiting a moment for a burst to finish so it travels as one request.</summary>
    private static async Task<List<string>> ReadBatchAsync(
        System.Threading.Channels.ChannelReader<string> reader, int max, TimeSpan linger, CancellationToken ct)
    {
        var batch = new List<string>();
        var until = DateTime.UtcNow + linger;
        while (batch.Count < max)
        {
            if (reader.TryRead(out var id))
            {
                if (!batch.Contains(id))
                {
                    batch.Add(id);
                }

                continue;
            }

            if (DateTime.UtcNow >= until)
            {
                break;
            }

            await Task.Delay(5, ct).ConfigureAwait(false);
        }

        return batch;
    }

    private async Task ModifyRequestLoopAsync(CancellationToken ct)
    {
        try
        {
            var reader = _requestModification.Reader;
            while (await reader.WaitToReadAsync(ct).ConfigureAwait(false))
            {
                var batch = await ReadBatchAsync(reader, DownloadBatch, TimeSpan.FromMilliseconds(100), ct).ConfigureAwait(false);
                if (batch.Count == 0)
                {
                    continue;
                }

                try
                {
                    var failures = await _host.RequestModificationAsync(_domain, batch, ct).ConfigureAwait(false);
                    foreach (var done in batch.Except(failures.Select(f => f.ItemId), StringComparer.Ordinal))
                    {
                        _modifyAttempts.TryRemove(done, out _);
                    }

                    foreach (var failure in failures)
                    {
                        // The poll finds the edit again on its next pass; asking again soon gets it reported sooner.
                        var attempt = _modifyAttempts.AddOrUpdate(failure.ItemId, 1, (_, n) => n + 1);
                        _log.LogWarning("The system could not be asked to report {Item}: {Message}", failure.ItemId, failure.Message);
                        if (attempt <= 5)
                        {
                            _ = RetryModifyLaterAsync(failure.ItemId, attempt, ct);
                        }
                        else
                        {
                            _modifyAttempts.TryRemove(failure.ItemId, out _);
                        }
                    }
                }
                catch (HostUnavailableException ex)
                {
                    _log.LogWarning(ex, "Could not ask the system to report {Count} edited files.", batch.Count);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Stopping.
        }
    }

    private static readonly TimeSpan ExtensionRetryWindow = TimeSpan.FromMinutes(5);
    private readonly object _extensionRecoveryGate = new();
    private readonly Dictionary<ExtensionWriteKey, ExtensionDiskFailure> _extensionDiskFailures = [];
    private long _extensionFailureGeneration;
    private Exception? _extensionDiskError;

    private readonly record struct ExtensionWriteKey(string Operation, string? Item, string? Parent, string? Name, bool HasContents);
    private sealed class ExtensionDiskFailure(long generation)
    {
        public long Generation { get; } = generation;
        public long? ExpiresAt { get; set; }
    }

    // Only the poll loop changes the wakeup schedule. Request handling updates the pending writes under the gate.
    private sealed class ExtensionWakeup
    {
        public bool Reported { get; set; }
        public bool Warned { get; set; }
        public bool CanWrite { get; set; }
        public long NotBefore { get; set; }
        public long SignaledGeneration { get; set; }
        public int DelaySeconds { get; set; } = 1;

        public void Reset()
        {
            Reported = Warned = CanWrite = false;
            NotBefore = SignaledGeneration = 0;
            DelaySeconds = 1;
        }
    }

    private ExtensionDiskFailure? GetExtensionDiskFailure(ExtensionWriteKey key)
    {
        lock (_extensionRecoveryGate)
        {
            return _extensionDiskFailures.GetValueOrDefault(key);
        }
    }

    private void NoteExtensionDiskFailure(ExtensionWriteKey key, Exception error)
    {
        lock (_extensionRecoveryGate)
        {
            _extensionDiskFailures[key] = new ExtensionDiskFailure(++_extensionFailureGeneration);
            _extensionDiskError = error;
        }
    }

    private void FinishExtensionDiskFailure(ExtensionWriteKey key, ExtensionDiskFailure failure)
    {
        lock (_extensionRecoveryGate)
        {
            if (ReferenceEquals(_extensionDiskFailures.GetValueOrDefault(key), failure))
            {
                _extensionDiskFailures.Remove(key);
            }
        }
    }

    private async Task RecoverExtensionWritesAsync(ILocalEventSink sink, ExtensionWakeup wakeup, CancellationToken ct)
    {
        const string operation = "file provider extension writes";
        Exception? failure;
        long generation;
        var now = NowMs;
        lock (_extensionRecoveryGate)
        {
            // macOS can abandon a request. Keep pressure only while a delivery is still recent.
            foreach (var expired in _extensionDiskFailures.Where(f => f.Value.ExpiresAt <= now).Select(f => f.Key).ToArray())
            {
                _extensionDiskFailures.Remove(expired);
            }

            if (_extensionDiskFailures.Count == 0)
            {
                _extensionDiskError = null;
            }

            failure = _extensionDiskError;
            generation = _extensionFailureGeneration;
        }

        if (failure is null)
        {
            if (wakeup.Reported)
            {
                wakeup.Reset();
                sink.ReportDiskPressure(operation, null);
            }

            return;
        }

        if (!wakeup.Reported)
        {
            wakeup.Reported = true;
            sink.ReportDiskPressure(operation, failure);
        }

        if (generation == wakeup.SignaledGeneration || now < wakeup.NotBefore)
        {
            return;
        }

        wakeup.NotBefore = now + wakeup.DelaySeconds * 1000L;
        wakeup.DelaySeconds = Math.Min(wakeup.DelaySeconds * 2, 30);
        try
        {
            if (!wakeup.CanWrite)
            {
                // This only gates signaling macOS. The original write stays pending until it is replayed.
                _catalog.NextSeq();
                wakeup.CanWrite = true;
            }

            await _host.ResolveErrorsAsync(_domain, ct).ConfigureAwait(false);
            wakeup.SignaledGeneration = generation;
            var expiresAt = NowMs + (long)ExtensionRetryWindow.TotalMilliseconds;
            lock (_extensionRecoveryGate)
            {
                // Never expire a request until macOS has been told it can try again.
                foreach (var pending in _extensionDiskFailures.Values)
                {
                    if (pending.Generation <= generation)
                    {
                        pending.ExpiresAt ??= expiresAt;
                    }
                }
            }


            wakeup.Warned = false;
        }
        catch (Exception ex) when (ex is SqliteException or HostUnavailableException || DiskPressure.IsFull(ex))
        {
            // Full already has a mount warning. Log other failures once until a signal succeeds.
            if (!DiskPressure.IsFull(ex) && !wakeup.Warned)
            {
                wakeup.Warned = true;
                _log.LogWarning(ex, "Could not wake the system to retry writes for {Domain}.", _domain);
            }
        }
    }

    /// <summary>
    /// Looks at every tracked file's size and modification time. Reading them is cheap and always current, so an
    /// edit is found within one pass however late (or never) the file system event for it arrives.
    /// </summary>
    private async Task PollLoopAsync(ILocalEventSink sink, CancellationToken ct)
    {
        const string operation = "file provider scan";
        var diskFull = false;
        var extensionWakeup = new ExtensionWakeup();
        try
        {
            while (!ct.IsCancellationRequested)
            {
                // A big tree is polled less often so the pass stays a small, steady cost.
                var floor = _options.PollInterval.TotalSeconds;
                var seconds = Math.Min(Math.Max(_tracked.Count / 5000.0, floor), Math.Max(10, floor));
                await Task.Delay(TimeSpan.FromSeconds(seconds), _time, ct).ConfigureAwait(false);
                await RecoverExtensionWritesAsync(sink, extensionWakeup, ct).ConfigureAwait(false);
                try
                {
                    await PollOnceAsync(sink, ct).ConfigureAwait(false);
                    if (diskFull)
                    {
                        diskFull = false;
                        sink.ReportDiskPressure(operation, null);
                    }
                }
                catch (Exception ex) when (DiskPressure.IsFull(ex))
                {
                    if (!diskFull)
                    {
                        diskFull = true;
                        sink.ReportDiskPressure(operation, ex);
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Stopping.
        }
    }

    internal async Task PollOnceAsync(ILocalEventSink sink, CancellationToken ct)
    {
        if (_domainPath is null)
        {
            return;
        }

        var domainPath = _domainPath;
        await PollEditsAsync(domainPath, sink, ct).ConfigureAwait(false);
        await FindNewItemsAsync(domainPath, sink, ct).ConfigureAwait(false);
        await ForgetVanishedAsync(domainPath, sink, ct).ConfigureAwait(false);
    }

    private async Task PollEditsAsync(string domainPath, ILocalEventSink sink, CancellationToken ct)
    {
        foreach (var (waiting, until) in _awaitingTrack)
        {
            if (_fs.Stat(LocalFile(domainPath, waiting)) is { IsDirectory: false, IsDataless: false } here)
            {
                // The first look at a file the system just placed is also the check that it is what the engine gave it.
                _awaitingTrack.TryRemove(waiting, out _);
                _tracked[waiting] = (here.Size, here.ModifiedTicks);
                await CheckAgainstEngineAsync(waiting, sink, ct).ConfigureAwait(false);
            }
            else if (until <= NowMs)
            {
                _awaitingTrack.TryRemove(waiting, out _);
            }
        }


        foreach (var (path, last) in _tracked)
        {
            ct.ThrowIfCancellationRequested();
            if (sink.IsIgnored(path) || _fs.Stat(LocalFile(domainPath, path)) is not { IsDirectory: false, IsDataless: false } info)
            {
                _tracked.TryRemove(path, out _);
                continue;
            }

            if (info.Size == last.Size && info.ModifiedTicks == last.Ticks)
            {
                continue;
            }

            _tracked[path] = (info.Size, info.ModifiedTicks);
            await CheckAgainstEngineAsync(path, sink, ct).ConfigureAwait(false);
        }
    }

    private async Task CheckAgainstEngineAsync(string path, ILocalEventSink sink, CancellationToken ct)
    {
        if (sink.IsIgnored(path))
        {
            return;
        }

        try
        {
            await OnWatchedPathAsync(path, ct).ConfigureAwait(false);
        }
        catch (LocalContentUnreadableException ex) when (!DiskPressure.IsFull(ex))
        {
            // The system is refusing this folder for now. Nothing is known about the file, so it is not reported as edited;
            // it is looked at again on the next polls for as long as the refusal lasts.
            NoteUnreadable(path, ex);
            _tracked.TryRemove(path, out _);
            TrackSoon(path);
        }
        catch (Exception ex) when (DiskPressure.IsFull(ex))
        {
            _tracked.TryRemove(path, out _);
            TrackSoon(path);
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.LogWarning(ex, "Could not look at {Path} after a change.", path);
        }
    }

    /// <summary>
    /// The system learns of a new file in its folder when its own scan gets round to it, which has been minutes. A
    /// folder whose modification time changed is read here, and what is in it but unknown is registered once it has
    /// stopped changing (an editor's temporary file is gone before that). The system's own report of the file, when it
    /// comes, adopts the registered item instead of creating a second one.
    /// </summary>
    private async Task FindNewItemsAsync(string domainPath, ILocalEventSink sink, CancellationToken ct)
    {
        var folders = _catalog.Folders();
        var byId = folders.ToDictionary(f => f.Id, StringComparer.Ordinal);
        foreach (var folder in folders)
        {
            ct.ThrowIfCancellationRequested();
            var folderPath = PathFrom(byId, folder);
            if (folderPath is null || (folderPath.Length > 0 && sink.IsIgnored(folderPath)))
            {
                continue;
            }

            var full = LocalFile(domainPath, folderPath);
            if (_fs.Stat(full) is not { IsDirectory: true, IsDataless: false } info)
            {
                _scannedFolders.TryRemove(folderPath, out _);
                continue;
            }

            if (_scannedFolders.TryGetValue(folderPath, out var scanned) && scanned == info.ModifiedTicks)
            {
                continue;
            }

            var settled = true;
            foreach (var listed in EnumerateNames(full))
            {
                // The folder lists a name in whatever form it was made in; the catalog and the engine know it composed, and
                // the file system resolves either spelling to the same file.
                var entry = NameForms.Composed(listed);
                if (_catalog.FindChild(folder.Id, entry) is not null)
                {
                    continue;
                }

                var childPath = folderPath.Length == 0 ? entry : folderPath + "/" + entry;
                if (sink.IsIgnored(childPath) || _fs.Stat(LocalFile(domainPath, childPath)) is not { IsDataless: false } found)
                {
                    continue;
                }

                if (!HasSettled(childPath, found))
                {
                    settled = false;
                    continue;
                }

                try
                {
                    await RegisterFoundAsync(domainPath, folder, entry, childPath, found, sink, ct).ConfigureAwait(false);
                }
                catch (LocalContentUnreadableException ex) when (!DiskPressure.IsFull(ex))
                {
                    // Not registered: a file that cannot be read cannot be told from a new one. The folder is read again.
                    NoteUnreadable(childPath, ex);
                    settled = false;
                }
                catch (SqliteException ex) when (!DiskPressure.IsFull(ex))
                {
                    _log.LogWarning(ex, "Could not register {Path} during a folder scan; the scan will retry it.", childPath);
                    settled = false;
                }
            }

            if (settled)
            {
                _scannedFolders[folderPath] = info.ModifiedTicks;
            }
        }
    }

    /// <summary>The path of a folder from rows already in memory, so a pass over thousands of folders is not thousands of queries.</summary>
    private static string? PathFrom(Dictionary<string, ItemRow> byId, ItemRow folder)
    {
        var names = new List<string>();
        var current = folder;
        for (var depth = 0; depth < 1024; depth++)
        {
            if (current.Id == ItemCatalog.RootId)
            {
                names.Reverse();
                return string.Join('/', names);
            }

            names.Add(current.Name);
            if (!byId.TryGetValue(current.Parent, out var parent))
            {
                return null;
            }

            current = parent;
        }

        return null;
    }

    private IEnumerable<string> EnumerateNames(string folder)
    {
        try
        {
            return [.. Directory.EnumerateFileSystemEntries(folder).Select(Path.GetFileName).OfType<string>()];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.LogWarning(ex, "Could not read the folder {Folder}.", folder);
            return [];
        }
    }

    /// <summary>True once a path has had the same size and modification time on two looks at least <see cref="FileProviderOptions.CreateSettle"/> apart.</summary>
    private bool HasSettled(string path, DomainFileInfo info)
    {
        var now = NowMs;
        if (_candidates.TryGetValue(path, out var seen) && seen.Size == info.Size && seen.Ticks == info.ModifiedTicks)
        {
            return now - seen.FirstSeenMs >= (long)_options.CreateSettle.TotalMilliseconds;
        }

        _candidates[path] = (info.Size, info.ModifiedTicks, now);
        return false;
    }

    private async Task RegisterFoundAsync(
        string domainPath, ItemRow parent, string name, string path, DomainFileInfo info, ILocalEventSink sink, CancellationToken ct)
    {
        var seq = _catalog.NextSeq();
        var row = new ItemRow
        {
            Id = NewWatcherId(),
            Parent = parent.Id,
            Name = name,
            IsDirectory = info.IsDirectory,
            Size = info.IsDirectory ? 0 : info.Size,
            ContentVersion = "s0",
            MetaVersion = seq,
            Mtime = (info.ModifiedTicks / (double)TimeSpan.TicksPerSecond),
            ChangeSeq = 0,
        };

        if (!info.IsDirectory)
        {
            var hash = await HashFileAsync(LocalFile(domainPath, path), ct).ConfigureAwait(false);
            row = row with
            {
                ContentVersion = ContentVersionOfHash(hash),
                CurrentHash = hash,
                HashedSize = info.Size,
                HashedTicks = info.ModifiedTicks,
            };
        }

        try
        {
            _catalog.Save(row);
        }
        catch (SqliteException ex) when (ItemCatalog.IsDuplicateName(ex))
        {
            // The system reported the same item between the look and the insert; its report wins.
            _candidates.TryRemove(path, out _);
            return;
        }

        _candidates.TryRemove(path, out _);
        if (!info.IsDirectory)
        {
            _tracked[path] = (info.Size, info.ModifiedTicks);
        }

        _log.LogDebug("Found {Path} in the folder before the system reported it.", path);
        await sink.ReportAsync(new LocalEvent(LocalEventKind.Created, path), ct).ConfigureAwait(false);
    }

    /// <summary>
    /// An item the daemon registered from the folder, that the system never reported and that is no longer there,
    /// was a file that came and went (an editor's temporary file). The system never knew it, so nothing is told to
    /// it; the engine is told the path is gone.
    /// </summary>
    private async Task ForgetVanishedAsync(string domainPath, ILocalEventSink sink, CancellationToken ct)
    {
        // Two failed looks at a file are taken for a deletion, which they are not when the folder they sit in is itself out of reach.
        if (_fs.Stat(domainPath) is not { IsDirectory: true })
        {
            _vanished.Clear();
            return;
        }

        foreach (var row in _catalog.Unconfirmed(WatcherIdPrefix))
        {
            var path = _catalog.PathOf(row.Id);
            if (path is null)
            {
                continue;
            }

            if (_fs.Stat(LocalFile(domainPath, path)) is not null)
            {
                _vanished.TryRemove(row.Id, out _);
                continue;
            }

            if (_vanished.AddOrUpdate(row.Id, 1, (_, n) => n + 1) < 2)
            {
                continue;
            }

            foreach (var removed in _catalog.RemoveSubtree(row.Id, tombstone: false))
            {
                DeleteStaged(removed);
            }

            _vanished.TryRemove(row.Id, out _);
            _tracked.TryRemove(path, out _);
            await sink.ReportAsync(new LocalEvent(LocalEventKind.Deleted, path), ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The folder holds a file for an item whose newest bytes were handed over by the system and are waiting for upload.
    /// Equal bytes mean the folder caught up. Different bytes saved after the delivered ones are a newer save and replace
    /// them; different bytes older than the delivery are what the delivery already superseded and are ignored.
    /// </summary>
    private async Task CheckAgainstPendingAsync(ItemRow row, string full, DomainFileInfo info, string path, CancellationToken ct)
    {
        var epoch = SystemEpochOf(row.Id);
        var diskHash = await HashFileAsync(full, ct).ConfigureAwait(false);
        if (!StillAsSeen(new Source(full, info.Size, info.ModifiedTicks)))
        {
            // Read while the file was changing under the read: not a save, and the next pass looks at it again.
            _tracked.TryRemove(path, out _);
            TrackSoon(path);
            return;
        }

        // Tests use this to let a save land between what the poll read and what it changes.
        AfterPendingRead?.Invoke(diskHash);
        if (string.Equals(diskHash, row.CurrentHash, StringComparison.Ordinal))
        {
            PublishObservation(row, epoch, r => r with { HashedSize = info.Size, HashedTicks = info.ModifiedTicks });
            return;
        }

        if ((info.ModifiedTicks / (double)TimeSpan.TicksPerSecond) <= row.Mtime + 0.002)
        {
            return;
        }

        // A save the system delivered after the row was read replaced the staged copy this look is about; it is that
        // delivery's to upload, and the next poll compares the folder against it.
        ItemRow? replaced = null;
        if (!PublishObservation(row, epoch, r => replaced = r with
            {
                CurrentHash = diskHash,
                Size = info.Size,
                HashedSize = info.Size,
                HashedTicks = info.ModifiedTicks,
                StagedPath = null,
                StagedKind = StagedKind.None,
            }))
        {
            _tracked.TryRemove(path, out _);
            TrackSoon(path);
            return;
        }

        if (replaced is null)
        {
            return;
        }

        if (row.StagedPath is { } old)
        {
            TryDelete(old);
        }

        var sink = await _sinkReady.Task.ConfigureAwait(false);
        _log.LogDebug("A newer save of {Path} is in the folder.", path);
        await sink.ReportAsync(new LocalEvent(LocalEventKind.Modified, path), ct).ConfigureAwait(false);
        if (_options.RequestModificationAfterWatch)
        {
            _requestModification.Writer.TryWrite(row.Id);
        }
    }

    /// <summary>
    /// Files with changes that were never uploaded, found by looking at the folder now instead of waiting for the poll:
    /// files the daemon has not registered yet, and files whose content differs from what the server has.
    /// </summary>
    public async Task<IReadOnlyList<string>> FindUnsyncedAsync(CancellationToken cancellationToken)
    {
        if (_domainPath is null || !_sinkReady.Task.IsCompletedSuccessfully)
        {
            return [];
        }

        await PollNowAsync().ConfigureAwait(false);
        var unsynced = new List<string>();
        string? after = null;
        while (true)
        {
            var page = _catalog.AllItems(after, 500);
            foreach (var row in page.Where(r => !r.IsDirectory))
            {
                if (_catalog.PathOf(row.Id) is not { } path || SourceOf(row, path) is not { } source)
                {
                    continue;
                }

                var hash = await CurrentHashAsync(row, source, cancellationToken).ConfigureAwait(false);
                if (row.CleanHash is null || !string.Equals(hash, row.CleanHash, StringComparison.Ordinal))
                {
                    unsynced.Add(path);
                }
            }

            if (page.Count < 500)
            {
                break;
            }

            after = page[^1].Id;
        }

        unsynced.Sort(StringComparer.Ordinal);
        return unsynced;
    }

    /// <summary>Runs one polling pass now instead of waiting for the loop.</summary>
    internal async Task PollNowAsync() => await PollOnceAsync(await _sinkReady.Task.ConfigureAwait(false), CancellationToken.None).ConfigureAwait(false);

    /// <summary>Drops staged copies nobody came for, and leftovers of an earlier run.</summary>
    private async Task SweepLoopAsync(CancellationToken ct)
    {
        const string operation = "file provider staged cleanup";
        var diskFull = false;
        try
        {
            var sink = await _sinkReady.Task.WaitAsync(ct).ConfigureAwait(false);
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(30), _time, ct).ConfigureAwait(false);
                try
                {
                    SweepStaged();
                    if (diskFull)
                    {
                        diskFull = false;
                        sink.ReportDiskPressure(operation, null);
                    }
                }
                catch (Exception ex) when (DiskPressure.IsFull(ex))
                {
                    if (!diskFull)
                    {
                        diskFull = true;
                        sink.ReportDiskPressure(operation, ex);
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Stopping.
        }
    }

    internal void SweepStaged(Action? afterSnapshot = null)
    {
        var referenced = new HashSet<string>(StringComparer.Ordinal);
        var snapshot = _catalog.Staged();

        // Tests use this to let a save land between what the sweep read and what it clears.
        afterSnapshot?.Invoke();
        foreach (var row in snapshot)
        {
            if (row.StagedPath is not { } staged)
            {
                continue;
            }

            if (row.StagedKind == StagedKind.Hydrated && row.StagedUntilMs <= NowMs)
            {
                // The row was read a moment ago. A save can have installed a newer staged generation since, and that one
                // is not this sweep's to clear, so the row is only changed (and the old file only removed) if it still
                // holds exactly what was seen.
                var cleared = false;
                _catalog.Update(row.Id, r =>
                {
                    if (r.StagedKind != StagedKind.Hydrated || !string.Equals(r.StagedPath, staged, StringComparison.Ordinal) || r.StagedUntilMs > NowMs)
                    {
                        return r;
                    }

                    cleared = true;
                    return r with { StagedPath = null, StagedKind = StagedKind.None, StagedUntilMs = 0 };
                });
                if (cleared)
                {
                    TryDelete(staged);
                }
                else if (_catalog.Get(row.Id) is { StagedPath: { } current })
                {
                    referenced.Add(current);
                }
            }
            else
            {
                referenced.Add(staged);
            }
        }

        foreach (var file in Directory.EnumerateFiles(_stagingDirectory))
        {
            if (!referenced.Contains(file) && DateTime.UtcNow - File.GetLastWriteTimeUtc(file) > TimeSpan.FromMinutes(10))
            {
                TryDelete(file);
            }
        }
    }

    /// <summary>Allows tests to limit or fault the adapter's own catalog connection.</summary>
    internal ItemCatalog CatalogForTest => _catalog;

    /// <summary>Test seam: runs after a watched path's busy check and before the file is looked at.</summary>
    internal Func<string, Task>? BeforeWatchedLook { get; set; }

    /// <summary>
    /// A path in the domain folder changed. When the content of a file the system holds differs from what the
    /// engine last saw, tell the engine now instead of waiting for the system to report the edit.
    /// </summary>
    internal async Task OnWatchedPathAsync(string path, CancellationToken ct)
    {
        var row = _catalog.FindByPath(path);
        if (row is null)
        {
            // Something new showed up; the next pass reads its folder instead of waiting for the folder's change time.
            var slash = path.LastIndexOf('/');
            _scannedFolders.TryRemove(slash < 0 ? string.Empty : path[..slash], out _);
            return;
        }

        if (row.IsDirectory || _domainPath is null || !_sinkReady.Task.IsCompletedSuccessfully)
        {
            return;
        }

        // The system is taking or placing this file's bytes for us; it is looked at again when it has finished.
        if (IsSystemBusy(row.Id))
        {
            return;
        }

        // Tests use this to let the system start work on the file just after the check above.
        if (BeforeWatchedLook is { } beforeLook)
        {
            await beforeLook(row.Id).ConfigureAwait(false);
        }

        var full = LocalFile(_domainPath, path);
        if (_fs.Stat(full) is not { IsDirectory: false, IsDataless: false } info)
        {
            return;
        }

        if (row.StagedKind == StagedKind.Pending)
        {
            await CheckAgainstPendingAsync(row, full, info, path, ct).ConfigureAwait(false);
            return;
        }

        var before = row.CurrentHash;
        var seen = new Source(full, info.Size, info.ModifiedTicks);
        var (hash, counts) = await ObserveHashAsync(row, seen, ct).ConfigureAwait(false);

        // A look that was set aside recorded nothing, so the next one still finds the difference and reports it; it is
        // made from the file's next sighting, whether or not its size and time move again.
        if (!counts)
        {
            _tracked.TryRemove(path, out _);
            TrackSoon(path);
            return;
        }

        if (string.Equals(hash, before, StringComparison.Ordinal)
            || (before is null && string.Equals(hash, row.CleanHash, StringComparison.Ordinal)))
        {
            return;
        }

        var sink = await _sinkReady.Task.ConfigureAwait(false);
        _log.LogDebug("Edit seen in the folder at {Path}.", path);
        await sink.ReportAsync(new LocalEvent(LocalEventKind.Modified, path), ct).ConfigureAwait(false);
        if (_options.RequestModificationAfterWatch)
        {
            _requestModification.Writer.TryWrite(row.Id);
        }
    }
}
