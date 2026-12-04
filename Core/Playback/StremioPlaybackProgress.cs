using System;
using System.Linq;
using Stremio.Account;
using Stremio.Addons;
using Stremio.Library;

namespace Stremio.Playback;

/// <summary>
/// What playback writes on the playing card: where a source resumes, the
/// card's state when a source starts, its place in the video while it plays
/// and its watched state when the video ends. The shell then updates
/// Continue Watching, saves and pushes the card.
/// </summary>
internal static class StremioPlaybackProgress
{
    /// <summary>
    /// Where a source of <paramref name="videoId"/> starts: the card's resume
    /// position when the card resumes that video and is still in Continue
    /// Watching, else null (from the beginning).
    /// </summary>
    public static TimeSpan? ResumePosition(
        IStremioAccountMediaCard card,
        string videoId) =>
        string.Equals(card.ResumeVideoId, videoId, StringComparison.Ordinal) &&
        PlaybackProgressPolicy.ShouldContinueWatching(card.Progress)
            ? card.ResumePosition
            : null;

    /// <summary>
    /// A source of <paramref name="videoId"/> started: the card was watched
    /// now and loses its new-episode badge, and it resumes at that video with
    /// at least 1 % progress, so Continue Watching shows it. Another video
    /// than the card's is not counted yet (<see cref="PlayVideo"/>) and has
    /// no place of its own until the first <see cref="Capture"/>: the other
    /// video's resume point and duration are dropped, and a card in progress
    /// there starts this video at 1 %; a finished card stays out of Continue
    /// Watching until then. The same video keeps its place.
    /// <paramref name="libraryCard"/>, the Library's card for the title,
    /// gets the watch time and loses its badge too.
    /// </summary>
    public static void Start(
        IStremioAccountMediaCard card,
        IStremioAccountMediaCard? libraryCard,
        string videoId,
        DateTimeOffset now)
    {
        card.LastWatched = now;
        card.NotificationCount = 0;
        if (libraryCard is not null)
        {
            libraryCard.LastWatched = card.LastWatched;
            libraryCard.NotificationCount = 0;
        }
        if (!string.Equals(card.ResumeVideoId, videoId, StringComparison.Ordinal))
        {
            card.ResumePosition = TimeSpan.Zero;
            card.ResumeDuration = TimeSpan.Zero;
            if (PlaybackProgressPolicy.ShouldContinueWatching(card.Progress))
                card.Progress = 0;
        }
        card.Progress = Math.Max(card.Progress, 1);
        PlayVideo(card, videoId);
    }

    /// <summary>
    /// The playing card's place in <paramref name="videoId"/> (the card's
    /// own id for a movie): its progress, resume point and watch time, also
    /// on <paramref name="libraryCard"/>. When the video passes the watched
    /// threshold the title is watched once more, once per video, as core's
    /// player counts times_watched in TimeChanged (<see cref="CountWatch"/>).
    /// Returns the progress, or 0 with no card changed while the timeline
    /// has no position or duration yet.
    /// </summary>
    public static double Capture(
        IStremioAccountMediaCard card,
        IStremioAccountMediaCard? libraryCard,
        string? videoId,
        TimeSpan position,
        TimeSpan? duration,
        DateTimeOffset now)
    {
        double progress = PlaybackProgressPolicy.CalculatePercent(
            position,
            duration);
        if (progress <= 0)
            return 0;

        PlayVideo(card, videoId ?? card.Id);
        bool counted =
            PlaybackProgressPolicy.PassesWatchedThreshold(progress) &&
            CountWatch(card);
        card.Progress = progress;
        card.ResumePosition = position;
        card.ResumeDuration = duration ?? TimeSpan.Zero;
        card.TimeWatched = position;
        card.ModifiedAt = now;
        card.LastWatched = card.ModifiedAt;
        card.NotificationCount = 0;
        if (libraryCard is not null)
        {
            libraryCard.Progress = progress;
            libraryCard.ResumeVideoId = card.ResumeVideoId;
            libraryCard.FlaggedWatched = card.FlaggedWatched;
            libraryCard.ResumePosition = card.ResumePosition;
            libraryCard.ResumeDuration = card.ResumeDuration;
            libraryCard.TimeWatched = card.TimeWatched;
            if (counted)
                libraryCard.TimesWatched = card.TimesWatched;
            libraryCard.ModifiedAt = card.ModifiedAt;
            libraryCard.LastWatched = card.LastWatched;
            libraryCard.NotificationCount = 0;
        }
        return progress;
    }

    /// <summary>
    /// Whether <paramref name="progress"/> reached another whole percent
    /// since the last save. <paramref name="lastSavedPercent"/> follows it.
    /// </summary>
    public static bool ShouldSave(double progress, ref int lastSavedPercent)
    {
        int wholePercent = (int)Math.Floor(progress);
        if (wholePercent == lastSavedPercent)
            return false;

        lastSavedPercent = wholePercent;
        return true;
    }

    /// <summary>
    /// <paramref name="completedVideoId"/> played to its end: the card loses
    /// its new-episode badge, and an episode of <paramref name="details"/>
    /// gets its watched bit. The title is watched once more unless the
    /// video's watch was counted already (<see cref="CountWatch"/>), by
    /// <see cref="Capture"/> past the watched threshold or an earlier pass.
    /// With a next video
    /// the card resumes the ended video at 1 ms, as official onEnded runs
    /// core NextVideo before the player moves on or closes, so Continue
    /// Watching keeps the title; else it is fully watched there with no
    /// resume point. Returns whether an episode's bit was set, so the
    /// episode list needs drawing again.
    /// </summary>
    public static bool Complete(
        IStremioAccountMediaCard card,
        AddonMetaDetails? details,
        string completedVideoId,
        TimeSpan duration,
        DateTimeOffset now)
    {
        bool hasNextVideo = details is not null &&
            !string.IsNullOrWhiteSpace(completedVideoId) &&
            EpisodeSelection.GetNextEpisode(details, completedVideoId, now) is not null;
        TimeSpan resumePosition = hasNextVideo ? NextVideoResumePosition : TimeSpan.Zero;
        card.Progress = hasNextVideo
            ? PlaybackProgressPolicy.CalculatePercent(resumePosition, duration)
            : 100;
        PlayVideo(card, completedVideoId);
        card.ResumePosition = resumePosition;
        card.ResumeDuration = duration;
        bool episodeWatched = details is not null && details.Videos.Any(video => string.Equals(
            video.Id,
            completedVideoId,
            StringComparison.Ordinal));
        if (episodeWatched)
        {
            StremioWatchedBitField watched = StremioWatchedBitField.ParseOrCreate(
                card.WatchedField,
                details!.Videos);
            watched.SetWatched(completedVideoId, true);
            card.WatchedField = watched.Serialize();
        }
        CountWatch(card);
        card.ModifiedAt = now;
        card.LastWatched = card.ModifiedAt;
        card.NotificationCount = 0;
        return episodeWatched;
    }

    /// <summary>
    /// The player closed on <paramref name="card"/>, as official Unload
    /// runs core item_state_update: a resume point past the credits (90 %
    /// of the video) is not kept. With a next video in
    /// <paramref name="details"/> the card resumes there at 1 ms, so
    /// Continue Watching moves on to it, with its watch not counted yet
    /// (core advance_to_video); else the title is finished with no resume
    /// point, so a replay starts from the beginning, and the video stays
    /// counted. <paramref name="libraryCard"/>, the Library's card for the
    /// title, follows. Returns whether the card changed.
    /// </summary>
    public static bool Unload(
        IStremioAccountMediaCard card,
        IStremioAccountMediaCard? libraryCard,
        AddonMetaDetails? details,
        DateTimeOffset now)
    {
        if (!PlaybackProgressPolicy.IsPastCredits(card.ResumePosition, card.ResumeDuration))
            return false;

        AddonVideo? nextVideo = details is null || string.IsNullOrWhiteSpace(card.ResumeVideoId)
            ? null
            : EpisodeSelection.GetNextEpisode(details, card.ResumeVideoId, now);
        if (nextVideo is null)
        {
            card.Progress = 100;
            card.ResumePosition = TimeSpan.Zero;
        }
        else
        {
            card.ResumeVideoId = nextVideo.Id;
            card.ResumePosition = NextVideoResumePosition;
            card.Progress = PlaybackProgressPolicy.CalculatePercent(
                card.ResumePosition,
                card.ResumeDuration);
            card.FlaggedWatched = false;
            // The next video's watch time starts again, also on the Library's card.
            card.TimeWatched = TimeSpan.Zero;
            if (libraryCard is not null)
                libraryCard.TimeWatched = card.TimeWatched;
        }
        card.ModifiedAt = now;
        if (libraryCard is not null)
        {
            libraryCard.Progress = card.Progress;
            libraryCard.ResumeVideoId = card.ResumeVideoId;
            libraryCard.ResumePosition = card.ResumePosition;
            libraryCard.FlaggedWatched = card.FlaggedWatched;
            libraryCard.ModifiedAt = card.ModifiedAt;
        }
        return true;
    }

    // Core NextVideo and advance_to_video set time_offset = 1 (ms), which
    // keeps the title in Continue Watching (time_offset > 0). An episode
    // mark on the record's own video moves on with it too.
    internal static readonly TimeSpan NextVideoResumePosition = TimeSpan.FromMilliseconds(1);

    // Core's TimeChanged on another video than the record's (the next
    // episode, or another one picked): video_id moves to it and
    // flagged_watched and time_watched reset, so that video counts a watch
    // once. The same video keeps its flag, however often it is played again.
    private static void PlayVideo(IStremioAccountMediaCard card, string videoId)
    {
        if (!string.Equals(card.ResumeVideoId, videoId, StringComparison.Ordinal))
        {
            card.FlaggedWatched = false;
            card.TimeWatched = TimeSpan.Zero;
        }
        card.ResumeVideoId = videoId;
    }

    // Core's TimeChanged past WATCHED_THRESHOLD_COEF (player.rs L580-596):
    // with flagged_watched 0 the title is watched once more and the video
    // is flagged; a flagged video counts nothing. Returns whether it counted.
    private static bool CountWatch(IStremioAccountMediaCard card)
    {
        if (card.FlaggedWatched)
            return false;
        card.FlaggedWatched = true;
        card.TimesWatched = Math.Max(1, card.TimesWatched + 1);
        return true;
    }
}
