using System;
using System.Threading;
using System.Threading.Tasks;

namespace Stremio.Playback;

/// <summary>Readiness of verified torrent bytes, independent of decoder buffering.</summary>
public interface ITorrentBufferSource
{
    long BeginBufferingEpoch();

    Task<TorrentBufferSnapshot> CaptureBufferAsync(
        long targetBytes,
        CancellationToken token,
        long? initialPosition = null,
        long? expectedEpoch = null,
        bool updateScheduling = true);
}

public sealed record TorrentBufferSnapshot(
    long Epoch,
    bool HasCurrentRead,
    long Position,
    long Length,
    long ContiguousBytes,
    double ActivePieceWaitMilliseconds,
    double? TotalPieceWaitMilliseconds,
    double? TotalDiskReadMilliseconds,
    int PieceLengthBytes,
    long FileOffsetInTorrent,
    int CurrentReadRequestedBytes)
{
    public DateTimeOffset? ObservedAtUtc { get; init; }
    public bool HasReadPosition { get; init; }
    public long? WarmedReadAheadBytes { get; init; }
}
