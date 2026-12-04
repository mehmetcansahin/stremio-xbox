using System;

namespace Stremio.Playback;

/// <summary>
/// A remote timed-text source ready to be attached to a playback item.
/// </summary>
public sealed record PlaybackSubtitleSource(
    Uri Url,
    string Language,
    string Label);
