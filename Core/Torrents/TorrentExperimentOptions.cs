using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;

namespace Stremio.Torrents;

public enum TorrentExperimentPreset
{
    Control,
    InboundV1,
    Ipv6V1,
    UploadGuard512V1,
    UploadGuard1024V1,
    BufferV1,
    Connections120V1,
}

public enum TorrentListenerEndpoint
{
    Ipv4Any,
    Ipv6Any,
}

public sealed class TorrentExperimentOptions
{
    private readonly ReadOnlyCollection<TorrentListenerEndpoint> listenerEndpoints;

    internal TorrentExperimentOptions(
        TorrentExperimentPreset preset,
        TorrentPerformanceProfile performanceProfile,
        IReadOnlyList<TorrentListenerEndpoint> listenerEndpoints,
        int maximumConnections,
        int maximumHalfOpenConnections,
        TimeSpan connectionTimeout,
        int maximumUploadRateBytesPerSecond,
        int uploadSlots)
    {
        ArgumentNullException.ThrowIfNull(listenerEndpoints);
        if (maximumConnections <= 0)
            throw new ArgumentOutOfRangeException(nameof(maximumConnections));
        if (maximumHalfOpenConnections <= 0)
            throw new ArgumentOutOfRangeException(nameof(maximumHalfOpenConnections));
        if (connectionTimeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(connectionTimeout));
        if (maximumUploadRateBytesPerSecond < 0)
            throw new ArgumentOutOfRangeException(nameof(maximumUploadRateBytesPerSecond));
        if (uploadSlots <= 0)
            throw new ArgumentOutOfRangeException(nameof(uploadSlots));

        Preset = preset;
        PerformanceProfile = performanceProfile;
        this.listenerEndpoints = Array.AsReadOnly(ToArray(listenerEndpoints));
        MaximumConnections = maximumConnections;
        MaximumHalfOpenConnections = maximumHalfOpenConnections;
        ConnectionTimeout = connectionTimeout;
        MaximumUploadRateBytesPerSecond = maximumUploadRateBytesPerSecond;
        UploadSlots = uploadSlots;
    }

    public TorrentExperimentPreset Preset { get; }

    public TorrentPerformanceProfile PerformanceProfile { get; }

    public IReadOnlyList<TorrentListenerEndpoint> ListenerEndpoints => listenerEndpoints;

    public int MaximumConnections { get; }

    public int MaximumHalfOpenConnections { get; }

    public TimeSpan ConnectionTimeout { get; }

    public int MaximumUploadRateBytesPerSecond { get; }

    public int UploadSlots { get; }

    // Recover a nearly complete piece only while it blocks a live stream read.
    public bool RescueBlockedReads => true;

    private static TorrentListenerEndpoint[] ToArray(
        IReadOnlyList<TorrentListenerEndpoint> source)
    {
        var result = new TorrentListenerEndpoint[source.Count];
        for (int index = 0; index < source.Count; index++)
            result[index] = source[index];
        return result;
    }
}

public static class TorrentExperimentResolver
{
    private const int UploadGuard512BytesPerSecond = 512 * 1024;
    private const int UploadGuard1024BytesPerSecond = 1024 * 1024;
    private static readonly TorrentListenerEndpoint[] NoListeners = [];
    private static readonly TorrentListenerEndpoint[] Ipv4Listener =
        [TorrentListenerEndpoint.Ipv4Any];
    private static readonly TorrentListenerEndpoint[] DualStackListeners =
        [TorrentListenerEndpoint.Ipv4Any, TorrentListenerEndpoint.Ipv6Any];

    public static TorrentExperimentOptions Resolve(
        TorrentPerformanceProfile performanceProfile,
        TorrentExperimentPreset preset = TorrentExperimentPreset.Control)
    {
        if (!Enum.IsDefined(performanceProfile))
            throw new ArgumentOutOfRangeException(nameof(performanceProfile));
        if (!Enum.IsDefined(preset))
            throw new ArgumentOutOfRangeException(nameof(preset));

        bool fast = performanceProfile == TorrentPerformanceProfile.Fast;
        int maximumConnections = fast ? 120 : 60;
        int uploadSlots = fast ? 8 : 4;
        IReadOnlyList<TorrentListenerEndpoint> listeners = NoListeners;
        int maximumHalfOpenConnections = 8;
        TimeSpan connectionTimeout = Debugger.IsAttached
            ? TimeSpan.FromSeconds(120)
            : TimeSpan.FromSeconds(10);
        int maximumUploadRate = 0;

        switch (preset)
        {
            case TorrentExperimentPreset.Control:
            case TorrentExperimentPreset.BufferV1:
                break;
            case TorrentExperimentPreset.InboundV1:
                listeners = Ipv4Listener;
                break;
            case TorrentExperimentPreset.Ipv6V1:
                listeners = DualStackListeners;
                break;
            case TorrentExperimentPreset.Connections120V1:
                // Isolate peer count. Fast also changes upload slots and cannot
                // serve as the single-variable 60/120 comparison.
                maximumConnections = 120;
                break;
            case TorrentExperimentPreset.UploadGuard512V1:
                maximumUploadRate = UploadGuard512BytesPerSecond;
                uploadSlots = 4;
                break;
            case TorrentExperimentPreset.UploadGuard1024V1:
                maximumUploadRate = UploadGuard1024BytesPerSecond;
                uploadSlots = 8;
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(preset));
        }

        return new TorrentExperimentOptions(
            preset,
            performanceProfile,
            listeners,
            maximumConnections,
            maximumHalfOpenConnections,
            connectionTimeout,
            maximumUploadRate,
            uploadSlots);
    }
}
