namespace Stremio.Playback;

internal static class PlaybackControlsVisibilityPolicy
{
    private const double MinimumPointerMovementSquared = 4d;

    public static bool CanAutoHide(
        bool isPlayerVisible,
        bool isPlaybackActive,
        bool hasOpenMenu,
        bool isControlEngaged = false) =>
        isPlayerVisible &&
        isPlaybackActive &&
        !hasOpenMenu &&
        !isControlEngaged;

    public static bool IsMeaningfulPointerMovement(
        bool hasPreviousPosition,
        double previousX,
        double previousY,
        double currentX,
        double currentY)
    {
        if (!hasPreviousPosition)
            return true;

        double deltaX = currentX - previousX;
        double deltaY = currentY - previousY;
        return (deltaX * deltaX) + (deltaY * deltaY) >=
            MinimumPointerMovementSquared;
    }
}
