using System.Security.Cryptography;
using System.Text;

namespace Drive.Sync.Control;

/// <summary>
/// Decides where a daemon's control socket lives. The server and every client call the same function with the same
/// state directory, so they always agree and no lookup file is needed.
/// </summary>
/// <remarks>
/// A Unix socket path must fit <c>sockaddr_un.sun_path</c>: 104 bytes on macOS and 108 on Linux, counting the
/// terminator. The preferred place is <c>&lt;state&gt;/control.sock</c>. When that is too long (a worktree or a
/// deep home folder) the socket goes in a per-user directory under the system temp location, in a file named from a
/// hash of the full state directory, so two state directories never share a socket.
/// </remarks>
public static class ControlSocketPath
{
    /// <summary>The socket's file name inside the state directory.</summary>
    public const string FileName = "control.sock";

    // The macOS limit is the smaller, 104 with the terminator; a few bytes of margin cover path rewriting by the OS.
    private const int MaxPathBytes = 100;

    private const UnixFileMode OwnerOnlyDirectory = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    /// <summary>The control socket path for <paramref name="stateDirectory"/>. Pure: creates and checks nothing.</summary>
    /// <exception cref="ControlSocketPathException">Neither candidate fits in a Unix socket path.</exception>
    public static string For(string stateDirectory) => Resolve(stateDirectory, Path.GetTempPath()).Path;

    /// <summary>The path the server binds, with its folder created and checked. Fails before anything else starts.</summary>
    /// <exception cref="ControlSocketPathException">The path cannot be used.</exception>
    public static string PrepareForServer(string stateDirectory) => PrepareForServer(stateDirectory, Path.GetTempPath());


    internal static string PrepareForServer(string stateDirectory, string tempRoot)
    {
        var resolved = Resolve(stateDirectory, tempRoot);
        if (resolved.IsFallback)
        {
            EnsureOwnerOnlyDirectory(Path.GetDirectoryName(resolved.Path)
                ?? throw new ControlSocketPathException($"The control socket path '{resolved.Path}' has no folder."), create: true);
        }

        return resolved.Path;
    }

    /// <summary>Checks a client may connect: a fallback socket folder must still be private to this user.</summary>
    /// <exception cref="ControlSocketPathException">The socket sits in a folder other users could write to.</exception>
    internal static void VerifyForClient(string stateDirectory, string tempRoot)
    {
        var resolved = Resolve(stateDirectory, tempRoot);
        if (resolved.IsFallback && Path.GetDirectoryName(resolved.Path) is { } folder && Directory.Exists(folder))
        {
            EnsureOwnerOnlyDirectory(folder, create: false);
        }
    }

    internal static (string Path, bool IsFallback) Resolve(string stateDirectory, string tempRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(stateDirectory);
        var state = Path.TrimEndingDirectorySeparator(Path.GetFullPath(stateDirectory));
        var preferred = Path.Combine(state, FileName);
        if (Fits(preferred))
        {
            return (preferred, false);
        }

        var digest = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(state)))[..16];
        var folder = Path.Combine(Path.TrimEndingDirectorySeparator(Path.GetFullPath(tempRoot)), "drive-" + SafeUserName());
        var fallback = Path.Combine(folder, digest + ".sock");
        if (Fits(fallback))
        {
            return (fallback, true);
        }

        throw new ControlSocketPathException(
            $"The control socket path for the state directory '{state}' does not fit a Unix socket "
            + $"(limit {MaxPathBytes} bytes): neither '{preferred}' nor '{fallback}' is short enough. "
            + "Use a shorter state directory or a shorter temp directory (TMPDIR).");
    }

    private static bool Fits(string path) => Encoding.UTF8.GetByteCount(path) <= MaxPathBytes;

    private static string SafeUserName()
    {
        var name = new string(Environment.UserName.Where(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_').ToArray());
        return name.Length == 0 ? "user" : name;
    }

    /// <summary>
    /// Makes sure <paramref name="folder"/> exists, is a real folder (not a link) and is accessible to its owner only.
    /// A folder planted by another user cannot pass: with mode 0700 nobody else can open it, so being able to open
    /// it at all means it is ours.
    /// </summary>
    private static void EnsureOwnerOnlyDirectory(string folder, bool create)
    {
        if (OperatingSystem.IsWindows())
        {
            if (create)
            {
                Directory.CreateDirectory(folder);
            }

            return;
        }

        var info = new DirectoryInfo(folder);
        if (!info.Exists)
        {
            if (!create)
            {
                return;
            }

            Directory.CreateDirectory(folder, OwnerOnlyDirectory);
            File.SetUnixFileMode(folder, OwnerOnlyDirectory);
        }

        info.Refresh();
        if (info.LinkTarget is not null)
        {
            throw new ControlSocketPathException($"The control socket folder '{folder}' is a link; refusing to use it.");
        }

        if (File.GetUnixFileMode(folder) != OwnerOnlyDirectory)
        {
            throw new ControlSocketPathException(
                $"The control socket folder '{folder}' is not private to this user (mode {File.GetUnixFileMode(folder)}); remove it and start again.");
        }

        try
        {
            using var probe = Directory.EnumerateFileSystemEntries(folder).GetEnumerator();
            probe.MoveNext();
        }
        catch (UnauthorizedAccessException ex)
        {
            throw new ControlSocketPathException($"The control socket folder '{folder}' belongs to another user.", ex);
        }
    }
}
