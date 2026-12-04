namespace Stremio.Torrents;

public static class TorrentExperimentBuildSelection
{
    public static TorrentExperimentPreset Preset
    {
        get
        {
#if STREMIO_TORRENT_EXPERIMENT_INBOUND_V1
            return TorrentExperimentPreset.InboundV1;
#elif STREMIO_TORRENT_EXPERIMENT_IPV6_V1
            return TorrentExperimentPreset.Ipv6V1;
#elif STREMIO_TORRENT_EXPERIMENT_UPLOAD_GUARD_512_V1
            return TorrentExperimentPreset.UploadGuard512V1;
#elif STREMIO_TORRENT_EXPERIMENT_UPLOAD_GUARD_1024_V1
            return TorrentExperimentPreset.UploadGuard1024V1;
#elif STREMIO_QA_CHANNEL && STREMIO_TORRENT_EXPERIMENT_BUFFER_V1
            return TorrentExperimentPreset.BufferV1;
#elif STREMIO_QA_CHANNEL && STREMIO_TORRENT_EXPERIMENT_CONNECTIONS_120_V1
            return TorrentExperimentPreset.Connections120V1;
#else
            return TorrentExperimentPreset.Control;
#endif
        }
    }

    public static TorrentExperimentOptions Resolve(
        TorrentPerformanceProfile performanceProfile)
    {
        return TorrentExperimentResolver.Resolve(performanceProfile, Preset);
    }
}
