using System;

namespace Stremio.Diagnostics;

// Sampled lack of timeline progress, not a diagnosis of the network or decoder.
public sealed record PlaybackStallSnapshot(
    long Count,
    double TotalMilliseconds,
    double LongestMilliseconds,
    double ActiveMilliseconds,
    double ObservedPlayingMilliseconds,
    double AdvancedSeconds,
    long DiscardedSampleGaps);

public sealed class PlaybackStallDiagnostics
{
    public const double ThresholdMilliseconds = 1000;
    public const double MaximumSampleGapMilliseconds = 5000;
    private readonly TimeProvider clock;
    private long? previousTimestamp;
    private double previousPosition;
    private bool hasProgress;
    private bool countedCurrentStall;
    private double stalledMilliseconds;
    private long count;
    private double totalMilliseconds;
    private double longestMilliseconds;
    private double observedPlayingMilliseconds;
    private double advancedSeconds;
    private long discardedSampleGaps;

    public PlaybackStallDiagnostics(TimeProvider? clock = null) =>
        this.clock = clock ?? TimeProvider.System;

    public PlaybackStallSnapshot Observe(
        double positionSeconds,
        double playbackRate,
        bool playbackExpected,
        bool isSeeking)
    {
        if (!playbackExpected || isSeeking || !double.IsFinite(positionSeconds) ||
            positionSeconds < 0 || !double.IsFinite(playbackRate) || playbackRate <= 0)
        {
            ResetObservation();
            return Capture();
        }

        long now = clock.GetTimestamp();
        if (previousTimestamp is { } previous)
        {
            double elapsed = clock.GetElapsedTime(previous, now).TotalMilliseconds;
            double progress = positionSeconds - previousPosition;
            if (elapsed <= 0)
                return Capture();
            // A suspended diagnostics timer cannot establish what happened in
            // the gap. Timeline jumps also must not masquerade as progress.
            if (elapsed > MaximumSampleGapMilliseconds || progress < -0.01 ||
                progress > elapsed / 1000 * playbackRate + 1)
            {
                if (elapsed > MaximumSampleGapMilliseconds)
                    discardedSampleGaps++;
                ResetObservation();
            }
            else
            {
                if (progress > 0.01)
                {
                    hasProgress = true;
                    advancedSeconds += progress;
                    stalledMilliseconds = 0;
                    countedCurrentStall = false;
                }
                else if (hasProgress)
                {
                    stalledMilliseconds += elapsed;
                    if (stalledMilliseconds >= ThresholdMilliseconds)
                    {
                        if (!countedCurrentStall)
                        {
                            count++;
                            totalMilliseconds += stalledMilliseconds;
                            countedCurrentStall = true;
                        }
                        else
                            totalMilliseconds += elapsed;
                        longestMilliseconds = Math.Max(longestMilliseconds, stalledMilliseconds);
                    }
                }
                if (hasProgress)
                    observedPlayingMilliseconds += elapsed;
            }
        }
        previousTimestamp = now;
        previousPosition = positionSeconds;
        return Capture();
    }

    // A pause/seek abandons the uncertain interval, preserving session totals.
    // Require fresh progress afterward so startup and seek latency are excluded.
    public void ResetObservation()
    {
        previousTimestamp = null;
        hasProgress = false;
        stalledMilliseconds = 0;
        countedCurrentStall = false;
    }

    public void Reset()
    {
        ResetObservation();
        count = 0;
        totalMilliseconds = 0;
        longestMilliseconds = 0;
        observedPlayingMilliseconds = 0;
        advancedSeconds = 0;
        discardedSampleGaps = 0;
    }

    private PlaybackStallSnapshot Capture() => new(
        count, totalMilliseconds, longestMilliseconds,
        countedCurrentStall ? stalledMilliseconds : 0,
        observedPlayingMilliseconds, advancedSeconds, discardedSampleGaps);
}
