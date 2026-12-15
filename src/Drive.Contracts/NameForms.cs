using System.Text;

namespace Drive.Contracts;

/// <summary>
/// The Unicode forms a file name can arrive in. macOS hands out names decomposed (<c>e</c> plus a combining accent)
/// while a user types and the server keeps them composed, and the same file must be found under either spelling.
/// </summary>
public static class NameForms
{
    /// <summary>
    /// The composed spelling every name is folded to where it enters this system. A name that is not well-formed
    /// Unicode (a lone surrogate) has no other spelling to match, so it is returned as it came.
    /// </summary>
    public static string Composed(string name)
    {
        if (name.Length == 0 || Ascii(name))
        {
            return name;
        }

        return TryNormalize(name, NormalizationForm.FormC) ?? name;
    }

    /// <summary>The decomposed spelling of a name, or the name itself when it has none.</summary>
    public static string Decomposed(string name)
    {
        if (name.Length == 0 || Ascii(name))
        {
            return name;
        }

        return TryNormalize(name, NormalizationForm.FormD) ?? name;
    }

    /// <summary>True when the two names are the same file name up to composition and nothing else (case still matters).</summary>
    public static bool SameName(string a, string b) =>
        string.Equals(a, b, StringComparison.Ordinal) || string.Equals(Composed(a), Composed(b), StringComparison.Ordinal);

    private static bool Ascii(string name)
    {
        foreach (var c in name)
        {
            if (c > 0x7F)
            {
                return false;
            }
        }

        return true;
    }

    private static string? TryNormalize(string name, NormalizationForm form)
    {
        try
        {
            return name.Normalize(form);
        }
        catch (ArgumentException)
        {
            // Ill-formed UTF-16 has no normalised form; the caller keeps the name as it is.
            return null;
        }
    }
}
