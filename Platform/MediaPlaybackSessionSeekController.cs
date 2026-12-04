using System;
using Windows.Media.Playback;

namespace Stremio;

/// <summary>
/// Isolates the WinRT timeline mutation from the managed playback snapshot
/// readers. PlaybackService computes targets only from generation-safe managed
/// snapshots, then delegates the single platform write through this adapter.
/// </summary>
internal static class MediaPlaybackSessionSeekController
{
    public static void SetPosition(
        MediaPlaybackSession playbackSession,
        TimeSpan position)
    {
        ArgumentNullException.ThrowIfNull(playbackSession);
        playbackSession.Position = position;
    }
}
