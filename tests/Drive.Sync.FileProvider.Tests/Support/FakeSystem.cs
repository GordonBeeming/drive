using Drive.Sync.FileProvider.Host;
using Drive.Sync.FileProvider.Native;
using Drive.Sync.FileProvider.Wire;

namespace Drive.Sync.FileProvider.Tests.Support;

/// <summary>
/// Stands in for macOS: it owns a domain folder, marks files dataless to be placeholders, downloads and evicts when the
/// daemon's helper would be asked to, and keeps the folder in step with the extension's change feed the way
/// fileproviderd does. Every call is recorded so tests can assert on what the daemon asked for.
/// </summary>
internal sealed class FakeSystem : IHostBridge, IDomainFileSystem
{
    private readonly HashSet<string> _dataless = new(StringComparer.Ordinal);
    // Read and written by the test, by downloads and evictions the daemon asks for in the background, and by the
    // folder's catch-up with the extension, all at once.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _pathOfId = new(StringComparer.Ordinal) { [WireIds.Root] = string.Empty };
    private int _signals;
    private int _resolvedErrors;
    private int _addDomainAttempts;
    private int _removeDomainAttempts;
    private int _addDomainFailuresRemaining;
    private readonly object _gate = new();
    private readonly string _stagingDirectory;
    private string _anchor = string.Empty;

    public FakeSystem(string root)
    {
        DomainPath = Path.Combine(root, "domain");
        SocketDirectory = Path.Combine(root, "g");
        Directory.CreateDirectory(SocketDirectory);
        _stagingDirectory = Path.Combine(root, "sys");
        Directory.CreateDirectory(_stagingDirectory);
    }

    public string DomainPath { get; }

    public string SocketDirectory { get; }

    public string SocketPath => Path.Combine(SocketDirectory, "d.sock");

    public List<string> Downloads { get; } = [];

    public List<string> DomainsAdded { get; } = [];

    public List<string> DomainsRemoved { get; } = [];

    public List<string> DisplayNames { get; } = [];

    public int RemoveDomainAttempts => Volatile.Read(ref _removeDomainAttempts);

    public int AddDomainAttempts => Volatile.Read(ref _addDomainAttempts);

    public int AddDomainFailuresRemaining
    {
        get => Volatile.Read(ref _addDomainFailuresRemaining);
        set => Volatile.Write(ref _addDomainFailuresRemaining, value);
    }

    public Exception? RemoveDomainFailure { get; set; }

    public bool HangOnAddDomain { get; set; }

    public bool HangOnRemoveDomain { get; set; }

    public List<string> Evictions { get; } = [];

    /// <summary>A copy of <see cref="Evictions"/> taken under the lock evictions are recorded under.</summary>
    public IReadOnlyList<string> EvictionsSnapshot()
    {
        lock (_gate)
        {
            return [.. Evictions];
        }
    }

    public int Signals => Volatile.Read(ref _signals);

    public int ResolvedErrors => Volatile.Read(ref _resolvedErrors);

    public List<string> ModificationRequests { get; } = [];

    public ExtensionClient? Extension { get; set; }

    public Func<string, string?>? EvictFailure { get; set; }

    /// <summary>
    /// When set, the eviction of that one item empties the file first and marks it dataless only after the hook has run,
    /// so a test can look at the folder in between. Keyed by item so another test's leftover eviction on the shared
    /// mount cannot use it up.
    /// </summary>
    public (string ItemId, Func<Task> Run)? BetweenEvictSteps { get; set; }

    /// <summary>Where the system says it kept unsynced changes when a domain is removed; null when there were none.</summary>
    public string? PreservedPath { get; set; }

    /// <summary>
    /// Runs while the system is taking the named item's bytes, where a save the system delivers can interleave. Keyed by
    /// item for the same reason as <see cref="BetweenEvictSteps"/>.
    /// </summary>
    public (string ItemId, Func<Task> Run)? DuringEvict { get; set; }

    /// <summary>Whether a download request is carried out. A test that wants hydrated content to stay staged turns it off.</summary>
    public bool AutoDownload { get; set; } = true;

    /// <summary>How many of the next downloaded items fail, as the system's do for an item it has not heard of yet.</summary>
    public int FailNextDownloads { get; set; }

    public string RelativePath(string id) => _pathOfId[id];

    /// <summary>
    /// The path of an item. The system knows every item it ever created or was told about, so an item it has not
    /// listed yet is asked of the extension, parent by parent.
    /// </summary>
    public async Task<string> PathOfAsync(string id)
    {
        if (_pathOfId.TryGetValue(id, out var known))
        {
            return known;
        }

        var client = Extension ?? throw new InvalidOperationException("No extension client.");
        var item = (await client.StatAsync(id)).Item ?? throw new InvalidDataException($"No item {id}.");
        var parent = await PathOfAsync(item.Parent);
        var path = parent.Length == 0 ? item.Name : parent + "/" + item.Name;
        _pathOfId[id] = path;
        return path;
    }

    public string IdOfPath(string path) => _pathOfId.First(p => p.Value == path).Key;

    public bool IsDataless(string path)
    {
        lock (_gate)
        {
            return _dataless.Contains(path);
        }
    }

    public void MarkDataless(string path)
    {
        lock (_gate)
        {
            _dataless.Add(path);
        }
    }

    public string FullPath(string path) => Path.Combine(DomainPath, path.Replace('/', Path.DirectorySeparatorChar));

    // ---- IHostBridge ----

    public async Task<string> AddDomainAsync(string domain, string displayName, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _addDomainAttempts);
        if (ConsumeAddDomainFailure())
        {
            throw new HostTransportException("The fake helper failed to add the domain.");
        }

        if (HangOnAddDomain)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        }

        DomainsAdded.Add(domain);
        DisplayNames.Add(displayName);
        Directory.CreateDirectory(DomainPath);
        return DomainPath;
    }

    public async Task<string?> RemoveDomainAsync(string domain, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _removeDomainAttempts);
        if (RemoveDomainFailure is { } failure)
        {
            throw failure;
        }

        if (HangOnRemoveDomain)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        }

        DomainsRemoved.Add(domain);
        return PreservedPath;
    }

    private bool ConsumeAddDomainFailure()
    {
        while (true)
        {
            var remaining = Volatile.Read(ref _addDomainFailuresRemaining);
            if (remaining <= 0)
            {
                return false;
            }

            if (Interlocked.CompareExchange(ref _addDomainFailuresRemaining, remaining - 1, remaining) == remaining)
            {
                return true;
            }
        }
    }

    public Task<string?> GetDomainPathAsync(string domain, CancellationToken cancellationToken) =>
        Task.FromResult<string?>(Directory.Exists(DomainPath) ? DomainPath : null);

    public async Task<IReadOnlyList<HostItemFailure>> RequestDownloadAsync(
        string domain, IReadOnlyList<string> itemIds, CancellationToken cancellationToken)
    {
        var failures = new List<HostItemFailure>();
        foreach (var id in itemIds)
        {
            lock (_gate)
            {
                Downloads.Add(id);
            }

            if (!AutoDownload)
            {
                continue;
            }

            bool fail;
            lock (_gate)
            {
                fail = FailNextDownloads > 0;
                if (fail)
                {
                    FailNextDownloads--;
                }
            }

            if (fail)
            {
                failures.Add(new HostItemFailure(id, "no answer from the system after 30 s"));
                continue;
            }

            try
            {
                await DownloadAsync(id);
            }
            catch (Exception ex) when (ex is IOException or Xunit.Sdk.XunitException)
            {
                failures.Add(new HostItemFailure(id, ex.Message));
            }
        }

        return failures;
    }

    /// <summary>What the system does when something opens a placeholder: ask the extension for the content.</summary>
    public async Task DownloadAsync(string id)
    {
        var client = Extension ?? throw new InvalidOperationException("No extension client.");
        var (reply, payload) = await client.SendAsync(new WireRequest { Op = WireOps.Fetch, Item = id });
        if (!reply.Ok)
        {
            throw new IOException($"{reply.Error?.Code}: {reply.Error?.Message}");
        }

        var path = await PathOfAsync(id);

        // The system materialises an item in one step: nothing looking at the folder ever sees it half written, or
        // with its old bytes cut short. The bytes are written outside the domain, where the daemon does not look, and
        // moved in together with the change of mark.
        var staged = Path.Combine(_stagingDirectory, Guid.NewGuid().ToString("N"));
        await File.WriteAllBytesAsync(staged, payload);
        lock (_gate)
        {
            File.Move(staged, FullPath(path), overwrite: true);
            _dataless.Remove(path);
        }
    }

    public async Task<IReadOnlyList<HostItemFailure>> EvictAsync(
        string domain, IReadOnlyList<string> itemIds, CancellationToken cancellationToken)
    {
        var failures = new List<HostItemFailure>();
        foreach (var id in itemIds)
        {
            lock (_gate)
            {
                Evictions.Add(id);
            }

            if (EvictFailure?.Invoke(id) is { } failure)
            {
                failures.Add(new HostItemFailure(id, failure));
                continue;
            }

            if (DuringEvict is { } during && during.ItemId == id)
            {
                await during.Run();
            }

            var path = await PathOfAsync(id);

            if (BetweenEvictSteps is { } between && between.ItemId == id)
            {
                // A system that does not take the bytes in one step, as seen through ordinary file calls: the file is
                // empty and still marked as holding content while the hook runs.
                lock (_gate)
                {
                    File.WriteAllBytes(FullPath(path), []);
                }

                await between.Run();
                lock (_gate)
                {
                    _dataless.Add(path);
                }

                continue;
            }

            // Taking the bytes is one step too: the item is dataless from the moment its content starts to go, never an
            // empty file that reads as the user's edit.
            lock (_gate)
            {
                _dataless.Add(path);
                File.WriteAllBytes(FullPath(path), []);
            }
        }

        return failures;
    }

    public Task SignalWorkingSetAsync(string domain, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _signals);
        return Task.CompletedTask;
    }

    public Action? BeforeResolveErrors { get; set; }

    public Task ResolveErrorsAsync(string domain, CancellationToken cancellationToken)
    {
        BeforeResolveErrors?.Invoke();
        Interlocked.Increment(ref _resolvedErrors);
        return Task.CompletedTask;
    }

    /// <summary>Items a modification request fails for, once each; the failure is reported and then cleared.</summary>
    public HashSet<string> FailModificationFor { get; } = [];

    public Task<IReadOnlyList<HostItemFailure>> RequestModificationAsync(string domain, IReadOnlyList<string> itemIds, CancellationToken cancellationToken)
    {
        var failures = new List<HostItemFailure>();
        lock (_gate)
        {
            ModificationRequests.AddRange(itemIds);
            foreach (var id in itemIds)
            {
                if (FailModificationFor.Remove(id))
                {
                    failures.Add(new HostItemFailure(id, "The system could not be asked."));
                }
            }
        }

        return Task.FromResult<IReadOnlyList<HostItemFailure>>(failures);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    // ---- the system's own folder, kept in step with the extension ----

    /// <summary>Shows what the extension reports: placeholders for new items, removal of deleted ones, renames.</summary>
    public async Task ApplyChangesAsync()
    {
        var client = Extension ?? throw new InvalidOperationException("No extension client.");
        if (_anchor.Length == 0)
        {
            // The anchor comes first so anything that changes during the listing is reported again rather than missed.
            var start = await client.AnchorAsync();
            await ListAllAsync(client, WireIds.Root, string.Empty);
            _anchor = start;
            return;
        }

        while (true)
        {
            var reply = await client.ChangesAsync(_anchor, workingSet: true);
            foreach (var item in reply.Items ?? [])
            {
                Apply(item);
            }

            foreach (var id in reply.Deleted ?? [])
            {
                if (_pathOfId.TryRemove(id, out var path))
                {
                    var full = FullPath(path);
                    lock (_gate)
                    {
                        if (Directory.Exists(full))
                        {
                            Directory.Delete(full, recursive: true);
                        }
                        else
                        {
                            File.Delete(full);
                        }

                        _dataless.Remove(path);
                    }
                }
            }

            _anchor = reply.Anchor ?? _anchor;
            if (reply.More != true)
            {
                return;
            }
        }
    }

    private async Task ListAllAsync(ExtensionClient client, string parent, string parentPath)
    {
        foreach (var item in await client.ListAsync(parent))
        {
            Apply(item);
            if (item.Kind == WireKinds.Dir)
            {
                await ListAllAsync(client, item.Id, _pathOfId[item.Id]);
            }
        }
    }

    private void Apply(WireItem item)
    {
        var parentPath = _pathOfId.GetValueOrDefault(item.Parent, string.Empty);
        var path = parentPath.Length == 0 ? item.Name : parentPath + "/" + item.Name;
        if (_pathOfId.TryGetValue(item.Id, out var old) && old != path)
        {
            var from = FullPath(old);
            Directory.CreateDirectory(Path.GetDirectoryName(FullPath(path)) ?? string.Empty);
            lock (_gate)
            {
                if (Directory.Exists(from))
                {
                    Directory.Move(from, FullPath(path));
                }
                else
                {
                    File.Move(from, FullPath(path), overwrite: true);
                }

                if (_dataless.Remove(old))
                {
                    _dataless.Add(path);
                }
            }
        }

        _pathOfId[item.Id] = path;
        var full = FullPath(path);
        if (item.Kind == WireKinds.Dir)
        {
            Directory.CreateDirectory(full);
        }
        else if (!File.Exists(full))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(full) ?? string.Empty);
            lock (_gate)
            {
                _dataless.Add(path);
                File.WriteAllBytes(full, []);
            }
        }
    }

    // ---- IDomainFileSystem ----

    public DomainFileInfo? Stat(string path)
    {
        // Read with the mark under the same lock that changes both, so a look never pairs one state's bytes with the
        // other state's mark.
        var relative = Path.GetRelativePath(DomainPath, path).Replace(Path.DirectorySeparatorChar, '/');
        lock (_gate)
        {
            var info = new PlainDomainFileSystem().Stat(path);
            if (info is not { } found)
            {
                return null;
            }

            return found with { IsDataless = _dataless.Contains(relative) };
        }
    }
}
