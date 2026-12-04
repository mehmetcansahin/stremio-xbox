using System;
using System.Collections.Generic;

namespace Stremio.Settings;

/// <summary>
/// Which interface languages are written right to left. The shell mirrors
/// its layout for them (App.InterfaceFlowDirection), as the Windows
/// guidance for right-to-left languages asks. Official stremio-web does not
/// mirror at all: its html element has no dir, and the rtl.css that
/// stremio-translations ships is an unused, commented-out stub.
/// </summary>
/// <remarks>
/// An explicit table instead of CultureInfo.TextInfo.IsRightToLeft: Stremio's
/// tags are not all real cultures (ar-AR), and the answer must not depend on
/// the globalization data the process happens to have.
/// </remarks>
public static class StremioInterfaceLanguageDirection
{
    // ISO 15924 scripts in current use that are written right to left.
    private static readonly HashSet<string> RightToLeftScripts = new(StringComparer.OrdinalIgnoreCase)
    {
        "Adlm", "Arab", "Hebr", "Mand", "Mend", "Nkoo", "Rohg", "Samr", "Syrc", "Thaa", "Yezi",
    };

    // Languages whose usual script is one of those (CLDR likely subtags),
    // including the deprecated iw (he) and ji (yi).
    private static readonly HashSet<string> RightToLeftLanguages = new(StringComparer.OrdinalIgnoreCase)
    {
        "ar", "azb", "bal", "bqi", "ckb", "dv", "fa", "glk", "he", "iw", "ji", "khw",
        "ks", "lrc", "mzn", "nqo", "pnb", "prs", "ps", "sd", "sdh", "skr", "syr",
        "ug", "ur", "yi",
    };

    /// <summary>
    /// True when <paramref name="languageTag"/> (a BCP 47 tag such as
    /// "ar-AR" or "pa-Arab-PK") is written right to left. A script subtag
    /// decides on its own: sd-Deva is left to right, pa-Arab right to left.
    /// Null, blank and unknown tags are left to right.
    /// </summary>
    public static bool IsRightToLeft(string? languageTag)
    {
        if (string.IsNullOrWhiteSpace(languageTag))
            return false;

        string[] subtags = languageTag.Trim().Split('-', '_');
        for (int index = 1; index < subtags.Length; index++)
        {
            string subtag = subtags[index];
            // A singleton starts an extension or private use (-u-, -x-),
            // which never holds the script.
            if (subtag.Length == 1)
                break;
            if (subtag.Length == 4 && IsAsciiLetters(subtag))
                return RightToLeftScripts.Contains(subtag);
        }
        return RightToLeftLanguages.Contains(subtags[0]);
    }

    private static bool IsAsciiLetters(string value)
    {
        foreach (char character in value)
        {
            if (!char.IsAsciiLetter(character))
                return false;
        }
        return true;
    }
}
