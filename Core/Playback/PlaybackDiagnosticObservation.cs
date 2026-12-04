using System;
using System.Collections.Generic;
using Stremio.Diagnostics;

namespace Stremio.Playback;

public sealed record PlaybackDiagnosticObservation(
    DateTimeOffset ObservedAtUtc,
    string State,
    double PositionSeconds,
    double DurationSeconds,
    double PlaybackRate,
    int? ReportedBufferedRangeCount,
    double? ReportedBufferedAheadSeconds,
    long AppMemoryBytes,
    long AppMemoryLimitBytes)
{
    public TorrentBufferObservation? TorrentBuffer { get; init; }

    public PlaybackStallSnapshot? Stalls { get; init; }

    public PlaybackTimelineDiagnosticSnapshot? TimelineTrace { get; init; }
}

public static class PlaybackBufferedRanges
{
    // Only join ranges that cover the current position. A distant buffered seek
    // target must not be counted as playable data in front of the current frame.
    public static double AheadSeconds(
        double positionSeconds,
        IEnumerable<(double StartSeconds, double EndSeconds)> ranges)
    {
        var ordered = new List<(double StartSeconds, double EndSeconds)>(ranges);
        ordered.Sort((left, right) => left.StartSeconds.CompareTo(right.StartSeconds));
        double end = positionSeconds;
        foreach (var range in ordered)
        {
            if (range.StartSeconds > end)
                break;
            if (range.EndSeconds > end)
                end = range.EndSeconds;
        }
        return Math.Max(0, end - positionSeconds);
    }
}
