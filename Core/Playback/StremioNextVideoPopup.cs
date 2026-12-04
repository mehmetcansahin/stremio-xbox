using System;

namespace Stremio.Playback;

/// <summary>
/// When the player offers the next episode ("Coming up next"), as the
/// official clients do near the end of a video.
/// </summary>
internal static class StremioNextVideoPopup
{
    /// <summary>
    /// Whether the offer is due: the setting is on (not 0 seconds), the
    /// video has a duration, and what is left of it is more than nothing and
    /// at most <paramref name="popupDurationSeconds"/>.
    /// </summary>
    public static bool IsDue(
        int popupDurationSeconds,
        TimeSpan? duration,
        TimeSpan position)
    {
        if (popupDurationSeconds == 0 || duration is not TimeSpan total)
            return false;

        TimeSpan remaining = total - position;
        return remaining > TimeSpan.Zero &&
            remaining <= TimeSpan.FromSeconds(popupDurationSeconds);
    }
}
