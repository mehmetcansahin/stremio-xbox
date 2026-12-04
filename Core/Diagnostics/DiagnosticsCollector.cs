using System;
using Stremio.Playback;
using Stremio.State;

namespace Stremio.Diagnostics;

public sealed record DiagnosticSnapshot
{
    public static DiagnosticSnapshot Empty { get; } = new();

    public DateTimeOffset Timestamp { get; init; } = DateTimeOffset.UtcNow;

    public PrototypePhase Phase { get; init; } = PrototypePhase.Idle;

    public PlaybackAttachmentHandle TorrentPlaybackHandle { get; init; }

    public double? ReportedBufferedAheadSeconds { get; init; }

    // Verified contiguous bytes at the native read cursor within the observed
    // torrent window. This is not the player's time-based playback buffer.
    public long? TorrentContiguousBytes { get; init; }

    public long DownloadBytesPerSecond { get; init; }

    public int ConnectedPeers { get; init; }

    public int KnownPeers { get; init; }

    public int? DataSendingPeers { get; init; }

    public double DownloadProgressPercent { get; init; }

    public double BufferProgressPercent { get; init; }

    public long CacheBytes { get; init; }

    public long? CacheAllocatedBytes { get; init; }

    public long? CacheVerifiedBytes { get; init; }

    public long CacheLimitBytes { get; init; }

    public long SessionStorageBytes { get; init; }

    public long SessionStorageLimitBytes { get; init; }

    public long EvictedPieces { get; init; }

    public long RedownloadedPieces { get; init; }

    public long RejectedStaleMediaReads { get; init; }

    public long RejectedStalePeerUploads { get; init; }

    public PlaybackVideoDimensions VideoDimensions { get; init; } =
        PlaybackVideoDimensions.Waiting;

    public long SessionDownloadedBytes { get; init; }

    public TimeSpan PlaybackPosition { get; init; }

    public TimeSpan? PlaybackDuration { get; init; }

    public string MetadataDiscovery { get; init; } = string.Empty;

    public string Status { get; init; } = "Hazır.";

    public PrototypeErrorCode ErrorCode { get; init; }
}

public sealed class DiagnosticsCollector
{
    public event EventHandler<DiagnosticSnapshot>? SnapshotAvailable;

    public DiagnosticSnapshot Latest { get; private set; } = DiagnosticSnapshot.Empty;

    public string? RetainedWarning { get; private set; }

    public void RetainWarning(string warning)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(warning);
        RetainedWarning = warning;
    }

    public void ClearRetainedWarning()
    {
        RetainedWarning = null;
    }

    public DiagnosticSnapshot InvalidateTorrentBuffer(PlaybackAttachmentHandle handle)
    {
        DiagnosticSnapshot latest = Latest;
        if (!handle.IsValid || latest.TorrentPlaybackHandle != handle ||
            (latest.ReportedBufferedAheadSeconds is null && latest.TorrentContiguousBytes is null))
        {
            return latest;
        }

        // A seek invalidates cached buffer observations, not the sample itself.
        // Do not replay an old diagnostics tick to observers or re-read counters.
        Latest = latest with
        {
            ReportedBufferedAheadSeconds = null,
            TorrentContiguousBytes = null,
        };
        return Latest;
    }

    public void Publish(DiagnosticSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        Latest = snapshot;
        SnapshotAvailable?.Invoke(this, snapshot);
    }
}
