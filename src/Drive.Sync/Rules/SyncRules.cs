namespace Drive.Sync.Rules;

/// <summary>
/// The pull and eviction rules of one attachment. As a request, a null member means "leave unchanged"; as a
/// response every member is set.
/// </summary>
/// <param name="RootMarkers">File or folder name patterns that mark a project root.</param>
/// <param name="IgnoreGlobs">Patterns for paths that are never uploaded, pulled or touched.</param>
/// <param name="ColdAfterDays">Clean files not accessed for this many days go back to placeholders.</param>
public sealed record RuleSet(
    IReadOnlyList<string>? RootMarkers = null,
    IReadOnlyList<string>? IgnoreGlobs = null,
    int? ColdAfterDays = null)
{
    /// <summary>The defaults a new attachment starts with.</summary>
    public static RuleSet Defaults { get; } = new(
        [".git", "*.sln", "*.slnx", "package.json"],
        ["node_modules", "bin", "obj", ".DS_Store"],
        30);

    /// <summary>Returns this set with the members <paramref name="update"/> sets laid over it.</summary>
    public RuleSet Merge(RuleSet update)
    {
        ArgumentNullException.ThrowIfNull(update);
        return new RuleSet(
            update.RootMarkers ?? RootMarkers,
            update.IgnoreGlobs ?? IgnoreGlobs,
            update.ColdAfterDays ?? ColdAfterDays);
    }

    /// <summary>Fills every member that is null from <see cref="Defaults"/>.</summary>
    public RuleSet WithDefaults() => Defaults.Merge(this);
}

/// <summary>
/// Matches paths against a <see cref="RuleSet"/>. A pattern without '/' is matched against each path segment, so
/// <c>node_modules</c> ignores that folder at any depth. A pattern with '/' is matched against the whole
/// mount-relative path. '*' matches any run of characters except '/', '**' any run including '/', '?' one character.
/// </summary>
public sealed class RuleMatcher
{
    private readonly string[] _segmentIgnores;
    private readonly string[] _pathIgnores;
    private readonly string[] _markers;

    /// <summary>Builds a matcher for a fully populated rule set.</summary>
    public RuleMatcher(RuleSet rules)
    {
        ArgumentNullException.ThrowIfNull(rules);
        var ignores = rules.IgnoreGlobs ?? [];
        _segmentIgnores = ignores.Where(g => !g.Contains('/', StringComparison.Ordinal)).ToArray();
        _pathIgnores = ignores.Where(g => g.Contains('/', StringComparison.Ordinal)).Select(g => g.Trim('/')).ToArray();
        _markers = (rules.RootMarkers ?? []).ToArray();
        ColdAfter = TimeSpan.FromDays(Math.Max(0, rules.ColdAfterDays ?? RuleSet.Defaults.ColdAfterDays!.Value));
    }

    /// <summary>How long a clean file may go unaccessed before it is evicted.</summary>
    public TimeSpan ColdAfter { get; }

    /// <summary>Whether the path, or any folder above it, is ignored.</summary>
    public bool IsIgnored(string path)
    {
        if (path.Length == 0)
        {
            return false;
        }

        if (_segmentIgnores.Length > 0)
        {
            foreach (var segment in path.Split('/'))
            {
                foreach (var glob in _segmentIgnores)
                {
                    if (GlobMatches(glob, segment))
                    {
                        return true;
                    }
                }
            }
        }

        foreach (var glob in _pathIgnores)
        {
            var current = path;
            while (true)
            {
                if (GlobMatches(glob, current))
                {
                    return true;
                }

                var slash = current.LastIndexOf('/');
                if (slash < 0)
                {
                    break;
                }

                current = current[..slash];
            }
        }

        return false;
    }

    /// <summary>Whether a folder entry with this name makes its parent a project root.</summary>
    public bool IsRootMarker(string name)
    {
        foreach (var marker in _markers)
        {
            if (GlobMatches(marker, name))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Glob matching as described on <see cref="RuleMatcher"/>.</summary>
    internal static bool GlobMatches(string glob, string text) => Match(glob.AsSpan(), text.AsSpan());

    private static bool Match(ReadOnlySpan<char> glob, ReadOnlySpan<char> text)
    {
        while (glob.Length > 0)
        {
            var c = glob[0];
            if (c == '*')
            {
                var crossSlash = glob.Length > 1 && glob[1] == '*';
                var rest = glob[(crossSlash ? 2 : 1)..];
                for (var i = 0; i <= text.Length; i++)
                {
                    if (Match(rest, text[i..]))
                    {
                        return true;
                    }

                    if (i < text.Length && text[i] == '/' && !crossSlash)
                    {
                        return false;
                    }
                }

                return false;
            }

            if (text.Length == 0)
            {
                return false;
            }

            if (c != '?' && c != text[0])
            {
                return false;
            }

            if (c == '?' && text[0] == '/')
            {
                return false;
            }

            glob = glob[1..];
            text = text[1..];
        }

        return text.Length == 0;
    }
}
