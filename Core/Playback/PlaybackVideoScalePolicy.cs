using System;

namespace Stremio.Playback;

public enum PlaybackVideoScaleMode
{
    Fit,
    Crop,
    Stretch,
}

public readonly record struct PlaybackVideoScale(double X, double Y)
{
    public static PlaybackVideoScale Identity { get; } = new(1, 1);
}

// Gamepad Y cycles Fit -> Crop -> Stretch. On Xbox only MediaPlayerElement's
// Stretch.Uniform renders reliably: Fill drew a 16:9 box inside the
// letterboxed Fit rectangle (QA 401), and UniformToFill drew the same box
// once the element had a RenderTransform (QA 420). The player therefore stays
// on Uniform and scales that Fit rectangle around its centre instead.
internal static class PlaybackVideoScalePolicy
{
    public static PlaybackVideoScaleMode Next(PlaybackVideoScaleMode mode) => mode switch
    {
        PlaybackVideoScaleMode.Fit => PlaybackVideoScaleMode.Crop,
        PlaybackVideoScaleMode.Crop => PlaybackVideoScaleMode.Stretch,
        _ => PlaybackVideoScaleMode.Fit,
    };

    // Uniform fills one axis of the host and leaves the other short by the
    // ratio of the two aspect ratios. Crop scales both axes by that ratio, so
    // the short axis fills and the long one overflows the host. Stretch scales
    // only the short axis. Fit and unknown video dimensions keep Uniform.
    public static PlaybackVideoScale Resolve(
        PlaybackVideoScaleMode mode,
        PlaybackVideoDimensions video,
        double hostWidth,
        double hostHeight)
    {
        if (mode is not (PlaybackVideoScaleMode.Crop or PlaybackVideoScaleMode.Stretch) ||
            !video.IsAvailable ||
            !double.IsFinite(hostWidth) || !double.IsFinite(hostHeight) ||
            hostWidth <= 0 || hostHeight <= 0)
            return PlaybackVideoScale.Identity;

        double videoAspect = (double)video.Width / video.Height;
        double hostAspect = hostWidth / hostHeight;
        bool letterboxed = videoAspect >= hostAspect;
        double ratio = letterboxed ? videoAspect / hostAspect : hostAspect / videoAspect;
        if (mode == PlaybackVideoScaleMode.Crop)
            return new PlaybackVideoScale(ratio, ratio);
        return letterboxed
            ? new PlaybackVideoScale(1, ratio)
            : new PlaybackVideoScale(ratio, 1);
    }
}
