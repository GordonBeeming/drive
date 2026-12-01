namespace Drive.Cli;

/// <summary>
/// Picks the path the service definition records for the <c>drive</c> binary. The definition has to
/// outlive the shell it was written from, so a path that a package manager or an app move will change
/// is replaced by a stable symlink to the same file when there is one.
/// </summary>
internal static class BinaryLocator
{
    private static readonly string[] StableLinkCandidates = ["/opt/homebrew/bin/drive", "/usr/local/bin/drive"];

    public static string Resolve(string? explicitPath, string? processPath, IReadOnlyList<string>? stableLinks = null)
    {
        var path = explicitPath ?? processPath;
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new ServiceInstallException("Cannot tell where the drive binary is. Pass --binary <path>.");
        }

        var full = Path.GetFullPath(path);
        if (!File.Exists(full))
        {
            throw new ServiceInstallException($"'{full}' does not exist.");
        }

        // `dotnet drive.dll` and the test host run under the dotnet muxer, which cannot be the service.
        if (string.Equals(Path.GetFileNameWithoutExtension(full), "dotnet", StringComparison.OrdinalIgnoreCase))
        {
            throw new ServiceInstallException("drive is running under the dotnet host. Install from the published drive binary, or pass --binary <path>.");
        }

        if (explicitPath is not null)
        {
            return full;
        }

        foreach (var candidate in stableLinks ?? StableLinkCandidates)
        {
            if (PointsAt(candidate, full))
            {
                return candidate;
            }
        }

        return full;
    }

    private static bool PointsAt(string link, string target)
    {
        try
        {
            if (!File.Exists(link))
            {
                return false;
            }

            var resolved = File.ResolveLinkTarget(link, returnFinalTarget: true)?.FullName ?? Path.GetFullPath(link);
            return string.Equals(resolved, target, StringComparison.Ordinal);
        }
        catch (IOException)
        {
            // A broken link or an unreadable directory just means this candidate is not usable.
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }
}
