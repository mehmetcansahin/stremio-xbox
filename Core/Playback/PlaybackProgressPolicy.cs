using System;

namespace Stremio.Playback;

public static class PlaybackProgressPolicy
{
    // Mirrors stremio-core's WATCHED_THRESHOLD_COEF (0.7).
    public const double WatchedThresholdPercent = 70;

    public const double CompleteThresholdPercent = 95;

    // Mirrors stremio-core's CREDITS_THRESHOLD_COEF (0.9).
    public const double CreditsThresholdPercent = 90;

    public static double CalculatePercent(TimeSpan position, TimeSpan? duration)
    {
        if (position <= TimeSpan.Zero || duration is null || duration <= TimeSpan.Zero)
            return 0;
        return Math.Clamp(
            position.TotalMilliseconds / duration.Value.TotalMilliseconds * 100,
            0,
            100);
    }

    // Where playback counts the playing video watched. A title is watched
    // by its watch count (StremioWatchedState.IsTitleWatched), not by this.
    public static bool PassesWatchedThreshold(double progressPercent) =>
        progressPercent >= WatchedThresholdPercent;

    public static bool ShouldContinueWatching(double progressPercent) =>
        progressPercent > 0 && progressPercent < CompleteThresholdPercent;

    // Core item_state_update: time_offset > duration * CREDITS_THRESHOLD_COEF.
    public static bool IsPastCredits(TimeSpan position, TimeSpan duration) =>
        position.TotalMilliseconds >
            duration.TotalMilliseconds * CreditsThresholdPercent / 100;
}
