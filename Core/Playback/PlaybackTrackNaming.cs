using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Stremio.Settings;

namespace Stremio.Playback;

/// <summary>
/// What the platform reports about one audio or subtitle track. Label and Name
/// are the playlist's or container's own titles (HLS NAME, Matroska track
/// name); Codec is a Media Foundation subtype such as "AAC" or "EAC3".
/// </summary>
public sealed record PlaybackTrackFacts(
    string? Label,
    string? Name,
    string? Language,
    string? Codec = null,
    int ChannelCount = 0);

/// <summary>
/// Names player tracks like stremio-web's audio menu: the language in its own
/// name from the Stremio catalog, then the track's title when it adds
/// something ("English · Commentary"). Tracks that would still read the same
/// get their codec and channels ("English · AAC 2.0"), then a number
/// ("English (2)").
/// </summary>
public static class PlaybackTrackNaming
{
    // A middle dot between spaces.
    private const string Separator = " · ";

    // ISO 639-2 codes that name no language at all.
    private static readonly HashSet<string> NoLanguageCodes =
        new(StringComparer.OrdinalIgnoreCase) { "und", "mis", "mul", "zxx" };

    private static readonly Dictionary<string, string> CodecNames =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["AAC"] = "AAC",
            ["AACADTS"] = "AAC",
            ["AC3"] = "AC-3",
            ["EAC3"] = "E-AC-3",
            ["MP3"] = "MP3",
            ["FLAC"] = "FLAC",
            ["ALAC"] = "ALAC",
            ["OPUS"] = "Opus",
            ["VORBIS"] = "Vorbis",
            ["PCM"] = "PCM",
            ["FLOAT"] = "PCM",
            ["DTS"] = "DTS",
            ["TRUEHD"] = "TrueHD",
            ["WMA8"] = "WMA",
            ["WMA9"] = "WMA",
        };

    // Catalog code to English language name, from the neutral cultures the OS
    // knows. Keyed by catalog code so "fre", "fra" and "fr" all find "French".
    private static readonly Lazy<Dictionary<string, string>> EnglishNames = new(() =>
    {
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (CultureInfo culture in CultureInfo.GetCultures(CultureTypes.NeutralCultures))
        {
            if (culture.Name.Length == 0 || string.IsNullOrWhiteSpace(culture.EnglishName))
                continue;
            string code = StremioLanguageCatalog.NormalizeCode(
                culture.ThreeLetterISOLanguageName,
                string.Empty);
            if (code.Length > 0)
                names.TryAdd(code, culture.EnglishName);
        }

        return names;
    });

    /// <summary>
    /// Labels for a whole track list, each one different. A track with no
    /// language or title is "{fallbackPrefix} {n}" (n counts from 1).
    /// </summary>
    public static IReadOnlyList<string> NameAll(
        IReadOnlyList<PlaybackTrackFacts> tracks,
        string fallbackPrefix)
    {
        ArgumentNullException.ThrowIfNull(tracks);
        var labels = new string[tracks.Count];
        var details = new string?[tracks.Count];
        for (int index = 0; index < tracks.Count; index++)
        {
            PlaybackTrackFacts track = tracks[index];
            labels[index] = Describe(track, $"{fallbackPrefix} {index + 1}");
            details[index] = AudioDetail(track.Codec, track.ChannelCount);
        }

        return Disambiguate(labels, details);
    }

    /// <summary>One track's label, before telling equal labels apart.</summary>
    public static string Describe(PlaybackTrackFacts track, string fallback)
    {
        ArgumentNullException.ThrowIfNull(track);
        string language = LanguageName(track.Language);
        string? title = Title(track, language);
        if (title is null)
            return language.Length > 0 ? language : fallback;
        if (language.Length == 0 || MentionsLanguage(title, track.Language, language))
            return title;
        return language + Separator + title;
    }

    /// <summary>
    /// The catalog name of a language code ("en" is "English", "tr" is
    /// "Türkçe"); a code the catalog lacks is shown as it is, and "und" or an
    /// empty code has no name.
    /// </summary>
    public static string LanguageName(string? code)
    {
        string trimmed = code?.Trim() ?? string.Empty;
        if (trimmed.Length == 0 || NoLanguageCodes.Contains(trimmed))
            return string.Empty;
        return StremioLanguageCatalog.FindName(trimmed) ?? trimmed;
    }

    /// <summary>"AAC 2.0", "E-AC-3 5.1" or "5.1"; null when neither is known.</summary>
    public static string? AudioDetail(string? codec, int channelCount)
    {
        string? codecName = codec is not null &&
            CodecNames.TryGetValue(codec.Trim(), out string? known)
                ? known
                : null;
        string? channels = channelCount switch
        {
            <= 0 => null,
            1 => "1.0",
            2 => "2.0",
            6 => "5.1",
            8 => "7.1",
            _ => $"{channelCount}ch",
        };
        return codecName is null
            ? channels
            : channels is null ? codecName : $"{codecName} {channels}";
    }

    /// <summary>
    /// Makes equal labels (ignoring case) different: first with their details
    /// when those differ within the group, then by numbering the second and
    /// later ones in list order.
    /// </summary>
    public static IReadOnlyList<string> Disambiguate(
        IReadOnlyList<string> labels,
        IReadOnlyList<string?>? details = null)
    {
        ArgumentNullException.ThrowIfNull(labels);
        if (details is not null && details.Count != labels.Count)
            throw new ArgumentException("Each label needs one detail.", nameof(details));

        string[] result = labels.ToArray();
        if (details is not null)
        {
            foreach (int[] group in DuplicateGroups(result))
            {
                if (group.Select(index => details[index]).Distinct(StringComparer.Ordinal).Count() < 2)
                    continue;
                foreach (int index in group)
                {
                    if (!string.IsNullOrWhiteSpace(details[index]))
                        result[index] += Separator + details[index];
                }
            }
        }

        var used = new HashSet<string>(result, StringComparer.OrdinalIgnoreCase);
        foreach (int[] group in DuplicateGroups(result))
        {
            string label = result[group[0]];
            int number = 2;
            foreach (int index in group.Skip(1))
            {
                string numbered;
                do
                {
                    numbered = $"{label} ({number++})";
                }
                while (used.Contains(numbered));
                used.Add(numbered);
                result[index] = numbered;
            }
        }

        return result;
    }

    private static List<int[]> DuplicateGroups(IReadOnlyList<string> labels) =>
        Enumerable.Range(0, labels.Count)
            .GroupBy(index => labels[index], StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() > 1)
            .Select(group => group.ToArray())
            .ToList();

    // The first of Label and Name that says more than the language itself.
    private static string? Title(PlaybackTrackFacts track, string languageName)
    {
        foreach (string? value in new[] { track.Label, track.Name })
        {
            string title = value?.Trim() ?? string.Empty;
            if (title.Length == 0 || !title.Any(char.IsLetter))
                continue;
            if (string.Equals(title, languageName, StringComparison.OrdinalIgnoreCase) ||
                IsLanguageCode(title, track.Language))
            {
                continue;
            }

            return title;
        }

        return null;
    }

    private static bool IsLanguageCode(string title, string? language)
    {
        if (title.Length > 8 || title.Any(char.IsWhiteSpace))
            return false;
        if (string.Equals(title, language?.Trim(), StringComparison.OrdinalIgnoreCase))
            return true;
        string code = StremioLanguageCatalog.NormalizeCode(title, string.Empty);
        return code.Length > 0 && string.Equals(
            code,
            StremioLanguageCatalog.NormalizeCode(language, string.Empty),
            StringComparison.Ordinal);
    }

    // True when the title already names the language: it contains the catalog
    // name (without a romanization in parentheses) or the English name, or it
    // is the first part of a longer catalog name ("English (Forced)", "French").
    private static bool MentionsLanguage(string title, string? code, string languageName)
    {
        int romanization = languageName.IndexOf(" (", StringComparison.Ordinal);
        string stem = romanization > 0 ? languageName[..romanization] : languageName;
        if (title.Contains(stem, StringComparison.OrdinalIgnoreCase) ||
            (title.Length >= 4 && stem.Contains(title, StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        string catalogCode = StremioLanguageCatalog.NormalizeCode(code, string.Empty);
        return catalogCode.Length > 0 &&
            EnglishNames.Value.TryGetValue(catalogCode, out string? english) &&
            title.Contains(english, StringComparison.OrdinalIgnoreCase);
    }
}
