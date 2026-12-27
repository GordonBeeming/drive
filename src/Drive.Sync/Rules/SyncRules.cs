using Drive.Contracts;
using Drive.Sync.Folder;

namespace Drive.Sync.Rules;

/// <summary>
/// The pull and eviction rules of one attachment. As a request, a null member means "leave unchanged"; as a
/// response every member is set.
/// </summary>
/// <param name="RootMarkers">File or folder name patterns that mark a project root.</param>
/// <param name="IgnoreGlobs">Patterns for paths that are excluded from sync.</param>
/// <param name="ColdAfterDays">Clean files not accessed for this many days go back to placeholders.</param>
/// <param name="NoPullMarkers">
/// File or folder name patterns that mark a folder as never a project root: opening a file in it pulls that file alone,
/// and the search for a root from further down stops there.
/// </param>
/// <param name="DeleteIgnoredAfterDays">Permanently remove ignored local items after this many days without writes. Zero disables cleanup.</param>
public sealed record RuleSet(
    IReadOnlyList<string>? RootMarkers = null,
    IReadOnlyList<string>? IgnoreGlobs = null,
    int? ColdAfterDays = null,
    IReadOnlyList<string>? NoPullMarkers = null,
    int? DeleteIgnoredAfterDays = null)
{
    /// <summary>The defaults a new attachment starts with.</summary>
    public static RuleSet Defaults { get; } = new(
        [".git", "*.sln", "*.slnx", "package.json"],
        ["node_modules", "bin", "obj", ".DS_Store"],
        30,
        [],
        0);

    /// <summary>The longest cold-after age accepted, about a hundred years.</summary>
    public const int MaxColdAfterDays = 36_500;

    /// <summary>Throws when a member is out of range, so a bad value is refused before it is stored.</summary>
    public void Validate()
    {
        if (DeleteIgnoredAfterDays is < 0 or > MaxColdAfterDays)
        {
            throw new ArgumentOutOfRangeException(nameof(DeleteIgnoredAfterDays), $"The ignored item age is 0 to {MaxColdAfterDays} days.");
        }

        if (ColdAfterDays is { } days && (days < 0 || days > MaxColdAfterDays))
        {
            throw new ArgumentOutOfRangeException(nameof(ColdAfterDays), days, $"The cold-after age is 0 to {MaxColdAfterDays} days.");
        }
    }

    /// <summary>Returns this set with the members <paramref name="update"/> sets laid over it.</summary>
    public RuleSet Merge(RuleSet update)
    {
        ArgumentNullException.ThrowIfNull(update);
        return new RuleSet(
            update.RootMarkers ?? RootMarkers,
            update.IgnoreGlobs ?? IgnoreGlobs,
            update.ColdAfterDays ?? ColdAfterDays,
            update.NoPullMarkers ?? NoPullMarkers,
            update.DeleteIgnoredAfterDays ?? DeleteIgnoredAfterDays);
    }

    /// <summary>Append distinct patterns in input order without changing either age.</summary>
    public RuleSet Add(RuleSet additions)
    {
        ArgumentNullException.ThrowIfNull(additions);
        static IReadOnlyList<string>? Append(IReadOnlyList<string>? current, IReadOnlyList<string>? extra) =>
            extra is null ? current : [.. (current ?? []).Union(extra, StringComparer.Ordinal)];

        return this with
        {
            RootMarkers = Append(RootMarkers, additions.RootMarkers),
            IgnoreGlobs = Append(IgnoreGlobs, additions.IgnoreGlobs),
            NoPullMarkers = Append(NoPullMarkers, additions.NoPullMarkers),
        };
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
    private readonly RuleMatcher? _fileIgnores;
    private readonly string[] _segmentIgnores;
    private readonly string[] _pathIgnores;
    private readonly string[] _suffixIgnores;
    private readonly string[] _markers;
    private readonly string[] _noPullMarkers;

    /// <summary>Builds a matcher for a fully populated rule set.</summary>
    public RuleMatcher(RuleSet rules)
    {
        ArgumentNullException.ThrowIfNull(rules);
        // As in a .gitignore: a pattern with no slash in it (a trailing one only marks a folder) matches a name at any
        // depth; "**/" in front means the same; any other pattern with a slash is matched from the top of the mount.
        if (rules.DeleteIgnoredAfterDays > 0 && rules.IgnoreGlobs is { } patterns && patterns.Any(p => p.EndsWith('/')))
        {
            _fileIgnores = new RuleMatcher(new RuleSet(IgnoreGlobs: [.. patterns.Where(p => !p.EndsWith('/'))]));
        }

        var segments = new List<string>();
        var anchored = new List<string>();
        var suffixes = new List<string>();
        foreach (var raw in (rules.IgnoreGlobs ?? []).Select(NameForms.Composed))
        {
            var glob = raw.TrimEnd('/');
            if (glob.StartsWith("**/", StringComparison.Ordinal))
            {
                glob = glob[3..];
                if (glob.Contains('/', StringComparison.Ordinal))
                {
                    suffixes.Add(glob);
                    continue;
                }
            }

            glob = glob.TrimStart('/');

            if (glob.Contains('/', StringComparison.Ordinal) || raw.StartsWith('/'))
            {
                anchored.Add(glob);
            }
            else if (glob.Length > 0)
            {
                segments.Add(glob);
            }
        }

        _segmentIgnores = [.. segments];
        _pathIgnores = [.. anchored];
        _suffixIgnores = [.. suffixes];
        _markers = [.. (rules.RootMarkers ?? []).Select(NameForms.Composed)];
        _noPullMarkers = [.. (rules.NoPullMarkers ?? []).Select(NameForms.Composed)];
        DeleteIgnoredAfter = rules.DeleteIgnoredAfterDays is > 0 and <= RuleSet.MaxColdAfterDays ? TimeSpan.FromDays(rules.DeleteIgnoredAfterDays.Value) : null;
        ColdAfter = TimeSpan.FromDays(Math.Clamp(rules.ColdAfterDays ?? RuleSet.Defaults.ColdAfterDays!.Value, 0, RuleSet.MaxColdAfterDays));
    }

    internal bool HasRootMarkers => _markers.Length > 0;

    /// <summary>Minimum age of every entry in an ignored tree before permanent removal, or null when disabled.</summary>
    public TimeSpan? DeleteIgnoredAfter { get; }

    /// <summary>How long a clean file may go unaccessed before it is evicted.</summary>
    public TimeSpan ColdAfter { get; }

    // Cleanup walks from the top and stops at the first match. A trailing slash only selects folders.
    internal bool IsCleanupTarget(string path, bool directory) =>
        (directory ? this : _fileIgnores ?? this).IsIgnored(path);

    /// <summary>Whether the path, or any folder above it, is ignored.</summary>
    public bool IsIgnored(string path)
    {
        if (path.Length == 0)
        {
            return false;
        }

        // Patterns are held composed, so a path is compared composed: the system names files decomposed while a rule is typed either way.
        path = NameForms.Composed(path);

        // An interrupted cleanup can leave a local-only recovery copy outside its original ignore
        // pattern. Never adopt it or its descendants, even if the mount has no ignore rules left.
        if (_segmentIgnores.Length > 0 || path.Contains(FolderFs.IgnoredRecoveryPrefix, StringComparison.Ordinal))
        {
            foreach (var segment in path.Split('/'))
            {
                if (segment.StartsWith(FolderFs.IgnoredRecoveryPrefix, StringComparison.Ordinal))
                {
                    return true;
                }

                foreach (var glob in _segmentIgnores)
                {
                    if (GlobMatches(glob, segment))
                    {
                        return true;
                    }
                }
            }
        }

        if (_suffixIgnores.Length > 0)
        {
            var parts = path.Split('/');
            for (var start = 0; start < parts.Length; start++)
            {
                var tail = string.Join('/', parts.Skip(start));
                foreach (var glob in _suffixIgnores)
                {
                    if (MatchesPathOrParent(glob, tail))
                    {
                        return true;
                    }
                }
            }
        }

        foreach (var glob in _pathIgnores)
        {
            if (MatchesPathOrParent(glob, path))
            {
                return true;
            }
        }

        return false;
    }

    private static bool MatchesPathOrParent(string glob, string path)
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
                return false;
            }

            current = current[..slash];
        }
    }

    /// <summary>Whether a folder entry with this name makes its parent a project root.</summary>
    public bool IsRootMarker(string name) => MatchesAny(_markers, name);

    /// <summary>Whether a folder entry with this name says its parent is never pulled as a project.</summary>
    public bool IsNoPullMarker(string name) => MatchesAny(_noPullMarkers, name);

    private static bool MatchesAny(string[] markers, string name)
    {
        name = NameForms.Composed(name);
        foreach (var marker in markers)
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
                if (crossSlash && glob.Length > 2 && glob[2] == '/' && Match(glob[3..], text))
                {
                    // "**/" also stands for no folder at all, so "src/**/.env" covers "src/.env".
                    return true;
                }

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
