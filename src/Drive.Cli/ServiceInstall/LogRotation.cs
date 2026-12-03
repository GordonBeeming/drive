namespace Drive.Cli;

/// <summary>
/// Size-based rotation for the service log. launchd holds the log open while the service runs, so
/// rotation happens only when the service is about to be (re)started: the full file becomes
/// <c>.1</c>, the old <c>.1</c> becomes <c>.2</c>, and so on, dropping the oldest.
/// </summary>
internal static class LogRotation
{
    public const long DefaultMaxBytes = 5 * 1024 * 1024;
    public const int DefaultKeep = 3;

    /// <summary>Rotates <paramref name="path"/> when it is at least <paramref name="maxBytes"/>. Returns whether it did.</summary>
    public static bool RotateIfNeeded(string path, long maxBytes = DefaultMaxBytes, int keep = DefaultKeep)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(keep, 1);

        var info = new FileInfo(path);
        if (!info.Exists || info.Length < maxBytes)
        {
            return false;
        }

        File.Delete($"{path}.{keep}");
        for (var generation = keep - 1; generation >= 1; generation--)
        {
            var from = $"{path}.{generation}";
            if (File.Exists(from))
            {
                File.Move(from, $"{path}.{generation + 1}");
            }
        }

        File.Move(path, $"{path}.1");
        return true;
    }

    /// <summary>
    /// Rotates a log that a running process still has open. launchd holds the file append-only, so renaming it
    /// would send later output to the renamed file; instead the content is copied to <c>.1</c> (older
    /// generations shift up) and the file is truncated in place, after which writes continue at its new end.
    /// A few lines written between the copy and the truncate can be lost, which is the price of not stopping the service.
    /// </summary>
    public static bool CopyTruncateIfNeeded(string path, long maxBytes = DefaultMaxBytes, int keep = DefaultKeep)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(keep, 1);

        var info = new FileInfo(path);
        if (!info.Exists || info.Length < maxBytes)
        {
            return false;
        }

        File.Delete($"{path}.{keep}");
        for (var generation = keep - 1; generation >= 1; generation--)
        {
            var from = $"{path}.{generation}";
            if (File.Exists(from))
            {
                File.Move(from, $"{path}.{generation + 1}");
            }
        }

        using var source = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
        var copyOptions = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows())
        {
            copyOptions.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        using (var copy = new FileStream($"{path}.1", copyOptions))
        {
            source.CopyTo(copy);
        }

        source.SetLength(0);
        return true;
    }
}
