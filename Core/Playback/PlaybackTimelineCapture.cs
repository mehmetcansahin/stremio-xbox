using System;
using System.Runtime.InteropServices;

namespace Stremio.Playback;

public readonly record struct PlaybackTimelineSnapshot(
    TimeSpan Position,
    TimeSpan? Duration)
{
    public static PlaybackTimelineSnapshot Empty { get; } =
        new(TimeSpan.Zero, null);
}

internal interface IPlaybackTimelineReader<in TPlaybackSession>
    where TPlaybackSession : class
{
    TimeSpan GetPosition(TPlaybackSession playbackSession);

    TimeSpan GetNaturalDuration(TPlaybackSession playbackSession);
}

internal static class PlaybackTimelineCapture
{
    public static void Capture<TPlayer, TPlaybackSession>(
        PlaybackSessionGate<TPlayer> playbackSessions,
        PlaybackSessionContext<TPlayer> session,
        TPlayer player,
        TPlaybackSession sender,
        TPlaybackSession expectedSender,
        IPlaybackTimelineReader<TPlaybackSession> reader)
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
            TimeSpan position = reader.GetPosition(sender);
            TimeSpan naturalDuration = reader.GetNaturalDuration(sender);
            playbackSessions.TryUpdatePlaybackTimeline(
                session,
                player,
                position,
                naturalDuration > TimeSpan.Zero ? naturalDuration : null);
        }
        catch (Exception error) when (
            !playbackSessions.IsCurrent(session, player) ||
            error is ObjectDisposedException ||
            error is COMException ||
            error is InvalidCastException)
        {
        }
    }
}
