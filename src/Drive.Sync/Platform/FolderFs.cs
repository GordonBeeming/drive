using System.Reflection;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Drive.Sync.Folder;

/// <summary>What is at a path, read without following a symbolic link anywhere on the way.</summary>
/// <param name="IsFolder">A real folder rather than a file.</param>
/// <param name="Length">The file's length; 0 for a folder.</param>
/// <param name="MTimeTicks">The last write time, UTC ticks.</param>
/// <param name="IsOther">Something that is neither a regular file nor a folder (a link, a pipe): never the mount's.</param>
/// <param name="ATimeTicks">The last access time, UTC ticks; 0 when not read.</param>
/// <param name="Ino">The file's inode number: which file object this is, whatever its name. 0 when not read.</param>
/// <param name="CTimeTicks">The inode change time, UTC ticks: moves on any write, even one that puts the old length and
/// modification time back. 0 when not read.</param>
internal readonly record struct FsEntry(
    bool IsFolder, long Length, long MTimeTicks, bool IsOther = false, long ATimeTicks = 0, long Ino = 0, long CTimeTicks = 0);

internal readonly record struct FsIdentity(long Device, long Inode, long Changed, long Modified, int Type, long LinkCount, long Size)
{
    public bool IsDirectory => Type == 0x4000;
    public bool IsRegular => Type == 0x8000;
    public bool IsLink => Type == 0xA000;
}

/// <summary>Raised when reaching a path would mean passing through something that is not a real folder.</summary>
/// <summary>What <see cref="FolderFs.Access"/> found at a folder.</summary>
internal enum FolderAccess
{
    /// <summary>A real folder that can be opened.</summary>
    Present,

    /// <summary>Nothing there.</summary>
    Absent,

    /// <summary>Something there that cannot be looked into now (permission, I/O error, a link or file in the way).</summary>
    Unavailable,
}

/// <summary>What <see cref="FolderFs.ReplaceChecked"/> did.</summary>
internal enum ReplaceOutcome
{
    /// <summary>The new file is in place and the checked old entry is gone.</summary>
    Replaced,

    /// <summary>Nothing was replaced: what was at the target was not what the caller expected, or something new took the name.</summary>
    Refused,
}

internal sealed class NotARealFolderException(string path)
    : IOException($"'{path}' cannot be reached without following a symbolic link or passing through a file; the folder adapter acts only inside the mount.");

/// <summary>
/// Every file system operation the folder adapter makes inside its mount, done so that nothing can lead it out of
/// the mount: a folder that was replaced by a symbolic link, even one swapped in while an operation runs, is never
/// followed. On Linux and macOS each operation walks from the mount root one folder at a time with
/// <c>openat(O_NOFOLLOW | O_DIRECTORY)</c> and then acts on the last folder's descriptor (<c>openat</c>,
/// <c>renameat</c>, <c>unlinkat</c>, <c>mkdirat</c>), so a swap after a folder was opened changes nothing about where
/// the operation lands. The mount root itself may be a link; it is resolved once per operation, deliberately, because
/// the user chose it.
/// </summary>
/// <remarks>
/// Reads of metadata (<see cref="Stat"/>) check each folder on the way with <c>lstat</c> and then read the entry. They
/// never change anything and every change they lead to goes through the descriptor-relative operations, which check
/// again. Platforms without descriptor-relative calls (Windows) are refused outright rather than served by path.
/// </remarks>
internal sealed partial class FolderFs
{
    private const string Libc = "libc";

    private static readonly Native? Platform = Native.ForCurrentPlatform();

    /// <summary>
    /// The descriptor-relative calls every change needs. Without them (Windows) there is no way to act inside the mount
    /// without trusting a path between the check and the act, so the folder adapter refuses to change anything there.
    /// </summary>
    private static Native Required => Platform ?? throw new PlatformNotSupportedException(
        "The folder adapter changes files only through descriptor-relative calls (Linux and macOS); this platform has none, so it cannot run here safely.");

    static FolderFs()
    {
        if (Platform is not null)
        {
            // "libc" is resolved from the process itself: every .NET host on Linux and macOS has it loaded, and the
            // file name differs between them (libc.so.6, libSystem.dylib).
            NativeLibrary.SetDllImportResolver(typeof(FolderFs).Assembly, ResolveLibc);
        }
    }

    private readonly bool _followRootLink;
    private readonly (long Device, long Inode)? _expectedRoot;

    public FolderFs(string root, bool followRootLink = true, (long Device, long Inode)? expectedRoot = null)
    {
        _followRootLink = followRootLink;
        _expectedRoot = expectedRoot;
        Root = root;
    }

    /// <summary>The mount root, absolute, without a trailing separator.</summary>
    public string Root { get; }

    /// <summary>
    /// Called with the mount-relative path after the folders leading to it have been opened and before the change is
    /// made. Tests use it to swap a folder for a link at the worst moment.
    /// </summary>
    internal Action<string>? BeforeChange { get; set; }

    /// <summary>Called inside <see cref="ReplaceChecked"/> once the old entry has moved aside. Tests stop a replace there.</summary>
    internal Action<string>? AfterDisplace { get; set; }

    private static IntPtr ResolveLibc(string name, Assembly assembly, DllImportSearchPath? searchPath) =>
        name == Libc ? NativeLibrary.GetMainProgramHandle() : IntPtr.Zero;

    /// <summary>The absolute path of a mount-relative path, for reading and watching only.</summary>
    public string FullPath(string rel)
    {
        if (rel.Length == 0)
        {
            return Root;
        }

        Validate(rel);
        return Path.Combine(Root, rel.Replace('/', Path.DirectorySeparatorChar));
    }

    public static void Validate(string rel)
    {
        foreach (var segment in rel.Split('/'))
        {
            if (segment.Length == 0 || segment is "." or "..")
            {
                throw new ArgumentException($"'{rel}' is not a mount-relative path.", nameof(rel));
            }
        }
    }

    // Reject nested volumes and detect replacements between discovery and cleanup, including symbolic links.
    public static FsIdentity? EntryId(string full) => Required.EntryId(full);

    public static FsIdentity? FollowedRootId(string full) => Required.FollowedRootId(full);

    public bool RootExists() => Directory.Exists(Root);

    /// <summary>
    /// What is at <paramref name="rel"/>: null when nothing is there, when it is a link, or when any folder on the way is
    /// a link or not a folder.
    /// </summary>
    public FsEntry? Stat(string rel)
    {
        if (rel.Length == 0)
        {
            return Directory.Exists(Root) ? new FsEntry(true, 0, 0) : null;
        }

        Validate(rel);
        var segments = rel.Split('/');
        var current = Root;
        for (var i = 0; i < segments.Length - 1; i++)
        {
            current = Path.Combine(current, segments[i]);
            var folder = new DirectoryInfo(current);
            if (!folder.Exists || folder.LinkTarget is not null)
            {
                return null;
            }
        }

        return StatLeaf(Path.Combine(current, segments[^1]));
    }

    /// <summary>Reads an entry whose parent folders the caller has already checked.</summary>
    public static FsEntry? StatLeaf(string full)
    {
        var folder = new DirectoryInfo(full);
        if (folder.Exists)
        {
            return folder.LinkTarget is null ? new FsEntry(true, 0, 0) : null;
        }

        var file = new FileInfo(full);
        if (!file.Exists || file.LinkTarget is not null)
        {
            return null;
        }

        var (ino, ctime) = Platform?.IdentityOfPath(full) ?? (0, 0);
        return new FsEntry(false, file.Length, file.LastWriteTimeUtc.Ticks, ATimeTicks: file.LastAccessTimeUtc.Ticks, Ino: ino, CTimeTicks: ctime);
    }

    /// <summary>Creates the folder at <paramref name="rel"/> and any missing folders above it.</summary>
    public void CreateDirectory(string rel)
    {
        if (rel.Length == 0)
        {
            return;
        }

        Validate(rel);
        var native = Required;
        using var root = OpenRoot(native);
        using var folder = Walk(native, root, rel, rel.Split('/'), create: true);
    }

    /// <summary>
    /// Creates a new file that must not exist yet, creating its parent folders unless <paramref name="createParents"/> is
    /// false. Fails if anything is there.
    /// </summary>
    public SafeFileHandle CreateNew(string rel, bool createParents = true)
    {
        Validate(rel);
        var native = Required;
        using var parent = OpenParent(native, rel, create: createParents, out var leaf);
        BeforeChange?.Invoke(rel);
        var fd = native.OpenAt(Fd(parent), leaf, native.WriteOnly | native.Create | native.Exclusive | native.NoFollow | native.CloseOnExec, 0x1B6);
        if (fd < 0)
        {
            throw native.Error("create", rel);
        }

        return new SafeFileHandle(fd, ownsHandle: true);
    }

    /// <summary>Opens an existing file for reading. The file itself must not be a link either.</summary>
    public SafeFileHandle OpenRead(string rel)
    {
        Validate(rel);
        var native = Required;
        using var parent = OpenParent(native, rel, create: false, out var leaf);
        // Opened blocking: .NET treats a descriptor with O_NONBLOCK as asynchronous and reads it differently.
        var fd = native.OpenAt(Fd(parent), leaf, native.NoFollow | native.CloseOnExec, 0);
        if (fd < 0)
        {
            throw native.Error("open", rel);
        }

        return new SafeFileHandle(fd, ownsHandle: true);
    }

    /// <summary>
    /// Whether the folder at <paramref name="rel"/> can be looked into: <see cref="FolderAccess.Present"/>, absent, or
    /// there but unreadable (no permission, an I/O error, a link in the way). Something under an unavailable folder is
    /// unknown, not deleted.
    /// </summary>
    public FolderAccess Access(string rel)
    {
        var native = Required;
        SafeFileHandle root;
        try
        {
            root = OpenRoot(native);
        }
        catch (DirectoryNotFoundException)
        {
            return FolderAccess.Unavailable;
        }
        catch (IOException)
        {
            return FolderAccess.Unavailable;
        }

        using (root)
        {
            if (rel.Length == 0)
            {
                return FolderAccess.Present;
            }

            Validate(rel);
            try
            {
                using var folder = Walk(native, root, rel, rel.Split('/'), create: false);
                return FolderAccess.Present;
            }
            catch (DirectoryNotFoundException)
            {
                return FolderAccess.Absent;
            }
            catch (IOException)
            {
                return FolderAccess.Unavailable;
            }
        }
    }

    /// <summary>
    /// Moves <paramref name="fromRel"/> to <paramref name="toRel"/>, creating the destination's parent folders. Fails
    /// when anything else is at the destination. A change of case or normalisation only is allowed when the
    /// destination is the source itself (a file system that folds names), never over a different file.
    /// </summary>
    public void Rename(string fromRel, string toRel, Action<string>? journalAside = null)
    {
        Validate(fromRel);
        Validate(toRel);
        var native = Required;
        using var fromParent = OpenParent(native, fromRel, create: false, out var fromLeaf);
        using var toParent = OpenParent(native, toRel, create: true, out var toLeaf);
        BeforeChange?.Invoke(fromRel);
        if (native.TryRenameExclusive(Fd(fromParent), fromLeaf, Fd(toParent), toLeaf, out var errno, () => Stat(toRel) is not null))
        {
            return;
        }

        if (errno != Native.EEXIST || !SameNameFolded(fromRel, toRel))
        {
            throw native.Error("move", fromRel, errno);
        }

        // The destination "exists" and differs from the source only in case or normalisation. Whether it is the source
        // itself (a folding file system) or a different file (a case-sensitive one) shows once the source is out of
        // the way: move it to a private name, and the destination is gone exactly when it was the source.
        // The source is about to sit under a private name: journalled first, so a crash before it moves on puts it back.
        var aside = AsideName();
        var slash = fromRel.LastIndexOf('/');
        journalAside?.Invoke(slash < 0 ? aside : fromRel[..slash] + "/" + aside);
        if (!native.TryRenameExclusive(Fd(fromParent), fromLeaf, Fd(fromParent), aside, out errno, () => false))
        {
            throw native.Error("move", fromRel, errno);
        }

        AfterDisplace?.Invoke(fromRel);
        if (native.TryRenameExclusive(Fd(fromParent), aside, Fd(toParent), toLeaf, out errno, () => Stat(toRel) is not null))
        {
            return;
        }

        // The destination is a different file. The source goes back where it was, and if something took that name while
        // it was away, beside it under a visible name: neither is replaced.
        Restore(native, fromParent, aside, fromLeaf, fromRel);
        throw new IOException($"Cannot move '{fromRel}' to '{toRel}': a different item is already there.");
    }

    /// <summary>
    /// Replaces a file, overwriting whatever is there. Only for the adapter's own files (the root marker), never for a
    /// file a user can edit: those go through <see cref="ReplaceChecked"/>.
    /// </summary>
    public void ReplaceOwn(string stagingRel, string targetRel)
    {
        Validate(stagingRel);
        Validate(targetRel);
        var native = Required;
        using var parent = OpenParent(native, targetRel, create: false, out var leaf);
        if (native.RenameAt(Fd(parent), Leaf(stagingRel), Fd(parent), leaf) != 0)
        {
            throw native.Error("replace", targetRel);
        }
    }

    /// <summary>
    /// Puts <paramref name="stagingRel"/> in place of <paramref name="targetRel"/> (both in one folder) without ever
    /// destroying an entry that has not been checked. What is at the target is first moved to
    /// <paramref name="asideRel"/>, then <paramref name="displacedIsExpected"/> looks at it: only if it is what the caller
    /// expected (the clean copy, the placeholder) is the staging file renamed in and the displaced entry removed.
    /// Otherwise the displaced entry goes back (or, when something new took the name meanwhile, to a visible recovered
    /// name) and nothing is replaced. A save that lands at any moment is therefore never overwritten. The caller
    /// records <paramref name="asideRel"/> before calling, so a crash between the steps can be finished.
    /// </summary>
    public ReplaceOutcome ReplaceChecked(string stagingRel, string targetRel, string asideRel, Func<FsEntry?, Func<Stream>, bool> displacedIsExpected)
    {
        Validate(stagingRel);
        Validate(targetRel);
        Validate(asideRel);
        var native = Required;
        using var parent = OpenParent(native, targetRel, create: false, out var leaf);
        var staging = Leaf(stagingRel);
        var aside = Leaf(asideRel);
        BeforeChange?.Invoke(targetRel);

        var displaced = native.TryRenameExclusive(Fd(parent), leaf, Fd(parent), aside, out var errno, () => false);
        if (!displaced && errno != Native.ENOENT)
        {
            throw native.Error("move aside", targetRel, errno);
        }

        FsEntry? entry;
        bool expected;
        try
        {
            AfterDisplace?.Invoke(targetRel);

            // Read through the folder's descriptor, never by path: the folder could have been swapped since it was opened.
            entry = displaced ? StatAt(native, parent, aside) : null;
            expected = displacedIsExpected(entry, () => OpenAt(native, parent, aside));
        }
        catch when (displaced)
        {
            // Never leave the path empty while the process lives: an empty path reads as a deletion.
            Restore(native, parent, aside, leaf, targetRel);
            throw;
        }

        if (!expected)
        {
            if (displaced)
            {
                Restore(native, parent, aside, leaf, targetRel);
            }

            return ReplaceOutcome.Refused;
        }

        if (!native.TryRenameExclusive(Fd(parent), staging, Fd(parent), leaf, out errno, () => Stat(targetRel) is not null))
        {
            if (errno != Native.EEXIST)
            {
                if (displaced)
                {
                    Restore(native, parent, aside, leaf, targetRel);
                }

                throw native.Error("replace", targetRel, errno);
            }

            // Something new took the name after the old entry moved aside. It stays; the old entry was checked and is
            // only what the caller expected (clean or a placeholder), so it can go.
            if (displaced)
            {
                native.UnlinkAt(Fd(parent), aside, 0);
            }

            return ReplaceOutcome.Refused;
        }

        if (displaced && native.UnlinkAt(Fd(parent), aside, 0) != 0 && Marshal.GetLastPInvokeError() != Native.ENOENT)
        {
            throw native.Error("remove the old copy of", targetRel);
        }

        return ReplaceOutcome.Replaced;
    }

    /// <summary>
    /// Removes the file at <paramref name="targetRel"/> only if it is what the caller expected: it is first moved to
    /// <paramref name="asideRel"/> (journalled by the caller), checked there, and then unlinked, or put back when it is
    /// something else. A save that replaced the file just before is therefore never deleted.
    /// </summary>
    public ReplaceOutcome RemoveChecked(string targetRel, string asideRel, Func<FsEntry?, Func<Stream>, bool> displacedIsExpected)
    {
        Validate(targetRel);
        Validate(asideRel);
        var native = Required;
        SafeFileHandle parent;
        string leaf;
        try
        {
            parent = OpenParent(native, targetRel, create: false, out leaf);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or NotARealFolderException)
        {
            return ReplaceOutcome.Replaced;
        }

        using (parent)
        {
            var aside = Leaf(asideRel);
            BeforeChange?.Invoke(targetRel);
            if (!native.TryRenameExclusive(Fd(parent), leaf, Fd(parent), aside, out var errno, () => false))
            {
                return errno == Native.ENOENT ? ReplaceOutcome.Replaced : throw native.Error("move aside", targetRel, errno);
            }

            bool expected;
            try
            {
                AfterDisplace?.Invoke(targetRel);
                expected = displacedIsExpected(StatAt(native, parent, aside), () => OpenAt(native, parent, aside));
            }
            catch
            {
                Restore(native, parent, aside, leaf, targetRel);
                throw;
            }

            if (!expected)
            {
                Restore(native, parent, aside, leaf, targetRel);
                return ReplaceOutcome.Refused;
            }

            if (native.UnlinkAt(Fd(parent), aside, 0) != 0 && Marshal.GetLastPInvokeError() != Native.ENOENT)
            {
                throw native.Error("delete", targetRel);
            }

            return ReplaceOutcome.Replaced;
        }
    }

    public const string IgnoredRecoveryPrefix = "drive-cleanup-recovered-";

    public static string IgnoredRecoveryName(string leaf) => IgnoredRecoveryPrefix + RecoveredName(leaf);

    /// <summary>Removes one verified ignored entry, without following symlinks or opening its contents.</summary>
    public bool RemoveIgnoredChecked(string targetRel, string recoveryRel, FsIdentity expected)
    {
        Validate(targetRel);
        Validate(recoveryRel);
        if (!recoveryRel.AsSpan(0, recoveryRel.Length - Leaf(recoveryRel).Length).SequenceEqual(
                targetRel.AsSpan(0, targetRel.Length - Leaf(targetRel).Length)))
        {
            throw new ArgumentException("An ignored entry's recovery name must be in the same directory.", nameof(recoveryRel));
        }

        var native = Required;
        using var parent = OpenParent(native, targetRel, create: false, out var leaf);
        var fd = Fd(parent);
        var recovery = Leaf(recoveryRel);
        if (native.EntryIdentityAt(fd, leaf) != expected)
        {
            return false;
        }

        // The aside name is visible and unique. If the process stops after the rename, the only copy is already
        // recoverable under that name and cannot be mistaken for disposable adapter staging on restart.
        BeforeChange?.Invoke(targetRel);
        if (!native.TryRenameWithoutReplacement(fd, leaf, fd, recovery, out var renameError))
        {
            if (native.ExclusiveRenameUnsupported(renameError))
            {
                throw new NotSupportedException("This filesystem does not support an atomic rename without replacement.");
            }

            return renameError == Native.ENOENT ? false : throw native.Error("move aside ignored entry", targetRel, renameError);
        }

        var removed = false;
        try
        {
            AfterDisplace?.Invoke(targetRel);
            if (native.EntryIdentityAt(fd, recovery) is not { } displaced
                || (displaced with { Changed = expected.Changed }) != expected)
            {
                return false;
            }

            // The rename advances ctime. The descriptor-relative precheck covered its original value, and
            // the displaced check still compares the device, inode, type, link count, size and write time.
            removed = native.UnlinkAt(fd, recovery, expected.IsDirectory ? native.RemoveDir : 0) == 0;
            if (!removed)
            {
                var errno = Marshal.GetLastPInvokeError();
                if (errno != native.ENOTEMPTY && errno != Native.EEXIST && errno != Native.ENOENT)
                {
                    throw native.Error("delete ignored entry", targetRel, errno);
                }
            }

            return removed;
        }
        finally
        {
            // A new entry at the original name wins. The displaced entry remains visible at the recovery name.
            if (!removed && !native.TryRenameWithoutReplacement(fd, recovery, fd, leaf, out var restoreError)
                && restoreError != Native.EEXIST && restoreError != Native.ENOENT)
            {
                throw native.Error($"restore ignored entry from '{recovery}'", targetRel, restoreError);
            }
        }
    }

    /// <summary>Opens <paramref name="leaf"/> inside an open folder for reading, through the folder's descriptor.</summary>
    private static FileStream OpenAt(Native native, SafeFileHandle folder, string leaf)
    {
        var fd = native.OpenAt(Fd(folder), leaf, native.NoFollow | native.CloseOnExec, 0);
        if (fd < 0)
        {
            throw native.Error("open", leaf);
        }

        var handle = new SafeFileHandle(fd, ownsHandle: true);
        try
        {
            return new FileStream(handle, FileAccess.Read, 81920);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    /// <summary>The inode number and change time of an open file; (0, 0) where they cannot be read.</summary>
    public static (long Ino, long CTimeTicks) IdentityOf(SafeFileHandle handle) => Platform?.IdentityOf(handle) ?? (0, 0);

    /// <summary>What is at <paramref name="leaf"/> inside an open folder, read through the folder's descriptor.</summary>
    private static FsEntry? StatAt(Native native, SafeFileHandle folder, string leaf)
    {
        // Non-blocking so a pipe left at the name cannot hang the open; nothing is read through this descriptor.
        var fd = native.OpenAt(Fd(folder), leaf, native.NoFollow | native.CloseOnExec | native.NonBlock, 0);
        if (fd < 0)
        {
            var errno = Marshal.GetLastPInvokeError();
            return errno == Native.ENOENT ? null : new FsEntry(false, 0, 0, IsOther: true);
        }

        using var handle = new SafeFileHandle(fd, ownsHandle: true);
        var attributes = File.GetAttributes(handle);
        if (attributes.HasFlag(FileAttributes.Directory))
        {
            return new FsEntry(true, 0, 0);
        }

        // Anything else that is not a folder (a pipe, a device) reads as a file here; its length and time will not
        // match the entry the caller expected, so it is put back rather than treated as the mount's.
        var (ino, ctime) = native.IdentityOf(handle);
        return new FsEntry(false, RandomAccess.GetLength(handle), File.GetLastWriteTimeUtc(handle).Ticks, Ino: ino, CTimeTicks: ctime);
    }

    /// <summary>Puts a displaced entry back at its name, or under a visible recovered name when the name is taken.</summary>
    private void Restore(Native native, SafeFileHandle parent, string aside, string leaf, string targetRel)
    {
        if (native.TryRenameExclusive(Fd(parent), aside, Fd(parent), leaf, out _, () => Stat(targetRel) is not null))
        {
            return;
        }

        var recovered = RecoveredName(leaf);
        if (!native.TryRenameExclusive(Fd(parent), aside, Fd(parent), recovered, out var errno, () => false))
        {
            throw native.Error("recover", targetRel, errno);
        }
    }

    /// <summary>A visible name beside <paramref name="leaf"/> for content that could not go back to its own name.</summary>
    public static string RecoveredName(string leaf)
    {
        var dot = leaf.LastIndexOf('.');
        var (stem, extension) = dot <= 0 ? (leaf, string.Empty) : (leaf[..dot], leaf[dot..]);
        var tag = " (recovered " + Guid.NewGuid().ToString("N")[..8] + ")";
        var budget = 200 - tag.Length - extension.Length;
        return (stem.Length > budget ? stem[..Math.Max(1, budget)] : stem) + tag + extension;
    }

    /// <summary>The prefix of a name an entry of the user's is moved to while it is checked; see <see cref="AsideName"/>.</summary>
    public const string AsidePrefix = ".drive-tmp-aside-";

    /// <summary>
    /// A private name for an entry of the user's that is moved out of the way for a moment. Unlike the adapter's own
    /// staging files, what sits under such a name may be the only copy of something, so it is always journalled first
    /// and never deleted unrecognised.
    /// </summary>
    public static string AsideName() => AsidePrefix + Guid.NewGuid().ToString("N");

    private static string Leaf(string rel)
    {
        var slash = rel.LastIndexOf('/');
        return slash < 0 ? rel : rel[(slash + 1)..];
    }

    private static bool SameNameFolded(string a, string b) =>
        string.Equals(
            a.Normalize(System.Text.NormalizationForm.FormC), b.Normalize(System.Text.NormalizationForm.FormC), StringComparison.OrdinalIgnoreCase);

    /// <summary>Removes a file. False when nothing is there or the path cannot be reached without a link.</summary>
    public bool Unlink(string rel)
    {
        Validate(rel);
        var native = Required;
        SafeFileHandle parent;
        string leaf;
        try
        {
            parent = OpenParent(native, rel, create: false, out leaf);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or NotARealFolderException)
        {
            return false;
        }

        using (parent)
        {
            BeforeChange?.Invoke(rel);
            if (native.UnlinkAt(Fd(parent), leaf, 0) == 0)
            {
                return true;
            }

            var errno = Marshal.GetLastPInvokeError();
            return errno == Native.ENOENT ? false : throw native.Error("delete", rel, errno);
        }
    }

    /// <summary>
    /// Removes an empty folder. True when it was removed or was not there; false when it still has entries.
    /// </summary>
    public bool RemoveEmptyDirectory(string rel)
    {
        Validate(rel);
        var native = Required;
        SafeFileHandle parent;
        string leaf;
        try
        {
            parent = OpenParent(native, rel, create: false, out leaf);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or NotARealFolderException)
        {
            return true;
        }

        using (parent)
        {
            BeforeChange?.Invoke(rel);
            if (native.UnlinkAt(Fd(parent), leaf, native.RemoveDir) == 0)
            {
                return true;
            }

            var errno = Marshal.GetLastPInvokeError();
            if (errno == Native.ENOENT)
            {
                return true;
            }

            return errno == native.ENOTEMPTY || errno == Native.EEXIST ? false : throw native.Error("remove", rel, errno);
        }
    }

    // ---- descriptor walking ----

    private static int Fd(SafeFileHandle handle) => (int)handle.DangerousGetHandle();

    private SafeFileHandle OpenRoot(Native native)
    {
        var flags = native.Directory | native.CloseOnExec | (_followRootLink ? 0 : native.NoFollow);
        var fd = native.OpenAt(native.CurrentDirectory, Root, flags, 0);
        if (fd < 0)
        {
            var errno = Marshal.GetLastPInvokeError();
            throw errno == Native.ENOENT
                ? new DirectoryNotFoundException($"The mount folder '{Root}' does not exist.")
                : native.Error("open the mount folder", Root, errno);
        }

        var handle = new SafeFileHandle(fd, ownsHandle: true);
        if (_expectedRoot is { } expected && native.RootIdentity(handle) != expected)
        {
            handle.Dispose();
            throw new IOException($"The maintenance root '{Root}' changed.");
        }

        return handle;
    }

    private SafeFileHandle OpenParent(Native native, string rel, bool create, out string leaf)
    {
        var segments = rel.Split('/');
        leaf = segments[^1];
        var root = OpenRoot(native);
        if (segments.Length == 1)
        {
            return root;
        }

        using (root)
        {
            return Walk(native, root, rel, segments[..^1], create);
        }
    }

    /// <summary>Opens each folder in turn below <paramref name="start"/>, never following a link.</summary>
    private static SafeFileHandle Walk(Native native, SafeFileHandle start, string rel, string[] folders, bool create)
    {
        SafeFileHandle? current = null;
        try
        {
            foreach (var name in folders)
            {
                var at = current ?? start;
                var fd = native.OpenAt(Fd(at), name, native.Directory | native.NoFollow | native.CloseOnExec, 0);
                if (fd < 0)
                {
                    var errno = Marshal.GetLastPInvokeError();
                    if (errno == Native.ENOENT && create)
                    {
                        if (native.MkdirAt(Fd(at), name, 0x1FF) != 0 && Marshal.GetLastPInvokeError() != Native.EEXIST)
                        {
                            throw native.Error("create the folder", rel);
                        }

                        fd = native.OpenAt(Fd(at), name, native.Directory | native.NoFollow | native.CloseOnExec, 0);
                        errno = fd < 0 ? Marshal.GetLastPInvokeError() : 0;
                    }

                    if (fd < 0)
                    {
                        throw errno == Native.ENOENT
                            ? new DirectoryNotFoundException($"A folder on the way to '{rel}' does not exist.")
                            : errno == native.ELOOP || errno == Native.ENOTDIR
                                ? new NotARealFolderException(rel)
                                : native.Error("open a folder of", rel, errno);
                    }
                }

                current?.Dispose();
                current = new SafeFileHandle(fd, ownsHandle: true);
            }

            if (current is null)
            {
                // No folders to walk: hand back a second descriptor of the start so the caller can dispose both.
                var fd = native.OpenAt(Fd(start), ".", native.Directory | native.CloseOnExec, 0);
                if (fd < 0)
                {
                    throw native.Error("open", rel);
                }

                return new SafeFileHandle(fd, ownsHandle: true);
            }

            var result = current;
            current = null;
            return result;
        }
        finally
        {
            current?.Dispose();
        }
    }

    // ---- libc ----

    /// <summary>The libc calls and the constants that differ between Linux and macOS (and between Linux architectures).</summary>
    private sealed class Native
    {
        public const int ENOENT = 2;
        public const int EEXIST = 17;
        public const int ENOTDIR = 20;
        private const int EINVAL = 22;

        private readonly bool _mac;
        private readonly bool _appleArm64;

        private Native(bool mac, bool appleArm64)
        {
            _mac = mac;
            _appleArm64 = appleArm64;
        }

        public int CurrentDirectory { get; private init; }

        public int WriteOnly => 1;

        public int NonBlock { get; private init; }

        public int Create { get; private init; }

        public int Exclusive { get; private init; }

        public int NoFollow { get; private init; }

        public int Directory { get; private init; }

        public int CloseOnExec { get; private init; }

        public int RemoveDir { get; private init; }

        public int ELOOP { get; private init; }

        public int ENOTEMPTY { get; private init; }

        private int ENOTSUP { get; init; }

        private int ENOSYS { get; init; }

        public static Native? ForCurrentPlatform()
        {
            if (OperatingSystem.IsMacOS())
            {
                return new Native(mac: true, appleArm64: RuntimeInformation.ProcessArchitecture == Architecture.Arm64)
                {
                    CurrentDirectory = -2,
                    NonBlock = 0x4,
                    Create = 0x200,
                    Exclusive = 0x800,
                    NoFollow = 0x100,
                    Directory = 0x100000,
                    CloseOnExec = 0x1000000,
                    RemoveDir = 0x80,
                    ELOOP = 62,
                    ENOTEMPTY = 66,
                    ENOTSUP = 45,
                    ENOSYS = 78,
                };
            }

            if (OperatingSystem.IsLinux())
            {
                // arm and arm64 define O_DIRECTORY and O_NOFOLLOW differently from the generic values x64 uses.
                var arm = RuntimeInformation.ProcessArchitecture is Architecture.Arm64 or Architecture.Arm;
                return new Native(mac: false, appleArm64: false)
                {
                    CurrentDirectory = -100,
                    NonBlock = 0x800,
                    Create = 0x40,
                    Exclusive = 0x80,
                    NoFollow = arm ? 0x8000 : 0x20000,
                    Directory = arm ? 0x4000 : 0x10000,
                    CloseOnExec = 0x80000,
                    RemoveDir = 0x200,
                    ELOOP = 40,
                    ENOTEMPTY = 39,
                    ENOTSUP = 95,
                    ENOSYS = 38,
                };
            }

            return null;
        }

        public int OpenAt(int dirFd, string path, int flags, int mode) =>
            // openat is variadic. Apple's arm64 ABI passes variadic arguments on the stack, never in registers, so the
            // mode goes in as a ninth argument, after eight register-sized ones, which puts it where openat reads it.
            _appleArm64
                ? OpenAtApple(dirFd, path, flags, 0, 0, 0, 0, 0, mode)
                : OpenAtPlain(dirFd, path, flags, mode);

        public int MkdirAt(int dirFd, string path, uint mode) => MkdirAtNative(dirFd, path, mode);

        public int UnlinkAt(int dirFd, string path, int flags) => UnlinkAtNative(dirFd, path, flags);

        public int RenameAt(int fromFd, string from, int toFd, string to) => RenameAtNative(fromFd, from, toFd, to);

        /// <summary>
        /// Renames unless something is at the destination, atomically where the file system supports it. False with the
        /// errno when it did not rename (EEXIST when something is there, ENOENT when the source is not).
        /// </summary>
        public bool TryRenameWithoutReplacement(int fromFd, string from, int toFd, string to, out int errno)
        {
            var result = _mac
                ? RenameAtXNp(fromFd, from, toFd, to, 0x4 /* RENAME_EXCL */)
                : RenameAt2(fromFd, from, toFd, to, 0x1 /* RENAME_NOREPLACE */);
            errno = result == 0 ? 0 : Marshal.GetLastPInvokeError();
            return result == 0;
        }

        public bool ExclusiveRenameUnsupported(int errno) => errno == EINVAL || errno == ENOTSUP || errno == ENOSYS;

        public bool TryRenameExclusive(int fromFd, string from, int toFd, string to, out int errno, Func<bool> destinationExists)
        {
            if (TryRenameWithoutReplacement(fromFd, from, toFd, to, out errno))
            {
                return true;
            }

            if (!ExclusiveRenameUnsupported(errno))
            {
                return false;
            }

            // This file system cannot refuse an existing destination in a rename. A hard link can: it fails when the
            // name is taken, atomically, so a save that lands at the destination is never replaced. The old name goes
            // once the new one is in place.
            if (LinkAtNative(fromFd, from, toFd, to, 0) == 0)
            {
                if (UnlinkAtNative(fromFd, from, 0) != 0)
                {
                    errno = Marshal.GetLastPInvokeError();
                    UnlinkAtNative(toFd, to, 0);
                    return false;
                }

                errno = 0;
                return true;
            }

            errno = Marshal.GetLastPInvokeError();
            if (errno == EEXIST || errno == ENOENT)
            {
                return false;
            }

            // No hard links either (a folder, or a file system without them). A folder can only replace an empty
            // folder, never a file, so check-then-move loses nothing there; a file is refused rather than risked.
            if (!destinationExists() && IsFolderAt(fromFd, from) && RenameAtNative(fromFd, from, toFd, to) == 0)
            {
                errno = 0;
                return true;
            }

            errno = destinationExists() ? EEXIST : errno;
            return false;
        }

        private bool IsFolderAt(int dirFd, string name)
        {
            var fd = OpenAt(dirFd, name, Directory | NoFollow | CloseOnExec, 0);
            if (fd < 0)
            {
                return false;
            }

            using var handle = new SafeFileHandle(fd, ownsHandle: true);
            return true;
        }

        /// <summary>The inode number and change time of an open file, from fstat; (0, 0) when it cannot be read.</summary>
        public (long Ino, long CTimeTicks) IdentityOf(SafeFileHandle handle)
        {
            Span<byte> buffer = stackalloc byte[StatBufferBytes];
            var result = _mac ? (_appleArm64 ? FStatApple(Fd(handle), buffer) : FStatAppleX64(Fd(handle), buffer)) : FStatLinux(Fd(handle), buffer);
            return result == 0 ? Read(buffer) : (0, 0);
        }

        /// <summary>The same for a path, without following a link at its end (lstat). Read-only use.</summary>
        public (long Ino, long CTimeTicks) IdentityOfPath(string full)
        {
            Span<byte> buffer = stackalloc byte[StatBufferBytes];
            var result = _mac ? (_appleArm64 ? LStatApple(full, buffer) : LStatAppleX64(full, buffer)) : LStatLinux(full, buffer);
            return result == 0 ? Read(buffer) : (0, 0);
        }

        public FsIdentity? FollowedRootId(string full)
        {
            var fd = OpenAt(CurrentDirectory, full, Directory | CloseOnExec, 0);
            if (fd < 0)
            {
                return null;
            }

            using var handle = new SafeFileHandle(fd, ownsHandle: true);
            Span<byte> buffer = stackalloc byte[StatBufferBytes];
            return StatHandle(handle, buffer) == 0 ? ReadEntry(buffer) : null;
        }

        public (long Device, long Inode)? RootIdentity(SafeFileHandle handle)
        {
            Span<byte> buffer = stackalloc byte[StatBufferBytes];
            if (StatHandle(handle, buffer) != 0)
            {
                return null;
            }

            var identity = ReadEntry(buffer);
            return (identity.Device, identity.Inode);
        }

        private int StatHandle(SafeFileHandle handle, Span<byte> buffer) =>
            _mac ? (_appleArm64 ? FStatApple(Fd(handle), buffer) : FStatAppleX64(Fd(handle), buffer)) : FStatLinux(Fd(handle), buffer);

        public FsIdentity? EntryIdentityAt(int parent, string name)
        {
            Span<byte> buffer = stackalloc byte[StatBufferBytes];
            var result = _mac
                ? (_appleArm64 ? FStatAtApple(parent, name, buffer, 0x20) : FStatAtAppleX64(parent, name, buffer, 0x20))
                : FStatAtLinux(parent, name, buffer, 0x100);
            if (result == 0)
            {
                return ReadEntry(buffer);
            }

            var errno = Marshal.GetLastPInvokeError();
            return errno == ENOENT ? null : throw Error("inspect", name, errno);
        }

        public FsIdentity? EntryId(string full)
        {
            Span<byte> buffer = stackalloc byte[StatBufferBytes];
            var result = _mac ? (_appleArm64 ? LStatApple(full, buffer) : LStatAppleX64(full, buffer)) : LStatLinux(full, buffer);
            if (result != 0)
            {
                return null;
            }

            return ReadEntry(buffer);
        }

        private FsIdentity ReadEntry(ReadOnlySpan<byte> buffer)
        {
            // st_dev is a 32-bit value on Darwin and 64-bit on Linux.
            var (inode, changed) = Read(buffer);
            var linuxX64 = RuntimeInformation.ProcessArchitecture == Architecture.X64;
            var mode = _mac ? BitConverter.ToUInt16(buffer[4..]) : BitConverter.ToUInt32(buffer[(linuxX64 ? 24 : 16)..]);
            var links = _mac ? BitConverter.ToUInt16(buffer[6..])
                : linuxX64 ? BitConverter.ToInt64(buffer[16..]) : BitConverter.ToUInt32(buffer[20..]);
            return new FsIdentity(_mac ? BitConverter.ToInt32(buffer) : BitConverter.ToInt64(buffer),
                inode, changed, ReadTime(buffer, _mac ? 48 : 88), (int)(mode & 0xF000), links,
                BitConverter.ToInt64(buffer[(_mac ? 96 : 48)..]));
        }

        // struct stat: st_ino is at 8 on both. The change time is st_ctimespec at 64 on Darwin (64-bit inode layout) and
        // st_ctim at 104 on Linux (x86_64 and the generic arm64 layout alike), each seconds then nanoseconds.
        private (long Ino, long CTimeTicks) Read(ReadOnlySpan<byte> stat)
        {
            var ino = System.Buffers.Binary.BinaryPrimitives.ReadInt64LittleEndian(stat[8..]);
            return (ino, ReadTime(stat, _mac ? 64 : 104));
        }

        private static long ReadTime(ReadOnlySpan<byte> stat, int at)
        {
            var seconds = System.Buffers.Binary.BinaryPrimitives.ReadInt64LittleEndian(stat[at..]);
            var nanos = System.Buffers.Binary.BinaryPrimitives.ReadInt64LittleEndian(stat[(at + 8)..]);
            return DateTime.UnixEpoch.Ticks + (seconds * TimeSpan.TicksPerSecond) + (nanos / 100);
        }

        public IOException Error(string what, string rel) => Error(what, rel, Marshal.GetLastPInvokeError());

        public IOException Error(string what, string rel, int errno)
        {
            var reason = Marshal.GetPInvokeErrorMessage(errno);
            if (errno == ENOENT)
            {
                return new FileNotFoundException($"Could not {what} '{rel}': {reason}");
            }

            if (errno == ELOOP)
            {
                return new NotARealFolderException(rel);
            }

            return new IOException($"Could not {what} '{rel}': {reason} (errno {errno}).");
        }
    }

    [LibraryImport(Libc, EntryPoint = "openat", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int OpenAtPlain(int dirFd, string path, int flags, int mode);

    [LibraryImport(Libc, EntryPoint = "openat", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int OpenAtApple(int dirFd, string path, int flags, nint r3, nint r4, nint r5, nint r6, nint r7, nint mode);

    [LibraryImport(Libc, EntryPoint = "mkdirat", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int MkdirAtNative(int dirFd, string path, uint mode);

    [LibraryImport(Libc, EntryPoint = "unlinkat", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int UnlinkAtNative(int dirFd, string path, int flags);

    [LibraryImport(Libc, EntryPoint = "renameat", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int RenameAtNative(int fromFd, string from, int toFd, string to);

    // Larger than struct stat on every supported platform (144 bytes on Darwin and Linux x86_64, 128 on Linux arm64).
    private const int StatBufferBytes = 256;

    [LibraryImport(Libc, EntryPoint = "fstat", SetLastError = true)]
    private static partial int FStatApple(int fd, Span<byte> buffer);

    [LibraryImport(Libc, EntryPoint = "fstat$INODE64", SetLastError = true)]
    private static partial int FStatAppleX64(int fd, Span<byte> buffer);

    [LibraryImport(Libc, EntryPoint = "fstat", SetLastError = true)]
    private static partial int FStatLinux(int fd, Span<byte> buffer);

    [LibraryImport(Libc, EntryPoint = "fstatat", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int FStatAtApple(int fd, string path, Span<byte> buffer, int flags);

    [LibraryImport(Libc, EntryPoint = "fstatat$INODE64", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int FStatAtAppleX64(int fd, string path, Span<byte> buffer, int flags);

    [LibraryImport(Libc, EntryPoint = "fstatat", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int FStatAtLinux(int fd, string path, Span<byte> buffer, int flags);

    [LibraryImport(Libc, EntryPoint = "lstat", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int LStatApple(string path, Span<byte> buffer);

    [LibraryImport(Libc, EntryPoint = "lstat$INODE64", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int LStatAppleX64(string path, Span<byte> buffer);

    [LibraryImport(Libc, EntryPoint = "lstat", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int LStatLinux(string path, Span<byte> buffer);

    [LibraryImport(Libc, EntryPoint = "linkat", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int LinkAtNative(int fromFd, string from, int toFd, string to, int flags);

    [LibraryImport(Libc, EntryPoint = "renameatx_np", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int RenameAtXNp(int fromFd, string from, int toFd, string to, uint flags);

    [LibraryImport(Libc, EntryPoint = "renameat2", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int RenameAt2(int fromFd, string from, int toFd, string to, uint flags);
}
