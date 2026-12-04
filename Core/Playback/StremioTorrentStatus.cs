using System;
using Stremio.State;

namespace Stremio.Playback;

/// <summary>
/// Which torrent status the shell shows: the player's waiting label while a
/// torrent opens or stalls, and the pasted magnet's status line. The shell
/// turns each into localized text.
/// </summary>
internal static class StremioTorrentStatus
{
    /// <summary>
    /// What the torrent is waiting for, in this order: its metadata, the
    /// saved position (only once the duration is known), a seek, its first
    /// peer, then video data. Download totals and the read cursor are not
    /// playable progress, so there is no percentage.
    /// </summary>
    public static StremioTorrentWaitingStage WaitingStage(
        bool hasMetadata,
        bool initialResumePending,
        TimeSpan? duration,
        bool seeking,
        int connectedPeers)
    {
        if (!hasMetadata)
            return StremioTorrentWaitingStage.Metadata;
        if (initialResumePending && duration > TimeSpan.Zero)
            return StremioTorrentWaitingStage.Resume;
        if (seeking)
            return StremioTorrentWaitingStage.Seek;
        if (connectedPeers == 0)
            return StremioTorrentWaitingStage.Connecting;
        return StremioTorrentWaitingStage.VideoData;
    }

    /// <summary>
    /// The pasted magnet's status after its start returned: failed when the
    /// state has an error, else streaming, stopped or still loading by the
    /// playback phase.
    /// </summary>
    public static StremioTorrentPublicStatus PublicStatus(
        PrototypeErrorCode errorCode,
        PrototypePhase phase)
    {
        if (errorCode != PrototypeErrorCode.None)
            return StremioTorrentPublicStatus.Failed;

        return phase switch
        {
            PrototypePhase.Playing or PrototypePhase.Paused =>
                StremioTorrentPublicStatus.Streaming,
            PrototypePhase.Idle or PrototypePhase.Stopping =>
                StremioTorrentPublicStatus.Stopped,
            _ => StremioTorrentPublicStatus.Loading,
        };
    }
}

internal enum StremioTorrentWaitingStage
{
    Metadata,
    Resume,
    Seek,
    Connecting,
    VideoData,
}

internal enum StremioTorrentPublicStatus
{
    Failed,
    Streaming,
    Stopped,
    Loading,
}
