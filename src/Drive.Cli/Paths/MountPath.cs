using Drive.Contracts;

namespace Drive.Cli.Paths;

/// <summary>
/// A <c>&lt;mount&gt;:/a/b/c</c> argument. The mount is a name or an id; the path is the folder and file
/// names to walk from the mount's root, and is empty for the root itself.
/// </summary>
internal sealed record MountPath(string Mount, IReadOnlyList<string> Segments)
{
    public bool IsRoot => Segments.Count == 0;

    /// <summary>Parses <paramref name="text"/>. With <paramref name="requirePath"/> the bare mount form is refused.</summary>
    public static MountPath Parse(string text, bool requirePath)
    {
        ArgumentNullException.ThrowIfNull(text);

        var (mount, path) = Split(text);
        if (path is null)
        {
            return requirePath
                ? throw new UsageException($"'{text}' needs a path inside the mount, like {mount}:/folder/file.")
                : Named(mount);
        }

        if (path.Length == 0)
        {
            return requirePath
                ? throw new UsageException($"'{text}' needs a path after the colon, like {mount}:/folder/file.")
                : Named(mount);
        }

        if (path[0] != '/')
        {
            throw new UsageException($"'{text}' is not a valid path. The path must start with '/', like {mount}:/folder/file.");
        }

        var segments = new List<string>();
        foreach (var segment in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            switch (segment)
            {
                case ".":
                    continue;
                case "..":
                    throw new UsageException($"'{text}' uses '..', which drive does not resolve. Give the full path from the mount's root.");
            }

            if (segment.Length > DriveLimits.NodeNameMaxLength)
            {
                throw new UsageException($"A name in '{text}' is longer than {DriveLimits.NodeNameMaxLength} characters.");
            }

            segments.Add(segment);
        }

        if (requirePath && segments.Count == 0)
        {
            throw new UsageException($"'{text}' is the mount's root; give a path inside it.");
        }

        return Named(mount, segments);
    }

    /// <summary>
    /// Whether <paramref name="text"/> is written in the colon form (<c>mount:/a</c>, <c>mount:</c>) or starts with the
    /// colon that says "a mount" (<c>:mount/a</c>), and so names a mount whatever else it could be read as.
    /// </summary>
    public static bool UsesColon(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var colon = text.IndexOf(':', StringComparison.Ordinal);
        var slash = text.IndexOf('/', StringComparison.Ordinal);
        return colon == 0
            || (colon > 0 && (slash < 0 || colon < slash))
            || text.Contains(":/", StringComparison.Ordinal)
            || text.EndsWith(':');
    }

    /// <summary>
    /// The mount and what follows it; the rest is null when only a mount was named. Three spellings mean the same:
    /// <c>mount:/a/b</c>, <c>mount/a/b</c> and <c>:mount/a/b</c>. The colon form is looked for first, wherever its
    /// <c>:/</c> (or closing colon) falls, because it is the only way to name a mount whose own name holds a slash.
    /// </summary>
    private static (string Mount, string? Path) Split(string text)
    {
        var colon = text.IndexOf(':', StringComparison.Ordinal);
        if (colon == 0)
        {
            // A leading colon only says "this is a mount", for where a local path could be meant instead.
            return Split(text[1..]);
        }

        var slash = text.IndexOf('/', StringComparison.Ordinal);
        if (colon > 0 && (slash < 0 || colon < slash))
        {
            return (text[..colon], text[(colon + 1)..]);
        }

        var marked = text.IndexOf(":/", StringComparison.Ordinal);
        if (marked < 0 && text.EndsWith(':'))
        {
            marked = text.Length - 1;
        }

        if (marked > 0)
        {
            return (text[..marked], text[(marked + 1)..]);
        }

        return slash < 0 ? (text, null) : (text[..slash], text[slash..]);
    }

    /// <summary>The path as typed back to the user: <c>mount:/a/b</c>.</summary>
    public override string ToString() => $"{Mount}:/{string.Join('/', Segments)}";

    public MountPath Parent() => Segments.Count == 0
        ? throw new InvalidOperationException("The root has no parent.")
        : this with { Segments = Segments.Take(Segments.Count - 1).ToList() };

    private static MountPath Named(string mount, IReadOnlyList<string>? segments = null)
    {
        if (string.IsNullOrWhiteSpace(mount))
        {
            throw new UsageException("The mount name before ':' is empty.");
        }

        return new MountPath(mount, segments ?? []);
    }
}
