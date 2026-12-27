using System.Threading.Channels;
using Drive.Contracts;
using Drive.Contracts.Nodes;
using Drive.Sync.Folder;
using Drive.Sync.Platform;
using Drive.Sync.Rules;
using Drive.Sync.State;
using Microsoft.Extensions.Logging;

namespace Drive.Sync.Engine;

internal sealed partial class MountEngine
{
    private const int MaintenanceSuccessLimit = 1000;
    private const int MaintenanceAttemptLimit = 2000;

    internal int RetentionNoticeLimit { get; set; } = 8000;
    private readonly SemaphoreSlim _retentionGate = new(1, 1);
    private long _retentionRevision;
    private volatile RetentionPass? _activeRetention;
    private string? _coldAfterPath;
    private string? _cleanupAfterPath;

    private sealed class ProjectActivity
    {
        public long LastActivity { get; set; }
        public bool Blocked { get; set; }
        public List<string> PathsToVerify { get; } = [];

        public bool Eligible(long cutoff) => !Blocked && LastActivity < cutoff;
    }

    private sealed record RetentionPass(RuleMatcher Rules, bool ReliableReads, long Revision, long Now,
        FolderFs? Fs, string? RootLink, FsIdentity? Root, long ColdCutoff, long CleanupCutoff, int NoticeLimit)
    {
        // Admission and counting must be atomic. A separate count can look nonzero while a watcher
        // is still publishing an echo of a removal, incorrectly aborting a partially deleted tree.
        public Channel<string> Notices { get; } = Channel.CreateBounded<string>(NoticeLimit);
        public volatile bool NoticeOverflow;
        public HashSet<string> ChangedBoundaries { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, ProjectActivity?> Directories { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, FsIdentity?> EvictionEchoes { get; } = new(StringComparer.Ordinal);
        public HashSet<string> Changed { get; } = new(StringComparer.Ordinal);
    }

    public void RetentionEventsLost()
    {
        if (_activeRetention is { } pass)
        {
            pass.NoticeOverflow = true;
        }
    }

    private void NoteIndexedRetentionChange(NodeId nodeId)
    {
        if (_activeRetention is not null && Store.GetPath(MountId, nodeId) is { } path)
        {
            NoteRetentionChange(path);
        }
    }

    public void NoteRetentionChange(string path)
    {
        var name = RelPath.Name(path);
        if (_activeRetention is { } pass && !IsPrivateEntry(name) && name != ".DS_Store")
        {
            if (!pass.NoticeOverflow && !pass.Notices.Writer.TryWrite(path))
            {
                pass.NoticeOverflow = true;
            }
        }
    }

    // Watcher notifications can echo our own eviction. Compare its resulting identity, so a write into that
    // placeholder still invalidates the project. A change in one project cannot starve an unrelated one.
    private bool RetentionCandidateCurrent(RetentionPass pass, string path, ProjectActivity? project)
    {
        while (!pass.NoticeOverflow && pass.Notices.Reader.TryRead(out var changed))
        {
            var key = RetentionPathKey(changed);
            if (pass.Fs is { } fs && pass.EvictionEchoes.TryGetValue(key, out var echo)
                && FolderFs.EntryId(fs.FullPath(changed)) == echo)
            {
                continue;
            }

            var name = RelPath.Name(changed);
            var parent = RelPath.Parent(changed);
            if (!pass.Rules.IsIgnored(parent) && (pass.Rules.IsRootMarker(name) || pass.Rules.IsNoPullMarker(name)))
            {
                pass.ChangedBoundaries.Add(RetentionPathKey(parent));
                BlockProjectAt(RelPath.Parent(RetentionPathKey(parent)));
            }

            pass.Changed.Add(key);
            BlockProjectAt(key);
        }

        if (pass.NoticeOverflow || project?.Blocked == true)
        {
            return false;
        }

        var target = RetentionPathKey(path);
        if (pass.Changed.Contains(target))
        {
            return false;
        }

        for (var folder = RelPath.Parent(target); ; folder = RelPath.Parent(folder))
        {
            if (pass.ChangedBoundaries.Contains(folder))
            {
                return false;
            }

            if (folder.Length == 0)
            {
                return true;
            }
        }

        void BlockProjectAt(string folder)
        {
            while (!pass.Directories.ContainsKey(folder) && folder.Length > 0)
            {
                folder = RelPath.Parent(folder);
            }

            if (pass.Directories.GetValueOrDefault(folder) is { } scope)
            {
                scope.Blocked = true;
            }
        }
    }

    private string RetentionPathKey(string path) =>
        path.Length == 0 ? string.Empty : string.Join('/', path.Split('/').Select(_adapter.NameKey));

    private sealed record ColdCandidate(NodeRow Row, string Path, ProjectActivity? Project);
    private sealed record CleanupCandidate(string Path, ProjectActivity? Project);
    private sealed record RetentionInventory(List<ColdCandidate> Cold, List<CleanupCandidate> Ignored);
    private sealed record DiskEntry(string Name, string Path, FsIdentity Identity, bool Inspectable);

    private bool MaintenanceReady => _startupScan is null && _state is "ready" or "degraded";

    private bool RetentionCurrent(RetentionPass pass, bool checkRevision = true) =>
        MaintenanceReady && !pass.NoticeOverflow && pass.Rules == _rules
        && (!checkRevision || pass.Revision == Interlocked.Read(ref _retentionRevision))
        && (pass.Fs is null || SameRoot(pass.Root, FolderFs.EntryId(pass.Fs.Root)))
        && (pass.RootLink is null || SameRoot(pass.Root, FolderFs.FollowedRootId(pass.RootLink)));

    private static bool SameRoot(FsIdentity? expected, FsIdentity? observed) =>
        expected is { IsDirectory: true } root && observed is { IsDirectory: true } current
        && current.Device == root.Device && current.Inode == root.Inode;

    /// <summary>Uses local activity in marked projects and per-file access times elsewhere.</summary>
    public async Task<int> ColdSweepAsync(CancellationToken ct)
    {
        await _retentionGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!MaintenanceReady || (await _adapter.CheckRootAsync(ct).ConfigureAwait(false)).Status != LocalRootStatus.Ready
                || _adapter.MaintenanceAccessTimes is not { } reliableReads)
            {
                return 0;
            }

            var rules = _rules;
            if (!reliableReads && !rules.HasRootMarkers && rules.DeleteIgnoredAfter is null)
            {
                return 0;
            }

            var now = _ctx.NowMs;
            var coldCutoff = now - (long)rules.ColdAfter.TotalMilliseconds;
            if (rules.DeleteIgnoredAfter is null && !Store.HasColdCandidates(MountId, coldCutoff))
            {
                return 0;
            }

            // Resolve the folder adapter's name comparison before observing directory identities.
            _ = _adapter.NameKey(".drive-mount-id");
            FolderFs? fs = null;
            FsIdentity? root = null;
            string? rootLink = null;
            if (_adapter.IgnoredCleanupRoot is { } path)
            {
                root = FolderFs.EntryId(path);
                if (root is { IsLink: true })
                {
                    rootLink = path;
                    try
                    {
                        path = Directory.ResolveLinkTarget(rootLink, returnFinalTarget: true)?.FullName ?? rootLink;
                        root = FolderFs.EntryId(path);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        _log.LogWarning(ex, "Could not resolve the maintenance root for {Mount}.", MountName);
                        return 0;
                    }
                }

                if (root is not { IsDirectory: true } identity || _adapter.CanInspectMaintenanceEntry(path) != true)
                {
                    _log.LogWarning("Maintenance root {Path} for {Mount} is unavailable.", path, MountName);
                    return 0;
                }

                fs = new FolderFs(path, followRootLink: false, expectedRoot: (identity.Device, identity.Inode));
            }

            var pass = new RetentionPass(rules, reliableReads, Interlocked.Read(ref _retentionRevision), now, fs, rootLink, root, coldCutoff,
                rules.DeleteIgnoredAfter is { } age ? now - (long)age.TotalMilliseconds : long.MinValue, RetentionNoticeLimit);
            _activeRetention = pass;
            // Check ownership again after pinning the root. A normal directory can be replaced too.
            if ((await _adapter.CheckRootAsync(ct).ConfigureAwait(false)).Status != LocalRootStatus.Ready
                || !RetentionCurrent(pass))
            {
                return 0;
            }

            var snapshot = await WithTreeLockAsync(
                () => Task.FromResult(Store.RetentionInventory(MountId)), ct, invalidatesRetention: false).ConfigureAwait(false);
            var inventory = BuildRetentionInventory(pass, snapshot.Nodes, snapshot.Pending, ct);
            if (inventory is null || !RetentionCurrent(pass))
            {
                return 0;
            }

            await VerifyProjectsAsync(pass, inventory, ct).ConfigureAwait(false);
            var evicted = await EvictColdCandidatesAsync(pass, inventory.Cold, ct).ConfigureAwait(false);
            await CleanupIgnoredAsync(pass, inventory.Ignored, ct).ConfigureAwait(false);
            return evicted;
        }
        finally
        {
            _activeRetention = null;
            _retentionGate.Release();
        }
    }

    private RetentionInventory? BuildRetentionInventory(RetentionPass pass, IReadOnlyList<NodeRow> nodes, HashSet<NodeId> pending, CancellationToken ct)
    {
        if (!RetentionCurrent(pass))
        {
            return null;
        }

        if (nodes.FirstOrDefault(row => row.NodeId == RootId) is not { } root)
        {
            return null;
        }

        var indexed = nodes.ToLookup(row => row.ParentId);
        var coldAncestors = pass.Rules.DeleteIgnoredAfter is null ? FindColdAncestors(nodes, pass.ColdCutoff, pending, ct) : null;
        var inventory = new RetentionInventory([], []);
        var folders = new Stack<(string Path, NodeRow? Row, ProjectActivity? Project, bool OnDisk, bool Ignored)>();
        folders.Push((string.Empty, root, null, pass.Fs is not null, false));
        while (folders.TryPop(out var folder))
        {
            ct.ThrowIfCancellationRequested();
            var project = folder.Project;
            var local = new Dictionary<string, DiskEntry>(StringComparer.Ordinal);
            try
            {
                if (folder.OnDisk && pass.Fs is { } fs)
                {
                    if (!ReadMaintenanceDirectory(fs, pass, folder.Path, local, ct))
                    {
                        continue;
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _log.LogWarning(ex, "Could not inspect {Mount}/{Path} for retention.", MountName, folder.Path);
                if (project is { } incomplete)
                {
                    incomplete.Blocked = true;
                }

                // A marker in an unreadable directory could put its indexed children in a project.
                continue;
            }

            var children = folder.Row is { } parent ? indexed[parent.NodeId] : [];
            var names = children.Select(row => row.Name).Concat(local.Values.Select(entry => entry.Name));
            if (!folder.Ignored)
            {
                if (names.Any(pass.Rules.IsNoPullMarker))
                {
                    project = null;
                }
                else if (project is null && names.Any(pass.Rules.IsRootMarker))
                {
                    project = new ProjectActivity();
                }
            }

            pass.Directories[RetentionPathKey(folder.Path)] = project;
            if (project is not null && folder.Row is { } row)
            {
                RecordProjectActivity(project, row, pending, pass.Now);
            }

            var indexedNames = new HashSet<string>(StringComparer.Ordinal);
            foreach (var child in children)
            {
                var key = _adapter.NameKey(child.Name);
                indexedNames.Add(key);
                local.TryGetValue(key, out var disk);
                var path = RelPath.Combine(folder.Path, child.Name);
                var ignored = folder.Ignored || pass.Rules.IsIgnored(path);
                if (child.State == NodeState.Collided || IsPrivateEntry(child.Name))
                {
                    continue;
                }

                if (child.Kind == NodeKind.Folder)
                {
                    if (!ignored && (project is not null || coldAncestors is null || coldAncestors.Contains(child.NodeId)))
                    {
                        folders.Push((path, child, project, disk is { Inspectable: true, Identity.IsDirectory: true }, false));
                    }

                    continue;
                }

                if (project is not null && child.Name != ".DS_Store")
                {
                    RecordProjectActivity(project, child, pending, pass.Now);
                    // A write into a placeholder can arrive before the watcher reports it. Only inspect
                    // placeholders with a real local entry so this check never fetches cloud content.
                    if (!ignored && (child.State == NodeState.Hot
                        || (child.State == NodeState.Placeholder && disk is { Inspectable: true, Identity.IsRegular: true })))
                    {
                        project.PathsToVerify.Add(path);
                    }
                }

                if (!ignored && child.State == NodeState.Hot && child.LastAccessMs < pass.ColdCutoff
                    && (pass.ReliableReads || project is not null) && !pending.Contains(child.NodeId)
                    && (disk is null || disk is { Inspectable: true, Identity.IsRegular: true, Identity.LinkCount: 1 }))
                {
                    inventory.Cold.Add(new ColdCandidate(child, path, project));
                }
            }

            foreach (var (key, entry) in local)
            {
                var ignored = folder.Ignored || pass.Rules.IsCleanupTarget(entry.Path, entry.Identity.IsDirectory);
                if (ignored && !folder.Ignored && pass.Rules.DeleteIgnoredAfter is not null
                    && !pass.Rules.IsRootMarker(entry.Name) && !pass.Rules.IsNoPullMarker(entry.Name)
                    && !indexedNames.Contains(key) && (entry.Inspectable || entry.Identity.IsLink))
                {
                    inventory.Ignored.Add(new CleanupCandidate(entry.Path, project));
                }

                if (!entry.Inspectable)
                {
                    continue;
                }

                if (entry.Identity.IsDirectory)
                {
                    if ((!ignored && !indexedNames.Contains(key) && (coldAncestors is null || project is not null))
                        || (ignored && project is { } scope && scope.Eligible(Math.Min(pass.Now, Math.Max(pass.ColdCutoff, pass.CleanupCutoff)))))
                    {
                        folders.Push((entry.Path, null, project, true, ignored));
                    }
                }
                else if (project is not null && entry.Identity.IsRegular && entry.Name != ".DS_Store"
                    && (ignored || !indexedNames.Contains(key)))
                {
                    var ticks = Math.Max(entry.Identity.Modified, entry.Identity.Changed);
                    project.LastActivity = Math.Max(project.LastActivity, Math.Min(pass.Now, (ticks - DateTime.UnixEpoch.Ticks) / TimeSpan.TicksPerMillisecond));
                }
            }
        }

        return inventory;
    }

    private static HashSet<NodeId> FindColdAncestors(IReadOnlyList<NodeRow> nodes, long cutoff, HashSet<NodeId> pending, CancellationToken ct)
    {
        var byId = nodes.ToDictionary(row => row.NodeId);
        var ancestors = new HashSet<NodeId>();
        foreach (var row in nodes)
        {
            ct.ThrowIfCancellationRequested();
            if (row.Kind != NodeKind.File || row.State != NodeState.Hot || row.LastAccessMs >= cutoff || pending.Contains(row.NodeId))
            {
                continue;
            }

            var parentId = row.ParentId;
            while (parentId is { } id && ancestors.Add(id) && byId.TryGetValue(id, out var parent))
            {
                parentId = parent.ParentId;
            }
        }

        return ancestors;
    }

    private bool ReadMaintenanceDirectory(FolderFs fs, RetentionPass pass, string path,
        Dictionary<string, DiskEntry> entries, CancellationToken ct)
    {
        var full = fs.FullPath(path);
        if (pass.Root is not { } root || !SafeMaintenanceParents(fs, path, root.Device)
            || FolderFs.EntryId(full) is not { IsDirectory: true } before || before.Device != root.Device)
        {
            throw new IOException($"Maintenance directory '{path}' became unavailable.");
        }

        if (_adapter.CanInspectMaintenanceEntry(full) != true)
        {
            return false;
        }

        var folder = new DirectoryInfo(full);
        foreach (var item in folder.EnumerateFileSystemInfos())
        {
            ct.ThrowIfCancellationRequested();
            if (item.Name == ".drive-mount-id" && path.Length > 0)
            {
                return false;
            }

            if (IsPrivateEntry(item.Name))
            {
                continue;
            }

            if (FolderFs.EntryId(item.FullName) is not { } id)
            {
                throw new IOException($"Maintenance entry '{RelPath.Combine(path, item.Name)}' became unavailable.");
            }

            if (id.Device == before.Device && (id.IsDirectory || id.IsRegular || id.IsLink))
            {
                var itemPath = RelPath.Combine(path, item.Name);
                var inspectable = id.IsLink ? false : _adapter.CanInspectMaintenanceEntry(item.FullName);
                if (inspectable is null || !entries.TryAdd(_adapter.NameKey(item.Name), new DiskEntry(item.Name, itemPath, id, inspectable.Value)))
                {
                    throw new IOException($"Could not uniquely inspect maintenance entry '{itemPath}'.");
                }
            }
        }

        if (FolderFs.EntryId(full) != before)
        {
            throw new IOException($"Maintenance directory '{path}' changed during inspection.");
        }

        return true;
    }

    private static void RecordProjectActivity(ProjectActivity project, NodeRow row, HashSet<NodeId> pending, long now)
    {
        project.LastActivity = Math.Max(project.LastActivity, Math.Min(now, row.LastAccessMs));
        project.Blocked |= row.State is NodeState.Dirty or NodeState.Uploading or NodeState.Conflict or NodeState.Hydrating
            || !row.RemoteCreated || pending.Contains(row.NodeId);
    }

    private async Task VerifyProjectsAsync(RetentionPass pass, RetentionInventory inventory, CancellationToken ct)
    {
        var scopes = inventory.Cold.Select(c => c.Project).Concat(inventory.Ignored.Select(c => c.Project)).OfType<ProjectActivity>().Distinct();
        var cutoff = Math.Max(pass.ColdCutoff, pass.CleanupCutoff);
        foreach (var project in scopes)
        {
            foreach (var path in project.PathsToVerify)
            {
                ct.ThrowIfCancellationRequested();
                if (!project.Eligible(cutoff) || !RetentionCurrent(pass) || !RetentionCandidateCurrent(pass, path, project))
                {
                    break;
                }

                try
                {
                    var local = await _adapter.GetMaintenanceFileStateAsync(path, ct).ConfigureAwait(false);
                    if (local.Unavailable || local.IsDirty || local.MovedFrom is not null || local.MovedTo is not null
                        || (pass.ReliableReads && local.IsMaterialized && local.AccessedAt is null))
                    {
                        project.Blocked = true;
                    }
                    else if (pass.ReliableReads && local.AccessedAt is { } accessed)
                    {
                        project.LastActivity = Math.Max(project.LastActivity, Math.Min(pass.Now, accessed.ToUnixTimeMilliseconds()));
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    project.Blocked = true;
                    _log.LogWarning(ex, "Could not verify access time for {Mount}/{Path}.", MountName, path);
                }
            }
        }
    }

    private async Task<int> EvictColdCandidatesAsync(RetentionPass pass, List<ColdCandidate> candidates, CancellationToken ct)
    {
        var evicted = 0;
        foreach (var candidate in RotateCandidates(candidates.Where(c => c.Project?.Eligible(pass.ColdCutoff) != false),
                     c => c.Path, _coldAfterPath))
        {
            ct.ThrowIfCancellationRequested();
            if (!RetentionCurrent(pass) || evicted == MaintenanceSuccessLimit)
            {
                break;
            }

            _coldAfterPath = candidate.Path;
            try
            {
                if (await EvictNodeAsync(candidate.Row.NodeId, ct, pass, candidate).ConfigureAwait(false))
                {
                    evicted++;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (candidate.Project is { } project)
                {
                    project.Blocked = true;
                }

                _log.LogWarning(ex, "Could not verify {Mount}/{Path} for eviction.", MountName, candidate.Path);
            }
        }

        if (evicted > 0)
        {
            _log.LogInformation("Evicted {Count} files not used for {Days} days.", evicted, pass.Rules.ColdAfter.TotalDays);
        }

        return evicted;
    }

    private static IEnumerable<T> RotateCandidates<T>(IEnumerable<T> candidates, Func<T, string> pathOf, string? after)
    {
        var ordered = candidates.OrderBy(pathOf, StringComparer.Ordinal).ToArray();
        var start = after is null ? 0 : Array.FindIndex(ordered, item => string.CompareOrdinal(pathOf(item), after) > 0);
        start = Math.Max(0, start);
        for (var i = 0; i < Math.Min(ordered.Length, MaintenanceAttemptLimit); i++)
        {
            yield return ordered[(start + i) % ordered.Length];
        }
    }
}
