namespace Stremio.Playback;

public enum PlaybackBackNavigationAction
{
    Ignore,
    Consume,
    ExitFullWindow,
}

public sealed class PlaybackBackNavigationGuard
{
    public PlaybackBackNavigationAction Decide(
        bool hasActivePlayback,
        bool isFullWindow,
        bool isAlreadyHandled)
    {
        if (isAlreadyHandled || !hasActivePlayback)
            return PlaybackBackNavigationAction.Ignore;

        return isFullWindow
            ? PlaybackBackNavigationAction.ExitFullWindow
            : PlaybackBackNavigationAction.Consume;
    }
}
