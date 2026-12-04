using System;
using System.Collections.Generic;
using Stremio.Diagnostics;

namespace Stremio.Playback;

public sealed record PlaybackTimelineDiagnosticPoint(
    long Sequence, long Timestamp, DateTimeOffset ObservedAtUtc, string State,
    double PositionSeconds, double Rate, bool IsSeeking, PlaybackStallSnapshot Stalls);

public sealed record PlaybackTimelineDiagnosticSnapshot(
    long OriginTimestamp, DateTimeOffset OriginUtc, long TimestampFrequency,
    long CapturedTimestamp, IReadOnlyList<PlaybackTimelineDiagnosticPoint> Points);

// UI-only observations are copied here; background samplers never query WinRT.
// Eight entries cover two nominal seconds without a per-tick disk write.
public sealed class PlaybackTimelineDiagnostics
{
    public const int MaximumPoints = 8;
    private readonly object gate = new();
    private readonly TimeProvider clock;
    private readonly PlaybackStallDiagnostics stalls;
    private readonly Queue<PlaybackTimelineDiagnosticPoint> points = new(MaximumPoints);
    private long originTimestamp;
    private DateTimeOffset originUtc;
    private long sequence;

    public PlaybackTimelineDiagnostics(TimeProvider? clock = null)
    {
        this.clock = clock ?? TimeProvider.System;
        stalls = new PlaybackStallDiagnostics(this.clock);
        Reset();
    }

    public void Observe(string state, double position, double rate, bool playbackExpected, bool isSeeking)
    {
        if (!double.IsFinite(position) || position < 0 || !double.IsFinite(rate))
            return;
        lock (gate)
        {
            if (points.Count == MaximumPoints)
                points.Dequeue();
            points.Enqueue(new PlaybackTimelineDiagnosticPoint(++sequence,
                clock.GetTimestamp(), clock.GetUtcNow(), state, position, rate, isSeeking,
                stalls.Observe(position, rate, playbackExpected, isSeeking)));
        }
    }

    public PlaybackTimelineDiagnosticSnapshot Capture()
    {
        lock (gate)
            return new(originTimestamp, originUtc, clock.TimestampFrequency,
                clock.GetTimestamp(), points.ToArray());
    }

    public void Reset()
    {
        lock (gate)
        {
            points.Clear();
            sequence = 0;
            originTimestamp = clock.GetTimestamp();
            originUtc = clock.GetUtcNow();
            stalls.Reset();
        }
    }
}
