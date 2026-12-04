using System;
using System.Linq;

namespace Stremio.Torrents;

/// <summary>Application policy passed to the native libtorrent session.</summary>
public sealed record TorrentEngineSettings(
    string CacheDirectory,
    long MaximumCacheDirectoryBytes,
    int MaximumConnections,
    int MaximumHalfOpenConnections,
    TimeSpan ConnectionTimeout,
    int MaximumUploadRate,
    int UploadSlots,
    bool AllowIncomingConnections,
    bool EnableIpv6)
{
    public bool EnableDht => true;
    public bool CloseRedundantConnections => false;
}

public static class TorrentEngineConfiguration
{
    public static TorrentEngineSettings CreateEngineSettings(
        string cacheDirectory,
        long maximumCacheDirectoryBytes,
        TorrentPerformanceProfile profile = TorrentPerformanceProfile.Default) =>
        CreateEngineSettings(cacheDirectory, maximumCacheDirectoryBytes,
            TorrentExperimentResolver.Resolve(profile));

    public static TorrentEngineSettings CreateEngineSettings(
        string cacheDirectory,
        long maximumCacheDirectoryBytes,
        TorrentExperimentOptions experiment)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(cacheDirectory);
        ArgumentNullException.ThrowIfNull(experiment);
        if (maximumCacheDirectoryBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(maximumCacheDirectoryBytes));
        return new TorrentEngineSettings(
            cacheDirectory,
            maximumCacheDirectoryBytes,
            experiment.MaximumConnections,
            experiment.MaximumHalfOpenConnections,
            experiment.ConnectionTimeout,
            experiment.MaximumUploadRateBytesPerSecond,
            experiment.UploadSlots,
            experiment.ListenerEndpoints.Count != 0,
            experiment.ListenerEndpoints.Contains(TorrentListenerEndpoint.Ipv6Any));
    }
}
