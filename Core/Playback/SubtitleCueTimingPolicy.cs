using System;

namespace Stremio.Playback;

public static class SubtitleCueTimingPolicy
{
    private static readonly TimeSpan OpenEndedDuration = TimeSpan.FromDays(1);

    /// <summary>
    /// Tests the original cue's half-open time window after applying the user's delay
    /// once. Reading the current position also works after seeking or while paused.
    /// </summary>
    public static bool IsActive(TimeSpan start, TimeSpan duration, TimeSpan position, TimeSpan delay)
    {
        if (duration <= TimeSpan.Zero)
            return false;

        // Wider arithmetic avoids overflow without rounding ticks or clipping a
        // negatively shifted cue at zero (which would incorrectly extend its end).
        Int128 elapsed = (Int128)position.Ticks - start.Ticks - delay.Ticks;
        return elapsed >= 0 && elapsed < duration.Ticks;
    }

    /// <summary>
    /// In-band CEA-608 captions (HLS CC1) arrive with TimeSpan.MaxValue as their
    /// duration; the platform ends each one with CueExited when the caption is
    /// erased or replaced. A day or more is read the same way, since no authored
    /// subtitle lasts that long.
    /// </summary>
    public static bool IsOpenEnded(TimeSpan duration) => duration >= OpenEndedDuration;

    /// <summary>
    /// Without a delay an open-ended cue is shown exactly while the platform lists
    /// it as active. A delay shifts it to the window between its start and the end
    /// the platform reported; until that end is known the window stays open while
    /// the platform still lists the cue. A cue the platform dropped without an end
    /// (a seek or a track change) is not shown.
    /// </summary>
    public static bool IsOpenEndedActive(
        TimeSpan start, TimeSpan? end, bool platformActive, TimeSpan position, TimeSpan delay)
    {
        if (delay == TimeSpan.Zero)
            return platformActive;

        Int128 elapsed = (Int128)position.Ticks - start.Ticks - delay.Ticks;
        if (elapsed < 0)
            return false;
        return end is { } platformEnd
            ? elapsed < (Int128)platformEnd.Ticks - start.Ticks
            : platformActive;
    }

    /// <summary>
    /// How long the last caption stays after the platform erased it, unless the
    /// next caption starts first. CEA-608 pop-on captions are erased about a
    /// second after they appear; bipbop's arrive 1.5-3.5 s apart, so the screen
    /// flashed blank between them on QA 1.0.4.489. Four seconds bridge those
    /// gaps and keep a caption up about five seconds in all, within the usual
    /// six to seven second limit for one subtitle; a longer silence still clears.
    /// </summary>
    public static TimeSpan CaptionHold { get; } = TimeSpan.FromSeconds(4);

    /// <summary>Where the hold after an erased caption runs out, without overflowing.</summary>
    public static TimeSpan HoldEnd(TimeSpan end) =>
        end > TimeSpan.MaxValue - CaptionHold ? TimeSpan.MaxValue : end + CaptionHold;

    /// <summary>
    /// How long an ended open-ended caption stays cached after it can no
    /// longer show at the current position, so repeated subtitle-delay steps
    /// still find it. Older ones leave the cache: in-band captions arrive for
    /// as long as the stream plays.
    /// </summary>
    public static TimeSpan EndedCaptionRetention { get; } = TimeSpan.FromSeconds(30);

    /// <summary>Tests a held caption's window, from its erase to its hold end, after the delay.</summary>
    public static bool IsHeld(TimeSpan end, TimeSpan holdEnd, TimeSpan position, TimeSpan delay)
    {
        Int128 elapsed = (Int128)position.Ticks - end.Ticks - delay.Ticks;
        return elapsed >= 0 && elapsed < (Int128)holdEnd.Ticks - end.Ticks;
    }
}
