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

    /// <summary>
    /// Reads a path where a folder on this machine is expected, such as where a mount is attached. A text written as a
    /// mount path (<c>name:/a</c>, <c>:name</c>) is still returned as one, so the caller can refuse it by name.
    /// </summary>
    public static DaemonPath Parse(string text, string workingDirectory, string homeDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        if (Local(text, workingDirectory, homeDirectory) is { } local)
        {
            return local;
        }

        var colon = text.IndexOf(':', StringComparison.Ordinal);
        var slash = text.IndexOf('/', StringComparison.Ordinal);
        return colon == 0 || (colon > 0 && (slash < 0 || colon < slash))
            ? InMount(MountPath.Parse(text, requirePath: false), [])
            : new DaemonPath(null, System.IO.Path.GetFullPath(System.IO.Path.Combine(workingDirectory, text)));
    }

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

        if (Local(text, workingDirectory, homeDirectory) is { } local)
        {
            return local;
        }

        if (MountPath.UsesColon(text))
        {
            return InMount(MountPath.Parse(text, requirePath: false), attachedMounts);
        }

        if (Leading(text, attachedMounts) is { } mount)
        {
            // The colon form, so a name that holds a slash of its own is not cut a second time.
            var inside = MountPath.Parse(mount.Name + ":" + text[mount.Name.Length..], requirePath: false);
            return new DaemonPath(mount.Id, string.Join('/', inside.Segments));
        }

        return new DaemonPath(null, System.IO.Path.GetFullPath(System.IO.Path.Combine(workingDirectory, text)));
    }

    /// <summary>
    /// True when reading <paramref name="text"/> takes knowing which mounts are attached: everything except a path that
    /// says it is local (<c>/a</c>, <c>~/a</c>, <c>./a</c>, <c>../a</c>).
    /// </summary>
    public static bool NeedsAttachedMounts(string text)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        return !SaysLocal(text);
    }

    private static bool SaysLocal(string text) =>
        text == "~" || text.StartsWith("~/", StringComparison.Ordinal)
        || System.IO.Path.IsPathRooted(text)
        || text == "." || text == ".."
        || text.StartsWith("./", StringComparison.Ordinal) || text.StartsWith("../", StringComparison.Ordinal);

    private static DaemonPath? Local(string text, string workingDirectory, string homeDirectory)
    {
        if (!SaysLocal(text))
        {
            return null;
        }

        if (text == "~" || text.StartsWith("~/", StringComparison.Ordinal))
        {
            return new DaemonPath(null, System.IO.Path.GetFullPath(System.IO.Path.Combine(homeDirectory, text.Length > 2 ? text[2..] : string.Empty)));
        }

        return new DaemonPath(null, System.IO.Path.GetFullPath(System.IO.Path.Combine(workingDirectory, text)));
    }

    /// <summary>A mount named outright. When it is attached here it is sent by its id; otherwise as it was typed, for the service to answer.</summary>
    private static DaemonPath InMount(MountPath path, IReadOnlyCollection<Attached> attachedMounts)
    {
        var named = Choose(path.Mount, attachedMounts.Where(m => string.Equals(m.Name, path.Mount, StringComparison.OrdinalIgnoreCase)).ToList());
        return new DaemonPath(named?.Id ?? path.Mount, string.Join('/', path.Segments));
    }

    /// <summary>
    /// The attached mount a text starts with: the whole text or everything before one of its slashes. The longest name
    /// wins, so a mount named <c>team/work</c> is found before one named <c>team</c>.
    /// </summary>
    private static Attached? Leading(string text, IReadOnlyCollection<Attached> attachedMounts)
    {
        var leading = attachedMounts
            .Where(m => m.Name.Length > 0
                && text.StartsWith(m.Name, StringComparison.OrdinalIgnoreCase)
                && (text.Length == m.Name.Length || text[m.Name.Length] == '/'))
            .ToList();
        if (leading.Count == 0)
        {
            return null;
        }

        var longest = leading.Max(m => m.Name.Length);
        return Choose(text[..longest], leading.Where(m => m.Name.Length == longest).ToList());
    }

    /// <summary>
    /// One of several mounts whose names match <paramref name="typed"/> ignoring case: the one spelled exactly so, or
    /// else the only one there is. A choice that is still open is refused, with the ids that settle it.
    /// </summary>
    private static Attached? Choose(string typed, IReadOnlyList<Attached> candidates)
    {
        if (candidates.Count == 0)
        {
            return null;
        }

        var exact = candidates.Where(m => string.Equals(m.Name, typed, StringComparison.Ordinal)).ToList();
        var from = exact.Count > 0 ? exact : candidates;
        return from.Count == 1
            ? from[0]
            : throw new UsageException(
                $"'{typed}' could be any of these mounts: {string.Join(", ", from.Select(m => $"{m.Name} ({m.Id})").Order(StringComparer.Ordinal))}. "
                + "Type the name exactly or use the id, or start with './' for a local folder.");
    }
}
