using System;

namespace Stremio.Playback;

// A byte scheduling horizon ahead of decoder reads, not a measurement of the
// player's buffered duration. Native storage additionally caps this to pieces
// that fit alongside pins and the current read.
internal static class TorrentReadAheadTarget
{
    internal const long MinimumBytes = 16L * 1024 * 1024;
    internal const long DefaultBytes = 32L * 1024 * 1024;
    internal const long MaximumBytes = 256L * 1024 * 1024;

    internal static long Calculate(long fileLength, double durationSeconds, double playbackRate,
        int targetSeconds = 20)
    {
        if (fileLength <= 0) return 0;
        double bytes = DefaultBytes;
        if (double.IsFinite(durationSeconds) && durationSeconds > 0)
        {
            double rate = double.IsFinite(playbackRate) && playbackRate > 0
                ? Math.Clamp(playbackRate, 0.5, 2) : 1;
            bytes = Math.Clamp(fileLength / durationSeconds * targetSeconds * rate, MinimumBytes, MaximumBytes);
        }
        return Math.Min(fileLength, (long)bytes);
    }
}
