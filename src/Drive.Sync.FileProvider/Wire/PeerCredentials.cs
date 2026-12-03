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

    private const int SolSocket = 1;
    private const int SoPeerCred = 17;
    private const int SolLocal = 0;
    private const int LocalPeerPid = 0x002;

    /// <summary>True when the connected peer runs as the same user as this process.</summary>
    public static bool IsSameUser(Socket socket)
    {
        try
        {
            if (OperatingSystem.IsMacOS())
            {
                return GetPeerEid((int)socket.Handle, out var peer, out _) == 0 && peer == GetEuid();
            }

            if (OperatingSystem.IsLinux())
            {
                return PeerCredOf(socket) is { } cred && cred.Uid == GetEuid();
            }

            return true;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or ObjectDisposedException or SocketException)
        {
            // Without the call there is no answer to give; refusing is the safe one.
            return false;
        }
    }

    /// <summary>The process id of the connected peer, or null when the platform cannot say.</summary>
    public static int? ProcessId(Socket socket)
    {
        try
        {
            if (OperatingSystem.IsMacOS())
            {
                Span<byte> pid = stackalloc byte[sizeof(int)];
                return socket.GetRawSocketOption(SolLocal, LocalPeerPid, pid) == pid.Length ? BitConverter.ToInt32(pid) : null;
            }

            if (OperatingSystem.IsLinux())
            {
                return PeerCredOf(socket)?.Pid;
            }
        }
        catch (Exception ex) when (ex is ObjectDisposedException or SocketException)
        {
            return null;
        }

        return null;
    }

    /// <summary>The kernel's record of who connected, as <c>struct ucred</c> (process, user, group).</summary>
    private static (int Pid, uint Uid)? PeerCredOf(Socket socket)
    {
        Span<byte> cred = stackalloc byte[12];
        if (socket.GetRawSocketOption(SolSocket, SoPeerCred, cred) < cred.Length)
        {
            return null;
        }

        return (BitConverter.ToInt32(cred[..4]), BitConverter.ToUInt32(cred[4..8]));
    }
}
