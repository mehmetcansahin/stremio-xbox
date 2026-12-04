using System;

namespace Stremio.Playback;

// Position is a native timeline observation, not a rendered-frame counter.
// Require measured forward movement so assigning a seek target cannot count as
// the first playback progress. Never infer playback from torrent read-ahead.
public sealed class PlaybackProgressTracker(TimeProvider? timeProvider = null)
{
    private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;
    private long? baselineTimestamp;
    private double baselinePosition;

    public void Reset() => baselineTimestamp = null;

    public bool Observe(TimeSpan position, bool isPlaying, bool seekPending, double playbackRate = 1)
    {
        if (!isPlaying || seekPending || !double.IsFinite(playbackRate) || playbackRate <= 0)
        {
            Reset();
            return false;
        }

        long now = clock.GetTimestamp();
        double seconds = position.TotalSeconds;
        if (!baselineTimestamp.HasValue)
        {
            SetBaseline(now, seconds);
            return false;
        }

        double elapsed = clock.GetElapsedTime(baselineTimestamp.Value, now).TotalSeconds;
        double delta = seconds - baselinePosition;
        if (delta < 0 || delta > elapsed * playbackRate * 2 + 0.250)
        {
            SetBaseline(now, seconds);
            return false;
        }
        if (elapsed < 0.025 || delta < 0.020)
            return false;

        SetBaseline(now, seconds);
        return true;
    }

    private void SetBaseline(long timestamp, double seconds)
    {
        baselineTimestamp = timestamp;
        baselinePosition = seconds;
    }
}
