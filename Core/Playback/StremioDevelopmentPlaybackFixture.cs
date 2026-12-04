using System;

namespace Stremio.Playback;

/// <summary>
/// Resolves the deterministic packaged media fixture used by the desktop
/// development profile. The caller must explicitly opt in so release builds
/// and normal search input never acquire a local-only playback route.
/// </summary>
public static class StremioDevelopmentPlaybackFixture
{
    public const string PackageUri = "ms-appx:///QA/multitrack.mp4";
    public const string MatroskaPackageUri = "ms-appx:///QA/mkv-smoke.mkv";
    public const string SubtitlePackageUri = "ms-appx:///QA/subtitles.srt";

    public static Uri CreateSubtitleUri() =>
        new(SubtitlePackageUri, UriKind.Absolute);

    public static bool TryResolve(
        string? input,
        bool allowDevelopmentFixture,
        out Uri? uri)
    {
        uri = null;
        string? normalized = input?.Trim();
        if (!allowDevelopmentFixture ||
            (!string.Equals(normalized, PackageUri, StringComparison.Ordinal) &&
             !string.Equals(normalized, MatroskaPackageUri, StringComparison.Ordinal)))
        {
            return false;
        }

        uri = new Uri(normalized!, UriKind.Absolute);
        return true;
    }
}
