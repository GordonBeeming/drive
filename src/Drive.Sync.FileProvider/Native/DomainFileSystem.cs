using System.Runtime.InteropServices;

namespace Drive.Sync.FileProvider.Native;

/// <summary>What the adapter needs to know about a file or folder inside a domain's on-disk folder.</summary>
/// <param name="IsDirectory">True for a folder.</param>
/// <param name="Size">Logical size in bytes; a placeholder reports the size of the content it stands for.</param>
/// <param name="ModifiedTicks">Modification time in 100 ns ticks since the Unix epoch.</param>
/// <param name="IsDataless">True when the system holds no content for the file (a placeholder).</param>
public readonly record struct DomainFileInfo(bool IsDirectory, long Size, long ModifiedTicks, bool IsDataless);

/// <summary>Looks at the user-visible side of a domain. A seam so tests can stand in for the system.</summary>
public interface IDomainFileSystem
{
    /// <summary>Stats a path without following links. Null when nothing is there or it is not a file or folder.</summary>
    DomainFileInfo? Stat(string path);
}

/// <summary>
/// The macOS implementation. A dataless file is one whose <c>st_flags</c> carry <c>SF_DATALESS</c>: that is how
/// the system marks a File Provider placeholder, and no .NET API exposes it.
/// </summary>
public sealed partial class DarwinDomainFileSystem : IDomainFileSystem
{
    private const uint SfDataless = 0x40000000;
    private const ushort ModeTypeMask = 0xF000;
    private const ushort ModeDirectory = 0x4000;
    private const ushort ModeRegular = 0x8000;

    /// <inheritdoc />
    public DomainFileInfo? Stat(string path)
    {
        DarwinStat st;
        var rc = RuntimeInformation.ProcessArchitecture == Architecture.X64 ? LStatX64(path, out st) : LStat(path, out st);
        if (rc != 0)
        {
            return null;
        }

        var type = (ushort)(st.Mode & ModeTypeMask);
        if (type is not (ModeDirectory or ModeRegular))
        {
            return null;
        }

        var ticks = (st.MTimeSec * TimeSpan.TicksPerSecond) + (st.MTimeNsec / 100);
        return new DomainFileInfo(type == ModeDirectory, st.Size, ticks, (st.Flags & SfDataless) != 0);
    }

    [LibraryImport("libSystem", EntryPoint = "lstat", StringMarshalling = StringMarshalling.Utf8)]
    private static partial int LStat(string path, out DarwinStat st);

    [LibraryImport("libSystem", EntryPoint = "lstat$INODE64", StringMarshalling = StringMarshalling.Utf8)]
    private static partial int LStatX64(string path, out DarwinStat st);

    // struct stat as macOS lays it out with 64-bit inodes on both architectures.
    [StructLayout(LayoutKind.Sequential)]
    private struct DarwinStat
    {
        public int Dev;
        public ushort Mode;
        public ushort NLink;
        public ulong Ino;
        public uint Uid;
        public uint Gid;
        public int RDev;
        public long ATimeSec;
        public long ATimeNsec;
        public long MTimeSec;
        public long MTimeNsec;
        public long CTimeSec;
        public long CTimeNsec;
        public long BirthTimeSec;
        public long BirthTimeNsec;
        public long Size;
        public long Blocks;
        public int BlockSize;
        public uint Flags;
        public uint Gen;
        public int LSpare;
        public long QSpare0;
        public long QSpare1;
    }
}

/// <summary>A portable stand-in that never reports a placeholder; real files are always materialised.</summary>
public sealed class PlainDomainFileSystem : IDomainFileSystem
{
    /// <inheritdoc />
    public DomainFileInfo? Stat(string path)
    {
        try
        {
            FileSystemInfo info = Directory.Exists(path) ? new DirectoryInfo(path) : new FileInfo(path);
            if (!info.Exists || info.LinkTarget is not null)
            {
                return null;
            }

            var ticks = (info.LastWriteTimeUtc - DateTime.UnixEpoch).Ticks;
            return info is FileInfo file
                ? new DomainFileInfo(false, file.Length, ticks, false)
                : new DomainFileInfo(true, 0, ticks, false);
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }
}
