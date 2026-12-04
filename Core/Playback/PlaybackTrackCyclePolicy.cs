namespace Stremio.Playback;

// Gamepad shoulder cycling. Subtitles pass through an Off step so LB can
// disable them again; audio always keeps a track selected.
internal static class PlaybackTrackCyclePolicy
{
    public const int Off = -1;

    // Off -> 0 -> ... -> last -> Off. An unknown selection counts as Off.
    public static int NextSubtitleIndex(int selectedIndex, int trackCount)
    {
        if (trackCount <= 0)
            return Off;
        if (selectedIndex < 0 || selectedIndex >= trackCount)
            return 0;
        return selectedIndex == trackCount - 1 ? Off : selectedIndex + 1;
    }

    public static int NextAudioIndex(int selectedIndex, int trackCount)
    {
        if (trackCount <= 0)
            return Off;
        if (selectedIndex < 0 || selectedIndex >= trackCount)
            return 0;
        return (selectedIndex + 1) % trackCount;
    }
}
