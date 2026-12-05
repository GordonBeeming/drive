using System.Text;

namespace Drive.Sync.Platform;

/// <summary>
/// Whether this process can tell names apart the way file systems and the API do. Name keys fold Unicode normalisation
/// (a composed "é" and "e" with a combining accent are one name on macOS and to the API); a runtime built with invariant
/// globalisation returns every string unnormalised, so those names would get different keys here and the same key on
/// the server, which mixes two files' content or hides one.
/// </summary>
public static class UnicodeNames
{
    /// <summary>True when normalising to form C joins a decomposed letter and its accent into one character.</summary>
    public static bool NormalizationWorks => string.Equals("e\u0301".Normalize(NormalizationForm.FormC), "\u00E9", StringComparison.Ordinal);

    /// <summary>Refuses to go on in a process that cannot normalise names; the message says why.</summary>
    public static void RequireNormalization()
    {
        if (!NormalizationWorks)
        {
            throw new InvalidOperationException(
                "This build cannot normalise Unicode file names (it runs with invariant globalisation, or without the ICU "
                + "library on Linux), so names that differ only in how an accent is written would not be recognised as "
                + "the same file. Install ICU (libicu) or use a build with globalisation support.");
        }
    }
}
