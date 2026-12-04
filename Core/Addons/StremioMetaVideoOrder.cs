using System;
using System.Collections.Generic;
using System.Linq;

namespace Stremio.Addons;

/// <summary>
/// The order stremio-core keeps a meta item's videos in (MetaItem's
/// VideoSortedVecAdapter over a list made unique by video id): episodes by
/// season with specials (season 0) last, then by episode; other videos after
/// them by release date, oldest first for a series and newest first
/// otherwise; undated ones last.
/// </summary>
public static class StremioMetaVideoOrder
{
    public static IReadOnlyList<AddonVideo> Sort(IReadOnlyList<AddonVideo> videos)
    {
        ArgumentNullException.ThrowIfNull(videos);
        AddonVideo[] unique = videos
            .GroupBy(video => video.Id, StringComparer.Ordinal)
            .Select(group => group.First())
            .ToArray();
        bool isSeries = unique.Any(HasSeriesInfo);
        // OrderBy is stable, like core's sort.
        return unique
            .OrderBy(video => video, Comparer<AddonVideo>.Create((a, b) => Compare(a, b, isSeries)))
            .ToArray();
    }

    /// <summary>
    /// The video ids in the order of core's LibraryItemState::watched_bitfield:
    /// the meta order (<see cref="Sort"/>), then stably by season, episode and
    /// release time, each first when missing, so specials (season 0) lead.
    /// </summary>
    public static string[] WatchedFieldIds(IReadOnlyList<AddonVideo> videos) =>
        Sort(videos)
            .OrderBy(video => HasSeriesInfo(video) ? video.Season!.Value : long.MinValue)
            .ThenBy(video => HasSeriesInfo(video) ? video.Episode!.Value : long.MinValue)
            .ThenBy(video => video.Released?.ToUnixTimeMilliseconds() ?? long.MinValue)
            .Select(video => video.Id)
            .ToArray();

    private static int Compare(AddonVideo a, AddonVideo b, bool isSeries)
    {
        if (HasSeriesInfo(a) && HasSeriesInfo(b))
        {
            int season = SeasonKey(a).CompareTo(SeasonKey(b));
            return season != 0 ? season : a.Episode!.Value.CompareTo(b.Episode!.Value);
        }
        if (HasSeriesInfo(a))
            return -1;
        if (HasSeriesInfo(b))
            return 1;
        if (a.Released is { } aReleased && b.Released is { } bReleased)
            return isSeries ? aReleased.CompareTo(bReleased) : bReleased.CompareTo(aReleased);
        if (a.Released is not null)
            return -1;
        return b.Released is not null ? 1 : 0;
    }

    // core's SeriesInfo needs both numbers.
    private static bool HasSeriesInfo(AddonVideo video) =>
        video.Season is not null && video.Episode is not null;

    private static long SeasonKey(AddonVideo video) =>
        video.Season == 0 ? long.MaxValue : video.Season!.Value;
}
