using System;
using System.Diagnostics.CodeAnalysis;
using Stremio.Addons;

namespace Stremio.Playback;

/// <summary>
/// What the player does when its video plays to the end, as official
/// Player.js onEnded: with binge watching on it moves to the next video
/// (core MetaItem::next_video); with binge watching off, or with no next
/// video (a movie, a series' last episode, a link played without a title),
/// goBack closes the player on the page it was opened from.
/// </summary>
internal static class StremioPlaybackEnd
{
    /// <summary>
    /// Whether the player moves on from <paramref name="endedVideoId"/> to
    /// the next video of <paramref name="details"/>; false means it closes.
    /// </summary>
    public static bool MovesToNextVideo(
        [NotNullWhen(true)] AddonMetaDetails? details,
        string? endedVideoId,
        bool bingeWatching,
        DateTimeOffset now) =>
        bingeWatching &&
        details is not null &&
        !string.IsNullOrWhiteSpace(endedVideoId) &&
        EpisodeSelection.GetNextEpisode(details, endedVideoId, now) is not null;
}
