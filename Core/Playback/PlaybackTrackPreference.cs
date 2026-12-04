using System;
using System.Collections.Generic;
using Stremio.Settings;

namespace Stremio.Playback;

public sealed record PlaybackTrackOption(
    int Index,
    string Label,
    string Language,
    bool IsSelected);

public static class PlaybackTrackPreference
{
    public static int SelectPreferredLanguage(
        IReadOnlyList<string?> languages,
        string? preferredLanguage)
    {
        ArgumentNullException.ThrowIfNull(languages);
        if (languages.Count == 0)
            return -1;

        string preferred = NormalizeLanguage(preferredLanguage);
        if (preferred.Length == 0)
            return 0;

        for (int index = 0; index < languages.Count; index++)
        {
            if (string.Equals(
                    NormalizeLanguage(languages[index]),
                    preferred,
                    StringComparison.Ordinal))
            {
                return index;
            }
        }

        return 0;
    }

    /// <summary>
    /// Picks the subtitle shown without user action, like stremio-web's
    /// useSubtitles: only a track in the preferred language qualifies (the
    /// Xbox secondary language is the second choice). No match, or a "None"
    /// default, leaves subtitles off; unknown languages never match.
    /// </summary>
    public static int SelectPreferredSubtitle(
        IReadOnlyList<string?> languages,
        string? defaultLanguage,
        string? secondaryLanguage)
    {
        ArgumentNullException.ThrowIfNull(languages);
        string preferred = NormalizeLanguage(defaultLanguage);
        if (preferred.Length == 0)
            return -1;

        int index = IndexOfLanguage(languages, preferred);
        if (index >= 0)
            return index;

        string secondary = NormalizeLanguage(secondaryLanguage);
        return secondary.Length == 0
            ? -1
            : IndexOfLanguage(languages, secondary);
    }

    private static int IndexOfLanguage(
        IReadOnlyList<string?> languages,
        string language)
    {
        for (int index = 0; index < languages.Count; index++)
        {
            if (string.Equals(
                    NormalizeLanguage(languages[index]),
                    language,
                    StringComparison.Ordinal))
            {
                return index;
            }
        }

        return -1;
    }

    public static string NormalizeLanguage(string? language)
    {
        string normalized = StremioLanguageCatalog.NormalizeCode(
            language,
            string.Empty);
        if (normalized.Length > 0)
            return normalized;

        return language?.Trim().ToLowerInvariant() switch
        {
            "english" => "eng",
            "türkçe" or "turkish" => "tur",
            null => string.Empty,
            string value => value,
        };
    }
}
