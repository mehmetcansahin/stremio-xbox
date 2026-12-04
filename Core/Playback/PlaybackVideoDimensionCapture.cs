using System;
using System.Runtime.InteropServices;

namespace Stremio.Playback;

internal interface IPlaybackVideoDimensionReader<in TPlaybackSession>
    where TPlaybackSession : class
{
    uint GetWidth(TPlaybackSession playbackSession);

    uint GetHeight(TPlaybackSession playbackSession);
}

internal static class PlaybackVideoDimensionCapture
{
    public static void Capture<TPlayer, TPlaybackSession>(
        PlaybackSessionGate<TPlayer> playbackSessions,
        PlaybackSessionContext<TPlayer> session,
        TPlayer player,
        TPlaybackSession sender,
        TPlaybackSession expectedSender,
        IPlaybackVideoDimensionReader<TPlaybackSession> reader)
        where TPlayer : class
        where TPlaybackSession : class
    {
        ArgumentNullException.ThrowIfNull(playbackSessions);
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(player);
        ArgumentNullException.ThrowIfNull(sender);
        ArgumentNullException.ThrowIfNull(expectedSender);
        ArgumentNullException.ThrowIfNull(reader);

        if (!ReferenceEquals(sender, expectedSender) ||
            !playbackSessions.IsCurrent(session, player))
        {
            return;
        }

        try
        {
            uint width = reader.GetWidth(sender);
            uint height = reader.GetHeight(sender);
            playbackSessions.TryUpdateVideoDimensions(
                session,
                player,
                width,
                height);
        }
        catch (Exception error) when (
            !playbackSessions.IsCurrent(session, player) ||
            error is ObjectDisposedException ||
            error is COMException ||
            error is InvalidCastException)
        {
            playbackSessions.TryMarkVideoDimensionsUnavailable(session, player);
        }
    }
}
