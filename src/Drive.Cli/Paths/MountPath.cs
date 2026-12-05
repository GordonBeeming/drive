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

        var colon = text.IndexOf(':', StringComparison.Ordinal);
        if (colon < 0)
        {
            if (requirePath)
            {
                throw new UsageException($"'{text}' needs a path inside the mount, like {text}:/folder/file.");
            }

            return Named(text);
        }

        var mount = text[..colon];
        var path = text[(colon + 1)..];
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
