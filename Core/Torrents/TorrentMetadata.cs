using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Stremio.Torrents;

public enum TorrentSessionError
{
    InvalidMagnet,
    MetadataUnavailable,
    MetadataRequired,
    FileNotFound,
    UnsupportedMedia,
    CacheExhausted,
    StreamingUnavailable,
    UnsupportedTorrent,
}

public sealed class TorrentSessionException : Exception
{
    public TorrentSessionException(
        TorrentSessionError error,
        string message,
        Exception? innerException = null)
        : base(message, innerException)
    {
        Error = error;
    }

    public TorrentSessionError Error { get; }
}

public sealed record TorrentMetadataResult(
    string Name,
    IReadOnlyList<TorrentFileItem> Files);

public sealed record TorrentSubtitleData(
    string Path,
    string Language,
    byte[] Data);

public sealed record TorrentRuntimeSnapshot(
    long DownloadBytesPerSecond,
    long SessionDownloadedBytes,
    int ConnectedPeers,
    int KnownPeers,
    double DownloadProgressPercent,
    long CacheBytes,
    long CacheLimitBytes,
    long EvictedPieces,
    long RedownloadedPieces = 0,
    long RejectedStaleMediaReads = 0,
    long RejectedStalePeerUploads = 0,
    int PinnedPieces = 0)
{
    // These values are independent: allocation is not downloaded/verified data.
    // Null means that the engine did not provide this measurement.
    public long? CacheAllocatedBytes { get; init; }
    public long? CacheVerifiedBytes { get; init; }
    public int? DataSendingPeers { get; init; }
    public double? PeerSampleMilliseconds { get; init; }
    public double? TransportSampleAgeMilliseconds { get; init; }
    public TorrentPieceWaitDiagnostics? PieceWait { get; init; }
    public long EvictedBytes { get; init; }
    public long VerifiedRedownloadedBytes { get; init; }
}

// Aggregate observations only; no peer endpoints, IDs, paths or source identifiers.
public sealed record TorrentPieceWaitDiagnostics(
    int? PieceIndex, int? MissingBlocks, int? RequestedBlocks, int? WritingBlocks,
    int? Availability, double? OldestObservedRequestMilliseconds,
    double? DeadlineAgeMilliseconds, double? DeadlineOverdueMilliseconds,
    double? ActiveWaitMilliseconds);

internal interface ITorrentMetadataDownloader
{
    Task<ReadOnlyMemory<byte>> DownloadMetadataAsync(
        MagnetDescriptor magnet,
        CancellationToken cancellationToken);
}

internal interface IExactSourceMetadataDownloader
{
    Task<ReadOnlyMemory<byte>?> TryDownloadAsync(
        Uri source,
        CancellationToken cancellationToken);
}
