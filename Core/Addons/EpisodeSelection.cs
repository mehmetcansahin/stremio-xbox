using System;
using System.Collections.Generic;
using System.Linq;

namespace Stremio.Addons;

/// <summary>
/// Derives the season and episode selectors from a meta resource. This follows
/// stremio-core's model rule that the selected video id, rather than the series
/// meta id, is used for stream and subtitle resource requests.
/// </summary>
public static class EpisodeSelection
{
    // Official VideosList sorts by (a || MAX_SAFE_INTEGER), so specials
    // (season 0) come after the numbered seasons.
    public static IReadOnlyList<int> GetSeasons(AddonMetaDetails details) =>
        details.Videos
            .Where(video => video.Season.HasValue)
            .Select(video => video.Season!.Value)
            .Distinct()
            .OrderBy(season => season == 0 ? int.MaxValue : season)
            .ToArray();

    public static IReadOnlyList<AddonVideo> GetEpisodes(
        AddonMetaDetails details,
        int season) =>
        details.Videos
            .Where(video => video.Season == season)
            .OrderBy(video => video.Episode ?? int.MaxValue)
            .ThenBy(video => video.Released)
            .ToArray();

    /// <summary>
    /// stremio-core's MetaItem::next_video: the video right after the current
    /// one in core's video order (specials last). It is not offered when it
    /// steps from a numbered season into the specials or is not released yet,
    /// and live items (behaviorHints.isLive or the legacy "tv" type) never
    /// advance.
    /// </summary>
    public static AddonVideo? GetNextEpisode(
        AddonMetaDetails details,
        string currentVideoId,
        DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(details);
        ArgumentException.ThrowIfNullOrWhiteSpace(currentVideoId);
        if (details.IsLive || details.Preview.Type == "tv")
            return null;

        IReadOnlyList<AddonVideo> ordered = StremioMetaVideoOrder.Sort(details.Videos);
        for (int index = 0; index < ordered.Count; index++)
        {
            if (!string.Equals(
                    ordered[index].Id,
                    currentVideoId,
                    StringComparison.Ordinal))
            {
                continue;
            }
            if (index + 1 == ordered.Count)
                return null;

            AddonVideo next = ordered[index + 1];
            int currentSeason = SeriesSeason(ordered[index]);
            int nextSeason = SeriesSeason(next);
            bool released = next.Released is not DateTimeOffset nextReleased ||
                nextReleased <= now;
            return (nextSeason != 0 || currentSeason == nextSeason) && released
                ? next
                : null;
        }

        return null;
    }

    // core reads a video without series info (season and episode) as season 0.
    private static int SeriesSeason(AddonVideo video) =>
        video.Season is int season && video.Episode is not null ? season : 0;
}
