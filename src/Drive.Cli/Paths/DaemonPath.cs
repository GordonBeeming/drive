using Drive.Cli.Paths;

namespace Drive.Cli;

/// <summary>
/// A path argument for a daemon command. The daemon takes either an absolute local path (it finds the mount
/// by where it is attached) or a path relative to a named mount. Users can write either, plus <c>~</c> and
/// paths relative to where they are standing.
/// </summary>
internal sealed record DaemonPath(string? Mount, string Path)
{
    public static DaemonPath Parse(string text, string workingDirectory, string homeDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(text);

        if (text == "~" || text.StartsWith("~/", StringComparison.Ordinal))
        {
            return new DaemonPath(null, System.IO.Path.GetFullPath(System.IO.Path.Combine(homeDirectory, text.Length > 2 ? text[2..] : string.Empty)));
        }

        if (System.IO.Path.IsPathRooted(text))
        {
            return new DaemonPath(null, System.IO.Path.GetFullPath(text));
        }

        // "name:/a/b" has its colon before any slash; "./a:b" is a file name that happens to contain one.
        var colon = text.IndexOf(':', StringComparison.Ordinal);
        var slash = text.IndexOf('/', StringComparison.Ordinal);
        if (colon > 0 && (slash < 0 || colon < slash))
        {
            var mountPath = MountPath.Parse(text, requirePath: false);
            return new DaemonPath(mountPath.Mount, string.Join('/', mountPath.Segments));
        }

        return new DaemonPath(null, System.IO.Path.GetFullPath(System.IO.Path.Combine(workingDirectory, text)));
    }
}
