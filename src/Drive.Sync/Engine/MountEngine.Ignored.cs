using Drive.Sync.Folder;
using Drive.Sync.Platform;
using Microsoft.Extensions.Logging;

namespace Drive.Sync.Engine;

internal sealed partial class MountEngine
{
    private const int IgnoredRemovalBatchSize = 32;

    private readonly record struct IgnoredEntry(string Path, FsIdentity Identity);

    private async Task CleanupIgnoredAsync(RetentionPass pass, List<CleanupCandidate> candidates, CancellationToken ct)
    {
        if (pass.Fs is not { } fs || pass.Root is not { } root || pass.Rules.DeleteIgnoredAfter is not { } age)
        {
            return;
        }

        var cutoff = DateTimeOffset.FromUnixTimeMilliseconds(pass.CleanupCutoff).UtcDateTime;
        var removed = 0;
        foreach (var candidate in RotateCandidates(candidates.Where(c => c.Project?.Eligible(pass.CleanupCutoff) != false),
                     c => c.Path, _cleanupAfterPath))
        {
            ct.ThrowIfCancellationRequested();
            if (!RetentionCurrent(pass) || removed == MaintenanceSuccessLimit)
            {
                break;
            }

            _cleanupAfterPath = candidate.Path;
            try
            {
                if (candidate.Project?.Eligible(pass.CleanupCutoff) == false
                    || !RetentionCandidateCurrent(pass, candidate.Path, candidate.Project)
                    || !SafeMaintenanceParents(fs, candidate.Path, root.Device)
                    || InspectIgnoredTree(fs, candidate.Path, root.Device, cutoff, ct) is not { } entries)
                {
                    continue;
                }

                if (await RemoveIgnoredTreeAsync(pass, candidate, fs, root.Device, entries, ct).ConfigureAwait(false))
                {
                    removed++;
                }
            }
            catch (NotSupportedException ex)
            {
                _log.LogWarning(ex, "Stopping ignored cleanup for {Mount} because safe removal is unavailable.", MountName);
                break;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _log.LogWarning(ex, "Could not clean ignored item {Mount}/{Path}.", MountName, candidate.Path);
            }
        }

        if (removed > 0)
        {
            _log.LogInformation("Deleted {Count} ignored items from {Mount} after {Days} days without writes.", removed, MountName, age.TotalDays);
        }
    }

    private bool SafeColdPath(RetentionPass pass, string path)
    {
        if (pass.Fs is not { } fs || pass.Root is not { } root)
        {
            return true;
        }

        return SafeMaintenanceParents(fs, path, root.Device)
            && (FolderFs.EntryId(fs.FullPath(path)) is not { } entry
                ? !File.Exists(fs.FullPath(path)) && !Directory.Exists(fs.FullPath(path))
                : entry.Device == root.Device && entry.IsRegular && entry.LinkCount == 1
                    && _adapter.CanInspectMaintenanceEntry(fs.FullPath(path)) == true);
    }

    private bool SafeMaintenanceParents(FolderFs fs, string path, long device)
    {
        var parent = RelPath.Parent(path);
        if (parent.Length == 0)
        {
            return true;
        }

        var ancestors = new Stack<string>();
        for (; parent.Length > 0; parent = RelPath.Parent(parent))
        {
            ancestors.Push(parent);
        }

        foreach (var ancestor in ancestors)
        {
            var full = fs.FullPath(ancestor);
            if (FolderFs.EntryId(full) is not { IsDirectory: true } directory || directory.Device != device
                || _adapter.CanInspectMaintenanceEntry(full) != true || File.Exists(Path.Combine(full, ".drive-mount-id")))
            {
                return false;
            }
        }

        return true;
    }

    // Never recursively delete a path: a new child must survive even if it arrives after inspection.
    private async Task<bool> RemoveIgnoredTreeAsync(
        RetentionPass pass, CleanupCandidate candidate, FolderFs fs, long device, List<IgnoredEntry> entries, CancellationToken ct)
    {
        // Check directories before the sweep's own removals change their timestamps.
        foreach (var entry in entries)
        {
            ct.ThrowIfCancellationRequested();
            if (FolderFs.EntryId(fs.FullPath(entry.Path)) != entry.Identity)
            {
                return false;
            }
        }

        for (var end = entries.Count; end > 0;)
        {
            var start = Math.Max(0, end - IgnoredRemovalBatchSize);
            var batchEnd = end;
            var removed = await WithTreeLockAsync(() =>
            {
                // Recheck the indexed root each time we give local sync a turn to run. Indexed descendants
                // always have an indexed parent, so checking the root rules out tracked descendants too.
                if (FindByPath(candidate.Path) is not null)
                {
                    return Task.FromResult(false);
                }

                for (var index = batchEnd - 1; index >= start; index--)
                {
                    ct.ThrowIfCancellationRequested();
                    if (!RemoveIgnoredEntry(pass, candidate, fs, device, entries[index], checkRevision: batchEnd == entries.Count))
                    {
                        return Task.FromResult(false);
                    }
                }

                return Task.FromResult(true);
            }, ct, invalidatesRetention: false).ConfigureAwait(false);
            if (!removed)
            {
                return false;
            }

            end = start;
            await StepAsync("cleanup:removed-batch", ct).ConfigureAwait(false);
        }

        return true;
    }

    private bool RemoveIgnoredEntry(RetentionPass pass, CleanupCandidate candidate, FolderFs fs, long device, IgnoredEntry entry, bool checkRevision)
    {
        lock (_ruleLock)
        {
            if (!RetentionCurrent(pass, checkRevision) || !RetentionCandidateCurrent(pass, candidate.Path, candidate.Project)
                || !SafeMaintenanceParents(fs, entry.Path, device) || FolderFs.EntryId(fs.FullPath(entry.Path)) is not { } current
                || current.Device != entry.Identity.Device || current.Inode != entry.Identity.Inode
                || (entry.Identity.IsDirectory ? !current.IsDirectory : current != entry.Identity))
            {
                return false;
            }

            var parent = RelPath.Parent(entry.Path);
            var recovery = RelPath.Combine(parent, FolderFs.IgnoredRecoveryName(RelPath.Name(entry.Path)));
            var removed = fs.RemoveIgnoredChecked(entry.Path, recovery, current);
            if (removed)
            {
                pass.EvictionEchoes[RetentionPathKey(entry.Path)] = null;
                if (parent.Length > 0 && FolderFs.EntryId(fs.FullPath(parent)) is { IsDirectory: true } parentIdentity)
                {
                    pass.EvictionEchoes[RetentionPathKey(parent)] = parentIdentity;
                }
            }

            return removed;
        }
    }

    private static bool IsPrivateEntry(string name) =>
        name == ".drive-mount-id" || name.StartsWith(".drive-tmp-", StringComparison.Ordinal)
        || name.StartsWith(FolderFs.IgnoredRecoveryPrefix, StringComparison.Ordinal);

    private List<IgnoredEntry>? InspectIgnoredTree(FolderFs fs, string path, long device, DateTime cutoff, CancellationToken ct)
    {
        var entries = new List<IgnoredEntry>();
        var pending = new Stack<string>();
        pending.Push(path);
        while (pending.TryPop(out var next))
        {
            ct.ThrowIfCancellationRequested();
            var full = fs.FullPath(next);
            if (IsPrivateEntry(RelPath.Name(next))
                || FolderFs.EntryId(full) is not { } id || id.Device != device || id.Changed >= cutoff.Ticks
                || (!id.IsDirectory && (!id.IsRegular && !id.IsLink || id.LinkCount != 1)) || (!id.IsLink && _adapter.CanInspectMaintenanceEntry(full) != true))
            {
                return null;
            }

            // A move or an extraction can preserve an old mtime. Also require the inode to have settled.
            if (id.Modified >= cutoff.Ticks)
            {
                return null;
            }

            entries.Add(new IgnoredEntry(next, id));
            if (id.IsDirectory)
            {
                foreach (var child in new DirectoryInfo(full).EnumerateFileSystemInfos())
                {
                    ct.ThrowIfCancellationRequested();
                    pending.Push(RelPath.Combine(next, child.Name));
                }
            }
        }

        return entries;
    }
}
