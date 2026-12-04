using System;

namespace Stremio.Playback;

public enum TorrentBufferAction { None, Pause, Play }

public sealed record TorrentBufferInput(
    long Epoch, bool HasCurrentRead, long ReadPosition, long FileLength,
    long ContiguousBytes, double PieceWaitMilliseconds,
    double PlaybackPositionSeconds, double DurationSeconds, double PlaybackRate,
    int PieceLengthBytes, long FileOffsetInTorrent, int CurrentReadRequestedBytes)
{
    public bool HasReadPosition { get; init; }
    public bool IsSeeking { get; init; }
    public long? RequestedBytes { get; init; }
    public long? WarmedReadAheadBytes { get; init; }
}

public sealed record TorrentBufferObservation(
    string State, long Epoch, bool HasCurrentRead, long ReadPosition,
    long ContiguousBytes, long TargetBytes, double ActivePieceWaitMilliseconds,
    double? TotalPieceWaitMilliseconds, double? TotalDiskReadMilliseconds)
{
    public DateTimeOffset? ObservedAtUtc { get; init; }
}

// UI-independent policy. Byte readiness is authoritative; seconds are a bounded
// estimate from file size/duration, never Media Foundation's whole-file range.
public sealed class TorrentBufferPolicy
{
    private readonly TimeProvider clock;
    private long lastProgress;
    private double lastPosition;
    private long epoch;
    private bool startupReserve = true;
    public long Epoch => epoch;
    public bool WantsPlay { get; private set; } = true;
    public bool Waiting { get; private set; } = true;
    public long TargetBytes { get; private set; } = TorrentReadAheadTarget.DefaultBytes;
    public long ReadAheadTargetBytes { get; private set; } = TorrentReadAheadTarget.DefaultBytes;
    public string State => !WantsPlay ? "user-paused" : Waiting ? "buffering" : "playing";

    public TorrentBufferPolicy(TimeProvider? clock = null)
    {
        this.clock = clock ?? TimeProvider.System;
        lastProgress = this.clock.GetTimestamp();
    }

    public void Seek(long newEpoch)
    {
        epoch = newEpoch;
        Waiting = true;
        startupReserve = true;
        lastProgress = clock.GetTimestamp();
    }

    public void SetUserPlaying(bool playing)
    {
        WantsPlay = playing;
        if (playing)
        {
            Waiting = true;
            startupReserve = true;
        }
        lastProgress = clock.GetTimestamp();
    }

    public TorrentBufferAction Evaluate(TorrentBufferInput input)
    {
        if (input.Epoch != epoch)
            return TorrentBufferAction.None;
        ReadAheadTargetBytes = TorrentReadAheadTarget.Calculate(
            input.FileLength, input.DurationSeconds, input.PlaybackRate, targetSeconds: 60);
        // Readiness is a shorter reserve, not completion of the download horizon.
        long nominalTarget = TorrentReadAheadTarget.Calculate(
            input.FileLength, input.DurationSeconds, input.PlaybackRate, targetSeconds: 20);
        if (input.RequestedBytes == ReadAheadTargetBytes && input.WarmedReadAheadBytes is > 0)
            nominalTarget = Math.Min(nominalTarget, input.WarmedReadAheadBytes.Value);
        TargetBytes = ReadinessTarget(input, nominalTarget, Waiting && !startupReserve);
        if (!WantsPlay || input.IsSeeking || (!input.HasCurrentRead && !input.HasReadPosition))
            return TorrentBufferAction.None;

        long now = clock.GetTimestamp();
        if (Math.Abs(input.PlaybackPositionSeconds - lastPosition) >= 0.2)
        {
            lastPosition = input.PlaybackPositionSeconds;
            lastProgress = now;
        }
        long remaining = Math.Max(0, input.FileLength - input.ReadPosition);
        // Reject a distant tail/index probe, not a real frontier inside the
        // final reserve. The latter must be allowed to use the remaining bytes.
        bool tailProbe = input.FileLength > ReadAheadTargetBytes && remaining < ReadAheadTargetBytes &&
            input.DurationSeconds > 0 && input.PlaybackPositionSeconds < input.DurationSeconds * 0.95 &&
            input.ReadPosition > input.FileLength * (input.PlaybackPositionSeconds / input.DurationSeconds) +
                ReadAheadTargetBytes;
        if (Waiting)
        {
            if (tailProbe)
                return TorrentBufferAction.None;
            if (input.ContiguousBytes >= Math.Min(TargetBytes, remaining))
            {
                Waiting = false;
                lastProgress = now;
                return TorrentBufferAction.Play;
            }
            return TorrentBufferAction.None;
        }

        // A demuxer can read far ahead. Do not pause an advancing player merely
        // because its prefetch frontier is empty; require actual piece starvation.
        if (input.HasCurrentRead && input.PieceWaitMilliseconds >= 750 && input.ContiguousBytes < TargetBytes / 8 &&
            clock.GetElapsedTime(lastProgress, now).TotalMilliseconds >= 750)
        {
            Waiting = true;
            startupReserve = false;
            TargetBytes = ReadinessTarget(input, nominalTarget, rebuffer: true);
            return TorrentBufferAction.Pause;
        }
        return TorrentBufferAction.None;
    }

    private static long ReadinessTarget(TorrentBufferInput input, long nominalTarget, bool rebuffer)
    {
        if (!rebuffer || input.PieceLengthBytes <= 0 || input.FileOffsetInTorrent < 0 ||
            input.ReadPosition < 0 || input.CurrentReadRequestedBytes < 0 ||
            input.FileLength - input.ReadPosition <= nominalTarget)
            return nominalTarget;
        // Work modulo the torrent piece length: multi-file offsets need not be
        // aligned, and adding absolute offsets could overflow.
        long piece = input.PieceLengthBytes;
        long inPiece = (input.FileOffsetInTorrent % piece + input.ReadPosition % piece) % piece;
        long rounded = nominalTarget - (inPiece + nominalTarget % piece) % piece;
        // Keep the existing pause/resume hysteresis and cover an outstanding
        // decoder request. EOF retains its exact remaining-byte requirement.
        return rounded > nominalTarget / 8 &&
            (!input.HasCurrentRead || rounded >= input.CurrentReadRequestedBytes)
            ? rounded : nominalTarget;
    }
}
