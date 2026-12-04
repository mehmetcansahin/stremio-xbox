using System;
using System.Text.Json;
using Stremio.Playback;
using Stremio.Torrents;

namespace Stremio.Diagnostics;

/// <summary>
/// Position/stall sampling for URI (HTTP, HLS, packaged fixture) playback,
/// which has no torrent sampler. One run per player session. Each tick the
/// UI thread calls <see cref="Track"/>, captures an observation with
/// <see cref="Stalls"/> when <see cref="IsActive"/>, then calls
/// <see cref="Sample"/>. The sampler owns its stall state, so it never
/// advances the torrent sampler's.
/// </summary>
public sealed class QaPlaybackSampler
{
    public const string SampleSchema = "stremio.http-playback.sample.v1";
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(1);
    private readonly TimeProvider clock;
    private long? generation;
    private string? source;
    private long run, sequence, missing, startedTimestamp;
    private PlaybackDiagnosticObservation? last;

    public QaPlaybackSampler(TimeProvider? clock = null)
    {
        this.clock = clock ?? TimeProvider.System;
        Stalls = new PlaybackStallDiagnostics(this.clock);
    }

    public PlaybackStallDiagnostics Stalls { get; }

    public bool IsActive => generation is not null;

    /// <summary>
    /// Follows the current URI playback session; <paramref name="source"/> is
    /// null when nothing (or a torrent stream) plays. Returns the summary of a
    /// run that just ended.
    /// </summary>
    public QaDiagnosticRecord? Track(long? playbackGeneration, Uri? source)
    {
        if (source is null)
            playbackGeneration = null;
        if (playbackGeneration == generation)
            return null;

        QaDiagnosticRecord? ended = generation is null ? null : new QaPlaybackEndRecord(
            run, sequence, missing, ElapsedMilliseconds(), last)
        {
            Utc = clock.GetUtcNow(),
        };
        generation = playbackGeneration;
        last = null;
        sequence = 0;
        missing = 0;
        Stalls.Reset();
        if (generation is not null)
        {
            run++;
            startedTimestamp = clock.GetTimestamp();
            this.source = source!.OriginalString;
        }
        return ended;
    }

    /// <summary>Returns the sample to log; null outside a run or when the capture failed.</summary>
    public QaDiagnosticRecord? Sample(PlaybackDiagnosticObservation? observation)
    {
        if (generation is null)
            return null;
        if (observation is null)
        {
            missing++;
            return null;
        }

        last = observation;
        sequence++;
        return new QaPlaybackSampleRecord(run, sequence, ElapsedMilliseconds(),
            sequence == 1 ? source : null, observation)
        {
            Utc = clock.GetUtcNow(),
        };
    }

    private long ElapsedMilliseconds() =>
        (long)clock.GetElapsedTime(startedTimestamp).TotalMilliseconds;
}

/// <summary>
/// One sampler tick. <c>sample</c> follows the torrent sampler's sample
/// shape (<c>stremio.torrent-experiment.sample.v1</c>): the same
/// <c>playback</c> object, with the torrent-only parts null.
/// </summary>
public sealed class QaPlaybackSampleRecord(long run, long sequence, long elapsedMilliseconds,
    string? source, PlaybackDiagnosticObservation observation) : QaDiagnosticRecord("http-playback-sample")
{
    public long Run { get; } = run;
    public long Sequence { get; } = sequence;
    public long ElapsedMilliseconds { get; } = elapsedMilliseconds;
    public string? Source { get; } = source;
    public PlaybackDiagnosticObservation Observation { get; } = observation;

    public override void WriteFields(Utf8JsonWriter json, string redactionSalt)
    {
        json.WriteNumber("run", Run);
        json.WriteNumber("sequence", Sequence);
        if (Source is not null)
            json.WriteString("source", QaDiagnosticRedaction.RedactUrl(Source, redactionSalt));
        json.WriteStartObject("sample");
        json.WriteString("schema", QaPlaybackSampler.SampleSchema);
        json.WriteString("timestampUtc", Utc);
        json.WriteNumber("elapsedMilliseconds", ElapsedMilliseconds);
        json.WritePropertyName("playback");
        // The observation is this tick's own capture, so its age is the capture latency.
        QaPlaybackJson.WritePlayback(json, Observation,
            Math.Max(0, (Utc - Observation.ObservedAtUtc).TotalMilliseconds));
        json.WriteEndObject();
    }
}

public sealed class QaPlaybackEndRecord(long run, long samples, long missingSamples,
    long elapsedMilliseconds, PlaybackDiagnosticObservation? last)
    : QaDiagnosticRecord("http-playback-end")
{
    public long Run { get; } = run;
    public long Samples { get; } = samples;
    public long MissingSamples { get; } = missingSamples;
    public long ElapsedMilliseconds { get; } = elapsedMilliseconds;
    public PlaybackDiagnosticObservation? Last { get; } = last;

    public override void WriteFields(Utf8JsonWriter json, string redactionSalt)
    {
        json.WriteNumber("run", Run);
        json.WriteNumber("samples", Samples);
        json.WriteNumber("missingSamples", MissingSamples);
        json.WriteNumber("elapsedMilliseconds", ElapsedMilliseconds);
        if (Last is { } last)
        {
            json.WriteString("lastState", TorrentExperimentRedaction.NormalizeCode(last.State, "unknown"));
            QaPlaybackJson.WriteFiniteOrNull(json, "lastPositionSeconds", last.PositionSeconds);
            QaPlaybackJson.WriteFiniteOrNull(json, "lastDurationSeconds", last.DurationSeconds);
        }
        QaPlaybackJson.WriteStalls(json, Last?.Stalls);
    }
}

/// <summary>The torrent sample's <c>playback</c> object, field for field.</summary>
internal static class QaPlaybackJson
{
    public static void WritePlayback(Utf8JsonWriter json, PlaybackDiagnosticObservation playback,
        double? observationAgeMilliseconds)
    {
        json.WriteStartObject();
        json.WriteString("observedAtUtc", playback.ObservedAtUtc);
        WriteFiniteOrNull(json, "observationAgeMilliseconds", observationAgeMilliseconds);
        json.WriteString("state", TorrentExperimentRedaction.NormalizeCode(playback.State, "unknown"));
        WriteFiniteOrNull(json, "positionSeconds", playback.PositionSeconds);
        WriteFiniteOrNull(json, "durationSeconds", playback.DurationSeconds);
        WriteFiniteOrNull(json, "rate", playback.PlaybackRate);
        if (playback.ReportedBufferedRangeCount is { } ranges)
            json.WriteNumber("reportedBufferedRangeCount", ranges);
        else
            json.WriteNull("reportedBufferedRangeCount");
        WriteFiniteOrNull(json, "reportedBufferedAheadSeconds", playback.ReportedBufferedAheadSeconds);
        json.WriteNumber("appMemoryBytes", playback.AppMemoryBytes);
        json.WriteNumber("appMemoryLimitBytes", playback.AppMemoryLimitBytes);
        WriteStalls(json, playback.Stalls);
        // URI playback has no metadata side channel, timeline trace or torrent buffer.
        json.WriteNull("metadataObservedAtUtc");
        json.WriteNull("metadataObservationAgeMilliseconds");
        json.WriteNull("timelineTrace");
        json.WriteNull("torrentBuffer");
        json.WriteEndObject();
    }

    public static void WriteStalls(Utf8JsonWriter json, PlaybackStallSnapshot? stalls)
    {
        json.WritePropertyName("stalls");
        if (stalls is null)
        {
            json.WriteNullValue();
            return;
        }
        json.WriteStartObject();
        json.WriteString("measurement", "sampled_no_timeline_progress");
        json.WriteNumber("thresholdMilliseconds", PlaybackStallDiagnostics.ThresholdMilliseconds);
        json.WriteNumber("count", stalls.Count);
        json.WriteNumber("totalMilliseconds", stalls.TotalMilliseconds);
        json.WriteNumber("longestMilliseconds", stalls.LongestMilliseconds);
        json.WriteNumber("activeMilliseconds", stalls.ActiveMilliseconds);
        json.WriteNumber("observedPlayingMilliseconds", stalls.ObservedPlayingMilliseconds);
        json.WriteNumber("advancedSeconds", stalls.AdvancedSeconds);
        json.WriteNumber("discardedSampleGaps", stalls.DiscardedSampleGaps);
        json.WriteEndObject();
    }

    public static void WriteFiniteOrNull(Utf8JsonWriter json, string name, double? value)
    {
        if (value is { } number && double.IsFinite(number))
            json.WriteNumber(name, number);
        else
            json.WriteNull(name);
    }
}
