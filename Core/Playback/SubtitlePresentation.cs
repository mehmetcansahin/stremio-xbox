using System;
using System.Collections.Immutable;

namespace Stremio.Playback;

/// <summary>A text fragment with only the authored formatting supported by the player.</summary>
public sealed record SubtitleTextRun(string Text, bool Bold = false, bool Italic = false);

/// <summary>A detached, immutable cue that can safely cross the playback/UI boundary.</summary>
public sealed record SubtitleCuePresentation(
    string Id,
    ImmutableArray<SubtitleTextRun> Runs,
    bool IsTop,
    TimeSpan StartTime);

public sealed record SubtitlePresentationSnapshot(ImmutableArray<SubtitleCuePresentation> Cues)
{
    public static SubtitlePresentationSnapshot Empty { get; } = new([]);
}
