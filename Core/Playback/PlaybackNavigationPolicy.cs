using System;
using System.Collections.Generic;
using System.Linq;

namespace Stremio.Playback;

internal enum PlaybackFocusTarget
{
    Back, Fullscreen, Timeline, PlayPause, Restart, Mute, Volume,
    Speed, Subtitles, Audio, Scale, More
}

internal enum PlaybackNavigationDirection { Left, Right, Up, Down }

internal readonly record struct PlaybackNavigationAction(PlaybackFocusTarget Target, int Adjustment = 0);

/// <summary>Shared by native controller keys and polled D-pad/left-stick input.</summary>
internal sealed class PlaybackNavigationPolicy
{
    private PlaybackFocusTarget lastFocus = PlaybackFocusTarget.PlayPause;
    private PlaybackFocusTarget lastTransportFocus = PlaybackFocusTarget.PlayPause;
    private PlaybackFocusTarget lastHeaderFocus = PlaybackFocusTarget.Back;

    public void Reset()
    {
        lastFocus = lastTransportFocus = PlaybackFocusTarget.PlayPause;
        lastHeaderFocus = PlaybackFocusTarget.Back;
    }

    public void RememberFocus(PlaybackFocusTarget target)
    {
        lastFocus = target;
        if (target is PlaybackFocusTarget.Back or PlaybackFocusTarget.Fullscreen)
            lastHeaderFocus = target;
        else if (target != PlaybackFocusTarget.Timeline)
            lastTransportFocus = target;
    }

    public PlaybackFocusTarget RestoreTarget(IReadOnlyCollection<PlaybackFocusTarget> available) =>
        available.Contains(lastFocus) ? lastFocus :
        available.Contains(PlaybackFocusTarget.PlayPause) ? PlaybackFocusTarget.PlayPause :
        available.First();

    public PlaybackNavigationAction Resolve(
        PlaybackNavigationDirection direction,
        PlaybackFocusTarget? current,
        IReadOnlyCollection<PlaybackFocusTarget> available,
        bool controlsVisible,
        bool sliderEngaged,
        bool secondaryControlsWrapped)
    {
        // Waking the overlay only restores focus; it never seeks or skips a button.
        if (!controlsVisible || current is null || !available.Contains(current.Value))
            return new(RestoreTarget(available));

        PlaybackFocusTarget target = current.Value;
        bool horizontal = direction is PlaybackNavigationDirection.Left or PlaybackNavigationDirection.Right;
        int delta = direction is PlaybackNavigationDirection.Left or PlaybackNavigationDirection.Up ? -1 : 1;
        if (horizontal && sliderEngaged &&
            target is PlaybackFocusTarget.Timeline or PlaybackFocusTarget.Volume)
        {
            return new(target, delta);
        }

        PlaybackFocusTarget[][] layout =
        [
            [PlaybackFocusTarget.Back, PlaybackFocusTarget.Fullscreen],
            [PlaybackFocusTarget.Timeline],
            [PlaybackFocusTarget.PlayPause, PlaybackFocusTarget.Restart, PlaybackFocusTarget.Mute, PlaybackFocusTarget.Volume],
            [PlaybackFocusTarget.Speed, PlaybackFocusTarget.Subtitles, PlaybackFocusTarget.Audio, PlaybackFocusTarget.Scale, PlaybackFocusTarget.More],
        ];
        if (!secondaryControlsWrapped)
            layout = [layout[0], layout[1], layout[2].Concat(layout[3]).ToArray()];
        PlaybackFocusTarget[][] rows = layout
            .Select(row => row.Where(available.Contains).ToArray())
            .Where(row => row.Length > 0).ToArray();
        int rowIndex = Array.FindIndex(rows, row => row.Contains(target));
        if (rowIndex < 0)
            return new(RestoreTarget(available));
        PlaybackFocusTarget[] row = rows[rowIndex];
        int column = Array.IndexOf(row, target);
        if (horizontal)
            return new(row[Math.Clamp(column + delta, 0, row.Length - 1)]);

        int nextRowIndex = Math.Clamp(rowIndex + delta, 0, rows.Length - 1);
        if (nextRowIndex == rowIndex)
            return new(target);
        PlaybackFocusTarget[] nextRow = rows[nextRowIndex];
        PlaybackFocusTarget remembered = nextRow.Contains(PlaybackFocusTarget.Back)
            ? lastHeaderFocus : lastTransportFocus;
        return new(nextRow.Contains(remembered)
            ? remembered : nextRow[Math.Min(column, nextRow.Length - 1)]);
    }
}
