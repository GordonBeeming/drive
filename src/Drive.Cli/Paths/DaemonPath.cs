using Drive.Cli.Paths;

namespace Drive.Cli;

/// <summary>
/// A path argument for a daemon command. The daemon takes either an absolute local path (it finds the mount
/// by where it is attached) or a path relative to a named mount. Users can write either, plus <c>~</c> and
/// paths relative to where they are standing.
/// </summary>
internal sealed record DaemonPath(string? Mount, string Path)
{
    /// <summary>Reads a path that can only be a local one, such as where a mount is attached.</summary>
    public static DaemonPath Parse(string text, string workingDirectory, string homeDirectory) =>
        Parse(text, workingDirectory, homeDirectory, []);

    /// <summary>
    /// Reads <paramref name="text"/>. A mount is looked for first: <c>name:/a</c> and <c>:name/a</c> always name one, and
    /// <c>name/a</c> does when <c>name</c> is one of <paramref name="attachedMounts"/>. Anything else is a local path,
    /// and <c>./name</c> is how to mean a local folder that shares a mount's name.
    /// </summary>
    public static DaemonPath Parse(string text, string workingDirectory, string homeDirectory, IReadOnlyCollection<string> attachedMounts)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        ArgumentNullException.ThrowIfNull(attachedMounts);

        if (text == "~" || text.StartsWith("~/", StringComparison.Ordinal))
        {
            return new DaemonPath(null, System.IO.Path.GetFullPath(System.IO.Path.Combine(homeDirectory, text.Length > 2 ? text[2..] : string.Empty)));
        }

        if (System.IO.Path.IsPathRooted(text))
        {
            return new DaemonPath(null, System.IO.Path.GetFullPath(text));
        }

        if (NamesAMount(text))
        {
            return InMount(MountPath.Parse(text, requirePath: false));
        }

        if (CouldNameAMount(text))
        {
            var slash = text.IndexOf('/', StringComparison.Ordinal);
            var first = slash < 0 ? text : text[..slash];
            if (Match(first, attachedMounts) is { } mount)
            {
                // The colon form, so a name that holds a slash of its own is not cut a second time.
                return InMount(MountPath.Parse(mount + ":" + (slash < 0 ? string.Empty : text[slash..]), requirePath: false));
            }
        }

        return new DaemonPath(null, System.IO.Path.GetFullPath(System.IO.Path.Combine(workingDirectory, text)));
    }

    /// <summary>
    /// True when <paramref name="text"/> is a mount or a local path depending on which mounts are attached, so the
    /// caller has to ask before it can read it.
    /// </summary>
    public static bool CouldNameAMount(string text)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        return text != "~" && !text.StartsWith("~/", StringComparison.Ordinal)
            && !System.IO.Path.IsPathRooted(text)
            && !NamesAMount(text)
            && text != "." && text != ".."
            && !text.StartsWith("./", StringComparison.Ordinal) && !text.StartsWith("../", StringComparison.Ordinal);
    }

    /// <summary>"name:/a/b" has its colon before any slash; "./a:b" is a file name that happens to contain one. ":name" starts with it.</summary>
    private static bool NamesAMount(string text)
    {
        var colon = text.IndexOf(':', StringComparison.Ordinal);
        var slash = text.IndexOf('/', StringComparison.Ordinal);
        return colon == 0 || (colon > 0 && (slash < 0 || colon < slash));
    }

    private static DaemonPath InMount(MountPath path) => new(path.Mount, string.Join('/', path.Segments));

    /// <summary>The attached mount a name means: the exact name, or else the only one that differs just in case.</summary>
    private static string? Match(string name, IReadOnlyCollection<string> attachedMounts)
    {
        if (attachedMounts.Contains(name, StringComparer.Ordinal))
        {
            return name;
        }

        var close = attachedMounts.Where(m => string.Equals(m, name, StringComparison.OrdinalIgnoreCase)).Distinct(StringComparer.Ordinal).ToList();
        return close.Count switch
        {
            0 => null,
            1 => close[0],
            _ => throw new UsageException(
                $"'{name}' could be any of these mounts: {string.Join(", ", close.Order(StringComparer.Ordinal))}. Type the name exactly, or './{name}' for a local folder."),
        };
    }
}
