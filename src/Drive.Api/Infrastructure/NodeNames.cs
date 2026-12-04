using Drive.Contracts;

namespace Drive.Api.Infrastructure;

public static class NodeNames
{
    /// <summary>
    /// The key two sibling names are compared by: normalised to Unicode form C, then lower-cased with the invariant
    /// culture, then normalised again. <c>Readme.md</c> and <c>README.md</c> share a key, and so do the composed and
    /// decomposed spellings of <c>é</c>, because macOS treats each pair as one file. The name itself is stored and
    /// shown as it was typed. Case-only renames of one node are fine; two nodes cannot differ by case or composition alone.
    /// </summary>
    public static string Key(string name) =>
        name.Normalize(System.Text.NormalizationForm.FormC).ToLowerInvariant().Normalize(System.Text.NormalizationForm.FormC) + KeyEnd;

    /// <summary>
    /// Ends every key. SQL Server pads the shorter string with spaces when it compares two, whatever the collation, so
    /// <c>file</c> and <c>file </c> are equal to the unique index although they are different files on macOS. A key that
    /// never ends in a space compares exactly. A control character is safe as the end marker because names cannot contain one.
    /// </summary>
    public const char KeyEnd = '\u0001';

    /// <summary>Throws <c>invalid_request</c> or <c>limit_exceeded</c> unless the name is usable as one path segment.</summary>
    public static string Validate(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            throw ApiException.Invalid("A name is required.");
        }

        if (name.Length > DriveLimits.NodeNameMaxLength)
        {
            throw ApiException.TooMany("The name is too long.", DriveLimits.NodeNameMaxLength);
        }

        if (name is "." or ".." || name.Any(c => c == '/' || char.IsControl(c)))
        {
            throw ApiException.Invalid("The name is not allowed.");
        }

        return name;
    }

    public static string ValidateMountName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            throw ApiException.Invalid("A name is required.");
        }

        if (name.Length > DriveLimits.MountNameMaxLength)
        {
            throw ApiException.TooMany("The name is too long.", DriveLimits.MountNameMaxLength);
        }

        if (name.Any(char.IsControl))
        {
            throw ApiException.Invalid("The name is not allowed.");
        }

        return name.Trim();
    }
}
