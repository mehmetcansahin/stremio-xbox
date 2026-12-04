namespace Stremio.Playback;

internal enum PlaybackControlState
{
    None,
    Opening,
    Buffering,
    Playing,
    Paused,
}

internal static class PlaybackControlPolicy
{
    public static bool ShouldPause(PlaybackControlState state) =>
        state is PlaybackControlState.Opening or
            PlaybackControlState.Buffering or
            PlaybackControlState.Playing;

    public static bool IsBuffering(PlaybackControlState state) =>
        state is PlaybackControlState.Opening or PlaybackControlState.Buffering;
}
