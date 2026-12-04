using System;
using System.Collections.Generic;
using System.Linq;
using Stremio.Addons;
using Stremio.Library;

namespace Stremio.Details;

/// <summary>
/// The details page's episode picker: the seasons of a series, the season
/// and episode it opens on, and which episodes are watched. The shell turns
/// them into the season combo and the episode list.
/// </summary>
internal static class StremioEpisodePicker
{
    /// <summary>
    /// Where the picker opens for <paramref name="details"/>, or null when
    /// the title is not a series or none of its videos has a season (the
    /// shell hides the picker). Like official VideosList it opens on the
    /// season of the episode <paramref name="resumeVideoId"/> names unless
    /// that is specials, else on the first season that is not specials, else
    /// on specials. It starts on that episode, else on the season's first
    /// episode.
    /// </summary>
    public static StremioEpisodePickerStart? Open(
        AddonMetaDetails details,
        string? resumeVideoId)
    {
        bool isSeries = string.Equals(
            details.Preview.Type,
            "series",
            StringComparison.OrdinalIgnoreCase);
        IReadOnlyList<int> seasons = EpisodeSelection.GetSeasons(details);
        if (!isSeries || seasons.Count == 0)
            return null;

        AddonVideo? resumedEpisode = details.Videos.FirstOrDefault(video =>
            !string.IsNullOrWhiteSpace(resumeVideoId) &&
            string.Equals(
                video.Id,
                resumeVideoId,
                StringComparison.Ordinal));
        // Official skips a season 0 video here (video.season is falsy), and
        // seasons puts specials last, so seasons[0] is the first season that
        // is not specials whenever the series has one.
        int targetSeason = resumedEpisode?.Season is int resumedSeason && resumedSeason != 0
            ? resumedSeason
            : seasons[0];
        int seasonIndex = -1;
        for (int index = 0; index < seasons.Count; index++)
        {
            if (seasons[index] == targetSeason)
            {
                seasonIndex = index;
                break;
            }
        }
        AddonVideo? firstEpisode = EpisodeSelection
            .GetEpisodes(details, targetSeason)
            .FirstOrDefault();
        return new StremioEpisodePickerStart(
            seasons,
            seasonIndex >= 0 ? seasonIndex : 0,
            targetSeason,
            resumedEpisode ?? firstEpisode);
    }

    /// <summary>
    /// Where the picker stands behind the sources of <paramref name="videoId"/>
    /// when the details move there by themselves (the next episode): on that
    /// episode's own season, specials too, as official StreamsList's back
    /// button opens the videos list on its video's season. Null when the
    /// title has no picker or <paramref name="videoId"/> is not an episode of
    /// one of its seasons.
    /// </summary>
    public static StremioEpisodePickerStart? ForEpisode(
        AddonMetaDetails details,
        string videoId)
    {
        StremioEpisodePickerStart? picker = Open(details, resumeVideoId: null);
        AddonVideo? episode = details.Videos.FirstOrDefault(video => string.Equals(
            video.Id,
            videoId,
            StringComparison.Ordinal));
        if (picker is null || episode?.Season is not int season)
            return null;

        // Seasons holds every video's season, so this one is in it.
        return picker with
        {
            SeasonIndex = picker.Seasons.TakeWhile(number => number != season).Count(),
            Season = season,
            Episode = episode,
        };
    }

    /// <summary>
    /// Where the picker stands when the details open on the sources of
    /// <paramref name="sourcesVideoId"/> (a Continue Watching card, or a
    /// <c>stremio:///detail/{type}/{id}/{videoId}</c> link): on that
    /// episode and its own season, specials too, as <see cref="ForEpisode"/>,
    /// so Back from the sources lands on it as official StreamsList's back
    /// button does. Without such an episode it opens as
    /// <see cref="Open(AddonMetaDetails, string?)"/> does for
    /// <paramref name="resumeVideoId"/>.
    /// </summary>
    public static StremioEpisodePickerStart? Open(
        AddonMetaDetails details,
        string? resumeVideoId,
        string? sourcesVideoId) =>
        (string.IsNullOrWhiteSpace(sourcesVideoId) ? null : ForEpisode(details, sourcesVideoId)) ??
            Open(details, resumeVideoId);

    /// <summary>
    /// The code above an opened episode's sources and after a calendar
    /// release's series name, as official StreamsList and Calendar show it:
    /// S1E1, unpadded and the same in every language. Null when
    /// <paramref name="video"/> has no season or no episode number.
    /// </summary>
    public static string? EpisodeCode(AddonVideo video) =>
        video.Season is int season && video.Episode is int episode
            ? $"S{season}E{episode}"
            : null;

    /// <summary>
    /// The episodes of <paramref name="season"/> in picker order, each with
    /// its bit in <paramref name="watchedField"/> (the card's watched field).
    /// </summary>
    public static IReadOnlyList<StremioPickerEpisode> Episodes(
        AddonMetaDetails details,
        int season,
        string? watchedField)
    {
        IReadOnlyList<AddonVideo> episodes = EpisodeSelection.GetEpisodes(
            details,
            season);
        StremioWatchedBitField watched = StremioWatchedBitField.ParseOrCreate(
            watchedField,
            details.Videos);
        return episodes
            .Select(episode => new StremioPickerEpisode(
                episode,
                watched.IsWatched(episode.Id)))
            .ToArray();
    }

    /// <summary>
    /// Whether every episode of <paramref name="season"/> is watched, which
    /// turns the season button into "Mark season unwatched". A season with
    /// no episodes is not watched.
    /// </summary>
    public static bool IsSeasonWatched(
        AddonMetaDetails details,
        int season,
        string? watchedField)
    {
        IReadOnlyList<AddonVideo> episodes = EpisodeSelection.GetEpisodes(
            details,
            season);
        StremioWatchedBitField watched = StremioWatchedBitField.ParseOrCreate(
            watchedField,
            details.Videos);
        return episodes.Count > 0 &&
            episodes.All(episode => watched.IsWatched(episode.Id));
    }
}

/// <param name="Seasons">The season numbers, in combo order.</param>
/// <param name="SeasonIndex">The selected season's index in <paramref name="Seasons"/>.</param>
/// <param name="Season">The selected season, whose episodes the list shows.</param>
/// <param name="Episode">The episode the details start on, or null when the season has none.</param>
internal sealed record StremioEpisodePickerStart(
    IReadOnlyList<int> Seasons,
    int SeasonIndex,
    int Season,
    AddonVideo? Episode);

/// <param name="Video">The episode.</param>
/// <param name="Watched">Whether its bit in the card's watched field is set.</param>
internal sealed record StremioPickerEpisode(
    AddonVideo Video,
    bool Watched);
