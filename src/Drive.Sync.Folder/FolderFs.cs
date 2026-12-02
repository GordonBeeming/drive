using System.Reflection;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Drive.Sync.Folder;

/// <summary>What is at a path, read without following a symbolic link anywhere on the way.</summary>
/// <param name="IsFolder">A real folder rather than a file.</param>
/// <param name="Length">The file's length; 0 for a folder.</param>
/// <param name="MTimeTicks">The last write time, UTC ticks.</param>
internal readonly record struct FsEntry(bool IsFolder, long Length, long MTimeTicks);

/// <summary>Raised when reaching a path would mean passing through something that is not a real folder.</summary>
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
/// again. Windows has no descriptor-relative calls in .NET, so there the same checks run on paths just before acting.
/// </remarks>
internal sealed partial class FolderFs
{
    private const string Libc = "libc";

    private static readonly Native? Platform = Native.ForCurrentPlatform();

    static FolderFs()
    {
        if (Platform is not null)
        {
            // "libc" is resolved from the process itself: every .NET host on Linux and macOS has it loaded, and the
            // file name differs between them (libc.so.6, libSystem.dylib).
            NativeLibrary.SetDllImportResolver(typeof(FolderFs).Assembly, ResolveLibc);
        }
    }

    public FolderFs(string root)
    {
        Root = root;
    }

    /// <summary>The mount root, absolute, without a trailing separator.</summary>
    public string Root { get; }

    /// <summary>
    /// Called with the mount-relative path after the folders leading to it have been opened and before the change is
    /// made. Tests use it to swap a folder for a link at the worst moment.
    /// </summary>
    internal Action<string>? BeforeChange { get; set; }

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

        return new FsEntry(false, file.Length, file.LastWriteTimeUtc.Ticks);
    }

    /// <summary>Creates the folder at <paramref name="rel"/> and any missing folders above it.</summary>
    public void CreateDirectory(string rel)
    {
        if (rel.Length == 0)
        {
            return;
        }

        Validate(rel);
        if (Platform is { } native)
        {
            using var root = OpenRoot(native);
            using var folder = Walk(native, root, rel, rel.Split('/'), create: true);
            return;
        }

        VerifyChain(rel, includeLeaf: true);
        Directory.CreateDirectory(FullPath(rel));
    }

    /// <summary>Creates a new file that must not exist yet, creating its parent folders. Fails if anything is there.</summary>
    public SafeFileHandle CreateNew(string rel)
    {
        Validate(rel);
        if (Platform is { } native)
        {
            using var parent = OpenParent(native, rel, create: true, out var leaf);
            BeforeChange?.Invoke(rel);
            var fd = native.OpenAt(Fd(parent), leaf, native.WriteOnly | native.Create | native.Exclusive | native.NoFollow | native.CloseOnExec, 0x1B6);
            if (fd < 0)
            {
                throw native.Error("create", rel);
            }

            return new SafeFileHandle(fd, ownsHandle: true);
        }

        VerifyChain(rel, includeLeaf: false);
        Directory.CreateDirectory(Path.GetDirectoryName(FullPath(rel)) ?? Root);
        BeforeChange?.Invoke(rel);
        return File.OpenHandle(FullPath(rel), FileMode.CreateNew, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
    }

    /// <summary>Opens an existing file for reading. The file itself must not be a link either.</summary>
    public SafeFileHandle OpenRead(string rel)
    {
        Validate(rel);
        if (Platform is { } native)
        {
            using var parent = OpenParent(native, rel, create: false, out var leaf);
            // Opened blocking: .NET treats a descriptor with O_NONBLOCK as asynchronous and reads it differently.
            var fd = native.OpenAt(Fd(parent), leaf, native.NoFollow | native.CloseOnExec, 0);
            if (fd < 0)
            {
                throw native.Error("open", rel);
            }

            return new SafeFileHandle(fd, ownsHandle: true);
        }

        VerifyChain(rel, includeLeaf: true);
        return File.OpenHandle(FullPath(rel), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
    }

    /// <summary>
    /// Moves <paramref name="fromRel"/> to <paramref name="toRel"/>, creating the destination's parent folders. With
    /// <paramref name="replace"/> an existing file at the destination is replaced atomically; without it the move fails
    /// when anything is there.
    /// </summary>
    public void Rename(string fromRel, string toRel, bool replace)
    {
        Validate(fromRel);
        Validate(toRel);
        if (Platform is { } native)
        {
            using var fromParent = OpenParent(native, fromRel, create: false, out var fromLeaf);
            using var toParent = OpenParent(native, toRel, create: true, out var toLeaf);
            BeforeChange?.Invoke(fromRel);
            if (replace)
            {
                if (native.RenameAt(Fd(fromParent), fromLeaf, Fd(toParent), toLeaf) != 0)
                {
                    throw native.Error("rename", fromRel);
                }

                return;
            }

            if (SameNameFolded(fromRel, toRel))
            {
                // A change of case or normalisation only: on a file system that folds names the destination "exists"
                // because it is the source, so an exclusive rename would refuse the very change asked for.
                if (native.RenameAt(Fd(fromParent), fromLeaf, Fd(toParent), toLeaf) != 0)
                {
                    throw native.Error("rename", fromRel);
                }

                return;
            }

            native.RenameExclusive(Fd(fromParent), fromLeaf, Fd(toParent), toLeaf, fromRel, () => Stat(toRel) is not null);
            return;
        }

        VerifyChain(fromRel, includeLeaf: true);
        VerifyChain(toRel, includeLeaf: false);
        Directory.CreateDirectory(Path.GetDirectoryName(FullPath(toRel)) ?? Root);
        BeforeChange?.Invoke(fromRel);
        var from = FullPath(fromRel);
        if (Directory.Exists(from))
        {
            Directory.Move(from, FullPath(toRel));
        }
        else
        {
            File.Move(from, FullPath(toRel), replace);
        }
    }

    private static bool SameNameFolded(string a, string b) =>
        string.Equals(
            a.Normalize(System.Text.NormalizationForm.FormC), b.Normalize(System.Text.NormalizationForm.FormC), StringComparison.OrdinalIgnoreCase);

    /// <summary>Removes a file. False when nothing is there or the path cannot be reached without a link.</summary>
    public bool Unlink(string rel)
    {
        Validate(rel);
        if (Platform is { } native)
        {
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

        if (!TryVerifyChain(rel))
        {
            return false;
        }

        var full = FullPath(rel);
        if (!File.Exists(full))
        {
            return false;
        }

        BeforeChange?.Invoke(rel);
        File.Delete(full);
        return true;
    }

    /// <summary>
    /// Removes an empty folder. True when it was removed or was not there; false when it still has entries.
    /// </summary>
    public bool RemoveEmptyDirectory(string rel)
    {
        Validate(rel);
        if (Platform is { } native)
        {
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

        if (!TryVerifyChain(rel))
        {
            return true;
        }

        var full = FullPath(rel);
        if (!Directory.Exists(full))
        {
            return true;
        }

        if (Directory.EnumerateFileSystemEntries(full).Any())
        {
            return false;
        }

        BeforeChange?.Invoke(rel);
        Directory.Delete(full);
        return true;
    }

    // ---- descriptor walking ----

    private static int Fd(SafeFileHandle handle) => (int)handle.DangerousGetHandle();

    private SafeFileHandle OpenRoot(Native native)
    {
        var fd = native.OpenAt(native.CurrentDirectory, Root, native.Directory | native.CloseOnExec, 0);
        if (fd < 0)
        {
            var errno = Marshal.GetLastPInvokeError();
            throw errno == Native.ENOENT
                ? new DirectoryNotFoundException($"The mount folder '{Root}' does not exist.")
                : native.Error("open the mount folder", Root, errno);
        }

        return new SafeFileHandle(fd, ownsHandle: true);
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

    // ---- the path-based fallback (Windows) ----

    private void VerifyChain(string rel, bool includeLeaf)
    {
        if (!TryVerifyChain(rel, includeLeaf))
        {
            throw new NotARealFolderException(rel);
        }
    }

    private bool TryVerifyChain(string rel, bool includeLeaf = false)
    {
        var segments = rel.Split('/');
        var current = Root;
        var count = includeLeaf ? segments.Length : segments.Length - 1;
        for (var i = 0; i < count; i++)
        {
            current = Path.Combine(current, segments[i]);
            var info = new FileInfo(current);
            if (info.LinkTarget is not null)
            {
                return false;
            }

            if (i < segments.Length - 1 && File.Exists(current))
            {
                return false;
            }
        }

        return true;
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

        /// <summary>Renames unless something is at the destination, atomically where the file system supports it.</summary>
        public void RenameExclusive(int fromFd, string from, int toFd, string to, string rel, Func<bool> destinationExists)
        {
            var result = _mac
                ? RenameAtXNp(fromFd, from, toFd, to, 0x4 /* RENAME_EXCL */)
                : RenameAt2(fromFd, from, toFd, to, 0x1 /* RENAME_NOREPLACE */);
            if (result == 0)
            {
                return;
            }

            var errno = Marshal.GetLastPInvokeError();
            if (errno != EINVAL && errno != ENOTSUP && errno != ENOSYS)
            {
                throw Error("move", rel, errno);
            }

            // This file system cannot refuse an existing destination by itself; check, then move.
            if (destinationExists())
            {
                throw new IOException($"Cannot move '{rel}': something is already at the destination.");
            }

            if (RenameAtNative(fromFd, from, toFd, to) != 0)
            {
                throw Error("move", rel);
            }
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

    [LibraryImport(Libc, EntryPoint = "renameatx_np", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int RenameAtXNp(int fromFd, string from, int toFd, string to, uint flags);

    [LibraryImport(Libc, EntryPoint = "renameat2", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int RenameAt2(int fromFd, string from, int toFd, string to, uint flags);
}
