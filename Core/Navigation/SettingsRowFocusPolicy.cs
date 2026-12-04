using System;
using System.Collections.Generic;

namespace Stremio.Navigation;

/// <summary>Layout bounds of a focusable control, in its form's coordinates.</summary>
internal readonly record struct SettingsRowBounds(double Left, double Top, double Right, double Bottom)
{
    public double CenterX => (Left + Right) / 2;
    public double CenterY => (Top + Bottom) / 2;
}

/// <summary>
/// Up/Down order for the Settings form. Most rows put a label on the left and
/// the control on the right, while links, Change password, Reload and the
/// subtitle size/style buttons sit on the left. Xbox projection focus rewards
/// a candidate in the focused control's column far more than a nearer one
/// beside it, so Down from a left control skipped every right-column row up
/// to the next left control. This policy always steps to the adjacent row.
/// </summary>
internal static class SettingsRowFocusPolicy
{
    // Layout rounding can leave stacked controls a fraction of a pixel apart.
    private const double Tolerance = 0.5;

    /// <summary>
    /// The index of the control in the nearest row above or below
    /// <paramref name="current"/>, choosing the one horizontally closest to
    /// it, or -1 when there is no row in that direction.
    /// </summary>
    public static int FindVerticalNeighbor(IReadOnlyList<SettingsRowBounds> controls, int current, bool down)
    {
        if ((uint)current >= (uint)controls.Count)
            return -1;
        SettingsRowBounds from = controls[current];
        int row = -1;
        for (int i = 0; i < controls.Count; i++)
        {
            if (i == current || !IsBeyond(controls[i], from, down))
                continue;
            if (row < 0 || (down ? controls[i].Top < controls[row].Top : controls[i].Bottom > controls[row].Bottom))
                row = i;
        }
        if (row < 0)
            return -1;

        SettingsRowBounds nearestRow = controls[row];
        int best = -1;
        double bestDistance = double.PositiveInfinity;
        for (int i = 0; i < controls.Count; i++)
        {
            SettingsRowBounds candidate = controls[i];
            if (i == current || !IsBeyond(candidate, from, down) ||
                (down ? candidate.Top >= nearestRow.Bottom - Tolerance : candidate.Bottom <= nearestRow.Top + Tolerance))
                continue;
            double distance = Math.Abs(candidate.CenterX - from.CenterX);
            if (distance < bestDistance || distance == bestDistance && candidate.Left < controls[best].Left)
            {
                best = i;
                bestDistance = distance;
            }
        }
        return best;
    }

    // A control beside the current one (same row, any height or vertical
    // alignment) is never above or below it; Left/Right reach it.
    private static bool IsBeyond(SettingsRowBounds candidate, SettingsRowBounds from, bool down) => down
        ? candidate.Top > from.Top + Tolerance && candidate.CenterY > from.Bottom - Tolerance
        : candidate.Bottom < from.Bottom - Tolerance && candidate.CenterY < from.Top + Tolerance;
}
