using System;

namespace Stremio.Torrents;

public enum TorrentSessionLifecycleState
{
    Idle,
    MetadataPending,
    MetadataReady,
    Streaming,
    Cleaning,
    Disposed
}

internal static class TorrentSessionLifecycle
{
    public static bool CanTransition(
        TorrentSessionLifecycleState current,
        TorrentSessionLifecycleState next) =>
        current == next || (current, next) switch
        {
            (TorrentSessionLifecycleState.Idle,
                TorrentSessionLifecycleState.MetadataPending) => true,
            (TorrentSessionLifecycleState.Idle,
                TorrentSessionLifecycleState.Cleaning) => true,
            (TorrentSessionLifecycleState.Idle,
                TorrentSessionLifecycleState.Disposed) => true,
            (TorrentSessionLifecycleState.MetadataPending,
                TorrentSessionLifecycleState.MetadataReady) => true,
            (TorrentSessionLifecycleState.MetadataPending,
                TorrentSessionLifecycleState.Idle) => true,
            (TorrentSessionLifecycleState.MetadataPending,
                TorrentSessionLifecycleState.Cleaning) => true,
            (TorrentSessionLifecycleState.MetadataReady,
                TorrentSessionLifecycleState.MetadataPending) => true,
            (TorrentSessionLifecycleState.MetadataReady,
                TorrentSessionLifecycleState.Streaming) => true,
            (TorrentSessionLifecycleState.MetadataReady,
                TorrentSessionLifecycleState.Cleaning) => true,
            (TorrentSessionLifecycleState.Streaming,
                TorrentSessionLifecycleState.Cleaning) => true,
            (TorrentSessionLifecycleState.Cleaning,
                TorrentSessionLifecycleState.Idle) => true,
            (TorrentSessionLifecycleState.Cleaning,
                TorrentSessionLifecycleState.MetadataReady) => true,
            (TorrentSessionLifecycleState.Cleaning,
                TorrentSessionLifecycleState.Disposed) => true,
            _ => false,
        };

    public static void ThrowIfInvalid(
        TorrentSessionLifecycleState current,
        TorrentSessionLifecycleState next)
    {
        if (!CanTransition(current, next))
        {
            throw new InvalidOperationException(
                $"Geçersiz torrent oturumu yaşam döngüsü geçişi: {current} -> {next}.");
        }
    }
}
