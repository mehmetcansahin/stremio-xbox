using System;
using System.Collections.Generic;
using System.Linq;

namespace Stremio.Playback;

/// <summary>
/// A subtitle the player can show: the video's own track or an addon or
/// torrent file one, with the id its <see cref="StremioSubtitleTrackState"/>
/// is saved under.
/// </summary>
public sealed record StremioSubtitleOption(string Id, bool Embedded, string? Language);

/// <summary>
/// How the saved stream state picks tracks when a stream starts, as
/// stremio-web's Player does with core's player.streamState.
/// </summary>
public static class StremioStreamStatePolicy
{
    /// <summary>
    /// The subtitle shown without user action. With the default subtitle
    /// language set to None nothing is shown, saved track or not (web's
    /// useSubtitles). Without a saved track the PR #22 rule applies
    /// unchanged. Otherwise the saved track itself comes first (same id,
    /// source and language), then the saved language, the default and the
    /// Xbox secondary language, each from the saved track's source first.
    /// </summary>
    public static int SelectSubtitle(
        IReadOnlyList<StremioSubtitleOption> options,
        StremioSubtitleTrackState? saved,
        string? defaultLanguage,
        string? secondaryLanguage)
    {
        ArgumentNullException.ThrowIfNull(options);
        string preferred = PlaybackTrackPreference.NormalizeLanguage(defaultLanguage);
        if (preferred.Length == 0)
            return -1;
        if (saved is null)
        {
            return PlaybackTrackPreference.SelectPreferredSubtitle(
                options.Select(option => option.Language).ToArray(),
                defaultLanguage,
                secondaryLanguage);
        }

        for (int index = 0; index < options.Count; index++)
        {
            StremioSubtitleOption option = options[index];
            if (string.Equals(option.Id, saved.Id, StringComparison.Ordinal) &&
                option.Embedded == saved.Embedded &&
                HasLanguage(option.Language, saved.Language))
            {
                return index;
            }
        }

        string[] languages = new[]
            {
                PlaybackTrackPreference.NormalizeLanguage(saved.Language),
                preferred,
                PlaybackTrackPreference.NormalizeLanguage(secondaryLanguage),
            }
            .Where(language => language.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        foreach (string language in languages)
        {
            foreach (bool embedded in new[] { saved.Embedded, !saved.Embedded })
            {
                for (int index = 0; index < options.Count; index++)
                {
                    if (options[index].Embedded == embedded &&
                        string.Equals(
                            PlaybackTrackPreference.NormalizeLanguage(options[index].Language),
                            language,
                            StringComparison.Ordinal))
                    {
                        return index;
                    }
                }
            }
        }
        return -1;
    }

    /// <summary>
    /// The audio track to play: the saved one when its id still names a track
    /// in the saved language, then a track in the saved language, then the
    /// default audio language rule.
    /// </summary>
    public static int SelectAudio(
        IReadOnlyList<string?> languages,
        StremioAudioTrackState? saved,
        string? defaultLanguage)
    {
        ArgumentNullException.ThrowIfNull(languages);
        if (saved is not null)
        {
            if (StremioEmbeddedTrackId.TryParse(saved.Id, out int index) &&
                index < languages.Count &&
                HasLanguage(languages[index], saved.Language))
            {
                return index;
            }

            string savedLanguage = PlaybackTrackPreference.NormalizeLanguage(saved.Language);
            if (savedLanguage.Length > 0)
            {
                for (index = 0; index < languages.Count; index++)
                {
                    if (string.Equals(
                            PlaybackTrackPreference.NormalizeLanguage(languages[index]),
                            savedLanguage,
                            StringComparison.Ordinal))
                    {
                        return index;
                    }
                }
            }
        }
        return PlaybackTrackPreference.SelectPreferredLanguage(languages, defaultLanguage);
    }

    // core: a track id is trusted with its language; a saved track without
    // one matches by id alone.
    private static bool HasLanguage(string? trackLanguage, string savedLanguage)
    {
        string saved = PlaybackTrackPreference.NormalizeLanguage(savedLanguage);
        return saved.Length == 0 ||
            string.Equals(
                PlaybackTrackPreference.NormalizeLanguage(trackLanguage),
                saved,
                StringComparison.Ordinal);
    }
}
