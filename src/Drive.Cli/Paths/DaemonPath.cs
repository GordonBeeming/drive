using Drive.Cli.Paths;

namespace Drive.Cli;

/// <summary>
/// A path argument for a daemon command. The daemon takes either an absolute local path (it finds the mount
/// by where it is attached) or a path relative to a named mount. Users can write either, plus <c>~</c> and
/// paths relative to where they are standing.
/// </summary>
internal sealed record DaemonPath(string? Mount, string Path)
{
    /// <summary>A mount attached on this machine: the name a person types and the id that says which one is meant.</summary>
    internal readonly record struct Attached(string Name, string Id);

    /// <summary>Reads a path that can only be a local one, such as where a mount is attached.</summary>
    public static DaemonPath Parse(string text, string workingDirectory, string homeDirectory) =>
        Parse(text, workingDirectory, homeDirectory, []);

    /// <summary>
    /// Reads <paramref name="text"/>. A mount is looked for first: <c>name:/a</c> and <c>:name/a</c> always name one, and
    /// <c>name/a</c> does when <c>name</c> is one of <paramref name="attachedMounts"/>. Anything else is a local path,
    /// and <c>./name</c> is how to mean a local folder that shares a mount's name. A mount found among the attached
    /// ones is returned by its id, because names are matched more loosely by the service than they are here.
    /// </summary>
    public static DaemonPath Parse(string text, string workingDirectory, string homeDirectory, IReadOnlyCollection<Attached> attachedMounts)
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

        if (CouldNameAMount(text) && Match(text, attachedMounts) is { } mount)
        {
            // The colon form, so a name that holds a slash of its own is not cut a second time.
            var inside = MountPath.Parse(mount.Name + ":" + text[mount.Name.Length..], requirePath: false);
            return new DaemonPath(mount.Id, string.Join('/', inside.Segments));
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

    /// <summary>
    /// The attached mount a text starts with: the whole text or everything before one of its slashes. The longest name
    /// wins, so a mount named <c>team/work</c> is found before one named <c>team</c>. An exact name wins over one that
    /// differs in case, and a choice that is still open is refused.
    /// </summary>
    private static Attached? Match(string text, IReadOnlyCollection<Attached> attachedMounts)
    {
        bool Leads(Attached mount, StringComparison comparison) =>
            text.StartsWith(mount.Name, comparison) && (text.Length == mount.Name.Length || text[mount.Name.Length] == '/');

        foreach (var comparison in new[] { StringComparison.Ordinal, StringComparison.OrdinalIgnoreCase })
        {
            var found = attachedMounts.Where(m => m.Name.Length > 0 && Leads(m, comparison)).ToList();
            if (found.Count == 0)
            {
                continue;
            }

            var longest = found.Max(m => m.Name.Length);
            var best = found.Where(m => m.Name.Length == longest).ToList();
            return best.Count == 1
                ? best[0]
                : throw new UsageException(
                    $"'{text}' could be any of these mounts: {string.Join(", ", best.Select(m => $"{m.Name} ({m.Id})").Order(StringComparer.Ordinal))}. "
                    + "Type the name exactly or use the id, or start with './' for a local folder.");
        }

        return null;
    }
}
