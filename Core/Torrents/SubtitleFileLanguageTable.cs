using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Stremio.Torrents;

/// <summary>
/// Languages recognized in torrent subtitle file names, for example
/// "Sintel.pl.srt", "sintel_pol.srt", "Polish.srt" and "Movie.pt-BR.srt".
/// Each row maps ISO 639-1/639-2 codes and English/native names to the
/// BCP-47 tag handed to TimedTextSource. Every tag normalizes to an official
/// Stremio language code through StremioLanguageCatalog.NormalizeCode.
/// </summary>
internal static class SubtitleFileLanguageTable
{
    private static readonly (string Tag, string Aliases)[] Rows =
    [
        ("en", "eng english"),
        ("tr", "tur turkish türkçe turkce"),
        ("de", "ger deu german deutsch"),
        ("fr", "fre fra french français francais"),
        ("es", "spa spanish español espanol castellano"),
        ("es-419", "latino latam"),
        ("it", "ita italian italiano"),
        ("pt", "por portuguese português portugues"),
        ("pt-BR", "pob ptbr brazilian brasileiro brazil"),
        ("pl", "pol polish polski"),
        ("ru", "rus russian русский"),
        ("uk", "ukr ukrainian українська"),
        ("nl", "dut nld dutch flemish nederlands"),
        ("sv", "swe swedish svenska"),
        ("no", "nor norwegian norsk"),
        ("nb", "nob bokmal bokmål"),
        ("nn", "nno nynorsk"),
        ("da", "dan danish dansk"),
        ("fi", "fin finnish suomi"),
        ("is", "ice isl icelandic íslenska islenska"),
        ("cs", "cze ces czech čeština cestina"),
        ("sk", "slo slk slovak slovenčina slovencina"),
        ("hu", "hun hungarian magyar"),
        ("ro", "rum ron romanian română romana"),
        ("bg", "bul bulgarian български"),
        ("el", "gre ell greek ελληνικά"),
        ("he", "heb hebrew עברית"),
        ("ar", "ara arabic العربية"),
        ("fa", "per fas persian farsi فارسی"),
        ("hi", "hin hindi हिन्दी"),
        ("bn", "ben bengali bangla বাংলা"),
        ("ur", "urd urdu اردو"),
        ("ta", "tam tamil தமிழ்"),
        ("te", "tel telugu తెలుగు"),
        ("ml", "mal malayalam മലയാളം"),
        ("th", "tha thai ไทย"),
        ("vi", "vie vietnamese"),
        ("id", "ind indonesian indonesia"),
        ("ms", "may msa malay melayu"),
        ("zh", "chi zho chinese mandarin 中文"),
        ("zh-CN", "chs zhs simplified"),
        ("zh-TW", "cht zht traditional"),
        ("ja", "jpn japanese 日本語"),
        ("ko", "kor korean 한국어"),
        ("hr", "hrv croatian hrvatski"),
        ("sr", "srp serbian srpski српски"),
        ("bs", "bos bosnian bosanski"),
        ("sl", "slv slovenian slovene slovenščina slovenscina"),
        ("mk", "mac mkd macedonian македонски"),
        ("sq", "alb sqi albanian shqip"),
        ("et", "est estonian eesti"),
        ("lv", "lav latvian latviešu latviesu"),
        ("lt", "lit lithuanian lietuvių lietuviu"),
        ("ca", "cat catalan català catala"),
        ("eu", "baq eus basque euskara"),
        ("gl", "glg galician galego"),
        ("ka", "geo kat georgian ქართული"),
        ("hy", "arm hye armenian հայերեն"),
        ("az", "aze azerbaijani"),
        ("kk", "kaz kazakh қазақ"),
        ("be", "bel belarusian беларуская"),
    ];

    // Codes and names that are also common words, title words or release
    // tags ("HI" = hearing impaired, "It.2017", "Brazil.1985"). They count
    // only when no other language token is present, and never as the first
    // of several tokens, where a title usually starts.
    private static readonly HashSet<string> AmbiguousTokens = new(StringComparer.Ordinal)
    {
        "hi", "it", "no", "is", "he", "de", "el", "et", "da", "te", "be",
        "id", "ms", "ca", "uk", "may", "per", "ice", "dan", "est", "lit",
        "cat", "arm", "mac", "fin", "nor", "vie", "spa", "por", "ben", "tam",
        "tel", "mal", "bel", "geo", "brazil", "indonesia", "simplified",
        "traditional",
    };

    private static readonly Dictionary<string, string> TagsByToken = BuildIndex();

    internal static IEnumerable<string> Tags => Rows.Select(row => row.Tag);

    public static string Infer(string path)
    {
        string fileName = System.IO.Path.GetFileNameWithoutExtension(path);
        List<(string Text, bool Joined)> tokens = Tokenize(fileName);
        string? ambiguousMatch = null;
        for (int index = tokens.Count - 1; index >= 0; index--)
        {
            (string text, bool joined) = tokens[index];
            if (index > 0 &&
                joined &&
                IsRegion(text) &&
                TagsByToken.TryGetValue(tokens[index - 1].Text, out string? baseTag))
            {
                // "pt-BR", "zh_TW", "de-DE": keep a known regional row,
                // otherwise the region only confirms the language.
                string regional = baseTag + "-" + text.ToUpperInvariant();
                return TagsByToken.ContainsKey(regional.ToLowerInvariant())
                    ? regional
                    : baseTag;
            }

            if (!TagsByToken.TryGetValue(text, out string? tag))
                continue;
            if (!AmbiguousTokens.Contains(text))
                return tag;
            if (ambiguousMatch is null && (index > 0 || tokens.Count == 1))
                ambiguousMatch = tag;
        }

        return ambiguousMatch ?? string.Empty;
    }

    private static Dictionary<string, string> BuildIndex()
    {
        var index = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach ((string tag, string aliases) in Rows)
        {
            index.Add(tag.ToLowerInvariant(), tag);
            foreach (string alias in aliases.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                index.Add(alias, tag);
        }

        return index;
    }

    private static List<(string Text, bool Joined)> Tokenize(string fileName)
    {
        var tokens = new List<(string Text, bool Joined)>();
        int start = -1;
        for (int index = 0; index <= fileName.Length; index++)
        {
            if (index < fileName.Length && IsTokenCharacter(fileName[index]))
            {
                if (start < 0)
                    start = index;
                continue;
            }

            if (start < 0)
                continue;

            bool joined = start > 0 &&
                          tokens.Count > 0 &&
                          fileName[start - 1] is '-' or '_';
            tokens.Add((fileName[start..index].ToLowerInvariant(), joined));
            start = -1;
        }

        return tokens;
    }

    // Marks keep Indic and other combining scripts ("हिन्दी") in one token.
    private static bool IsTokenCharacter(char value) =>
        char.IsLetterOrDigit(value) ||
        char.GetUnicodeCategory(value) is UnicodeCategory.NonSpacingMark
            or UnicodeCategory.SpacingCombiningMark;

    private static bool IsRegion(string token) =>
        (token.Length == 2 && token.All(char.IsAsciiLetter)) ||
        (token.Length == 3 && token.All(char.IsAsciiDigit));
}
