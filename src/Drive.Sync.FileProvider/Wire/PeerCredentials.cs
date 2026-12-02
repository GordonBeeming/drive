using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace Drive.Sync.FileProvider.Wire;

/// <summary>
/// Who is on the other end of a Unix socket. The sockets sit in a folder only this user can open, which is the main
/// guard; checking the peer's user id as well means a socket left reachable by a wrong folder mode or a shared group
/// container still only serves this user's own processes.
/// </summary>
internal static partial class PeerCredentials
{
    [LibraryImport("libc", EntryPoint = "getpeereid", SetLastError = true)]
    private static partial int GetPeerEid(int socket, out uint euid, out uint egid);

    [LibraryImport("libc", EntryPoint = "geteuid")]
    private static partial uint GetEuid();

    /// <summary>True when the connected peer runs as the same user as this process.</summary>
    public static bool IsSameUser(Socket socket)
    {
        if (!OperatingSystem.IsMacOS() && !OperatingSystem.IsLinux())
        {
            return true;
        }

        try
        {
            var handle = (int)socket.Handle;
            return GetPeerEid(handle, out var peer, out _) == 0 && peer == GetEuid();
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or ObjectDisposedException)
        {
            // Without the call there is no answer to give; refusing is the safe one.
            return false;
        }
    }
}
