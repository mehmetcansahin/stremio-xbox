using System;
using System.Collections.Generic;
using System.Linq;
using Stremio.Account;
using Stremio.Addons;
using Stremio.Playback;

namespace Stremio.Library;

/// <summary>
/// What the watched actions write on a card: the card menu's Mark
/// watched/unwatched and Dismiss, the details page's watched button, and
/// the episode and season toggles of the episode picker. Each one stamps
/// the change time; the title's marks and Dismiss also clear the
/// new-episode badge, an episode's or a season's mark does not. The shell
/// then copies the card to the Library, saves and pushes it.
/// </summary>
internal static class StremioWatchedState
{
    /// <summary>
    /// Whether the title is watched, as core's LibraryItem::watched: it has
    /// a watch count (times_watched > 0). The card menu, the Discover
    /// preview, the Library's watched filters and the details' title button
    /// read it; how far the title is played does not decide it.
    /// </summary>
    public static bool IsTitleWatched(IStremioAccountMediaCard card) =>
        card.TimesWatched > 0;

    /// <summary>
    /// The card menu's and the Discover preview's Mark watched/unwatched, as
    /// core's mark_as_watched: a watched title loses its watch count, any
    /// other title is watched once more and last watched now. Neither
    /// touches the resume point or the episode marks, so Continue Watching
    /// keeps a title in progress.
    /// </summary>
    public static void ToggleCard(IStremioAccountMediaCard card, DateTimeOffset now)
    {
        if (IsTitleWatched(card))
        {
            card.TimesWatched = 0;
        }
        else
        {
            card.TimesWatched = Math.Max(1, card.TimesWatched + 1);
            card.LastWatched = now;
        }
        card.ModifiedAt = now;
        card.NotificationCount = 0;
    }

    /// <summary>
    /// Builds before <see cref="IsTitleWatched"/> read a title as watched
    /// from its progress (70 %), and playback counted a watch only at the
    /// end of a video; the account push filled the count in. Gives each of
    /// <paramref name="cards"/> those builds saved as watched with no count
    /// the count, so it still reads as watched. The change time stays, as
    /// the push those builds made carried the same count. Returns whether
    /// a card changed.
    /// </summary>
    public static bool CountLegacyWatched<TCard>(IEnumerable<TCard> cards)
        where TCard : IStremioAccountMediaCard
    {
        bool changed = false;
        foreach (TCard card in cards)
        {
            if (IsTitleWatched(card) ||
                !PlaybackProgressPolicy.PassesWatchedThreshold(card.Progress))
            {
                continue;
            }
            card.TimesWatched = 1;
            changed = true;
        }
        return changed;
    }

    /// <summary>
    /// Whether a card saved before cards kept core's flagged_watched had its
    /// video's watch counted already, so a replay of that video does not
    /// count it again. Those builds counted a watch at the watched threshold
    /// (70 %), so a card at or past it was counted on this pass; and their
    /// push flagged a movie with a watch count, as the account record still
    /// holds it.
    /// </summary>
    public static bool CountedBeforeTheFlag(string type, double progress, int timesWatched) =>
        PlaybackProgressPolicy.PassesWatchedThreshold(progress) ||
        string.Equals(type, "movie", StringComparison.OrdinalIgnoreCase) && timesWatched > 0;

    /// <summary>
    /// The card menu's Dismiss: drops the resume point, so the title leaves
    /// Continue Watching.
    /// </summary>
    public static void Dismiss(IStremioAccountMediaCard card, DateTimeOffset now)
    {
        card.Progress = 0;
        card.ResumePosition = TimeSpan.Zero;
        card.ResumeDuration = TimeSpan.Zero;
        card.LastWatched = now;
        card.ModifiedAt = card.LastWatched.Value;
        card.NotificationCount = 0;
    }

    /// <summary>
    /// Whether the details page shows the selected video as watched: an
    /// episode by its bit in the watched field, a movie (or a video that is
    /// not one of the episodes) by the title (<see cref="IsTitleWatched"/>).
    /// </summary>
    public static bool IsDetailWatched(
        IStremioAccountMediaCard card,
        AddonMetaDetails? details,
        string? selectedVideoId)
    {
        if (!IsEpisode(details, selectedVideoId))
            return IsTitleWatched(card);

        StremioWatchedBitField watched = StremioWatchedBitField.ParseOrCreate(
            card.WatchedField,
            details!.Videos);
        return watched.IsWatched(selectedVideoId!);
    }

    /// <summary>
    /// The details page's watched button: flips what
    /// <see cref="IsDetailWatched"/> shows. A movie (or a video that is not
    /// one of the episodes) is the title's mark, as the official details'
    /// MarkAsWatched: <see cref="ToggleCard"/>. A selected episode is that
    /// episode's mark, <see cref="ToggleEpisode"/>, so the watch count stays.
    /// <paramref name="libraryCard"/>, the Library's card for the title,
    /// gets what the mark wrote.
    /// </summary>
    public static StremioDetailWatchedChange ToggleDetail(
        IStremioAccountMediaCard card,
        IStremioAccountMediaCard? libraryCard,
        AddonMetaDetails? details,
        string? selectedVideoId,
        DateTimeOffset now)
    {
        if (!IsEpisode(details, selectedVideoId))
        {
            ToggleCard(card, now);
            if (libraryCard is not null)
            {
                libraryCard.TimesWatched = card.TimesWatched;
                libraryCard.LastWatched = card.LastWatched;
                libraryCard.NotificationCount = 0;
            }
            return new StremioDetailWatchedChange(IsTitleWatched(card), false);
        }

        bool watched = ToggleEpisode(card, details!, selectedVideoId!, now);
        if (libraryCard is not null)
        {
            libraryCard.WatchedField = card.WatchedField;
            libraryCard.LastWatched = card.LastWatched;
            libraryCard.ResumeVideoId = card.ResumeVideoId;
            libraryCard.FlaggedWatched = card.FlaggedWatched;
            libraryCard.ResumePosition = card.ResumePosition;
            libraryCard.Progress = card.Progress;
        }

        return new StremioDetailWatchedChange(watched, true);
    }

    /// <summary>
    /// An episode's watched mark (the episode picker's toggle, or the
    /// details' button on a selected episode), as core's MarkVideoAsWatched
    /// and mark_video_as_watched: flips the episode's bit, and a watched
    /// episode moves last watched up to its release date, never back.
    /// Marking the record's own video (<c>ResumeVideoId</c>) watched moves
    /// Continue Watching on to the next episode at 1 ms (core
    /// advance_to_video), or drops the resume point when there is none.
    /// The watch count, the new-episode badge and the other episodes stay.
    /// Returns whether it is now watched.
    /// </summary>
    public static bool ToggleEpisode(
        IStremioAccountMediaCard card,
        AddonMetaDetails details,
        string episodeId,
        DateTimeOffset now)
    {
        StremioWatchedBitField watched = StremioWatchedBitField.ParseOrCreate(
            card.WatchedField,
            details.Videos);
        bool markWatched = !watched.IsWatched(episodeId);
        watched.SetWatched(episodeId, markWatched);
        card.WatchedField = watched.Serialize();
        if (markWatched)
        {
            AddonVideo? episode = details.Videos.FirstOrDefault(video => string.Equals(
                video.Id,
                episodeId,
                StringComparison.Ordinal));
            card.LastWatched = LastWatchedUpTo(card.LastWatched, episode?.Released);
            if (string.Equals(card.ResumeVideoId, episodeId, StringComparison.Ordinal))
                MoveOnFrom(card, details, episodeId, now);
        }
        card.ModifiedAt = now;
        return markWatched;
    }

    /// <summary>
    /// The episode picker's season toggle, as core's MarkSeasonAsWatched and
    /// mark_videos_as_watched: marks every episode of
    /// <paramref name="season"/> watched, or unwatched when all of them
    /// already are. Marking watched moves last watched up to the release
    /// date of the season's last episode, never back. The resume point, the
    /// watch count and the new-episode badge stay. Returns whether the
    /// season is now watched, or null, with nothing changed, when the
    /// season has no episodes.
    /// </summary>
    public static bool? ToggleSeason(
        IStremioAccountMediaCard card,
        AddonMetaDetails details,
        int season,
        DateTimeOffset now)
    {
        IReadOnlyList<AddonVideo> episodes = EpisodeSelection.GetEpisodes(
            details,
            season);
        if (episodes.Count == 0)
            return null;

        StremioWatchedBitField watched = StremioWatchedBitField.ParseOrCreate(
            card.WatchedField,
            details.Videos);
        bool markWatched = !episodes.All(episode => watched.IsWatched(episode.Id));
        foreach (AddonVideo episode in episodes)
            watched.SetWatched(episode.Id, markWatched);
        card.WatchedField = watched.Serialize();
        if (markWatched)
            card.LastWatched = LastWatchedUpTo(card.LastWatched, episodes[^1].Released);
        card.ModifiedAt = now;
        return markWatched;
    }

    // Core's mark_video(s)_as_watched: a watched mark moves last_watched up
    // to the video's release date, never back; with no last_watched yet it
    // takes the release date, if any.
    private static DateTimeOffset? LastWatchedUpTo(
        DateTimeOffset? lastWatched,
        DateTimeOffset? released) =>
        lastWatched is not DateTimeOffset last
            ? released
            : released is DateTimeOffset date && last < date ? date : last;

    // Core's MarkVideoAsWatched on the record's own video: advance_to_video
    // to the next one (MetaItem::next_video) at 1 ms, so Continue Watching
    // waits there and that video's watch is not counted yet
    // (flagged_watched 0, time_watched 0), or time_offset 0 when there is no
    // next video.
    // The progress follows the resume point.
    private static void MoveOnFrom(
        IStremioAccountMediaCard card,
        AddonMetaDetails details,
        string videoId,
        DateTimeOffset now)
    {
        AddonVideo? nextVideo = EpisodeSelection.GetNextEpisode(details, videoId, now);
        if (nextVideo is null)
        {
            card.ResumePosition = TimeSpan.Zero;
        }
        else
        {
            card.ResumeVideoId = nextVideo.Id;
            card.ResumePosition = StremioPlaybackProgress.NextVideoResumePosition;
            card.FlaggedWatched = false;
            card.TimeWatched = TimeSpan.Zero;
        }
        card.Progress = PlaybackProgressPolicy.CalculatePercent(
            card.ResumePosition,
            card.ResumeDuration);
    }

    private static bool IsEpisode(AddonMetaDetails? details, string? videoId) =>
        details is not null &&
        !string.IsNullOrWhiteSpace(videoId) &&
        details.Videos.Any(video => string.Equals(
            video.Id,
            videoId,
            StringComparison.Ordinal));
}

/// <param name="Watched">Whether the selected video is now watched.</param>
/// <param name="EpisodeChanged">
/// Whether the selected video is an episode whose bit changed, so the
/// season's episode list needs drawing again.
/// </param>
internal readonly record struct StremioDetailWatchedChange(
    bool Watched,
    bool EpisodeChanged);
