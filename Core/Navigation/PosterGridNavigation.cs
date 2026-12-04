using System;

namespace Stremio.Navigation;

/// <summary>
/// Up and Down in the TV poster grids (Discover, Search, Library). The shell moves the row
/// itself, before the GridView's key handling: that handling scrolled the viewport by the new
/// card's overhang while the shell started the viewport at the new row, and the two added up.
/// Every other row was cut at its top, and Up skipped a row (QA 570).
/// </summary>
internal static class PosterGridNavigation
{
    /// <summary>
    /// Columns of a wrap grid whose cards, gaps included, are <paramref name="itemWidth"/> wide.
    /// </summary>
    public static int Columns(double panelWidth, double itemWidth) =>
        itemWidth > 0 && panelWidth > 0 ? Math.Max(1, (int)Math.Floor((panelWidth + .5) / itemWidth)) : 0;

    /// <summary>
    /// The card a row move lands on: the same column one row up or down. Down into a shorter
    /// last row lands on its last card, the one XY focus picks. -1 leaves the move to the shell's
    /// XY focus: Up from the first row (to the filters or the search box), Down from the last.
    /// </summary>
    public static int RowTarget(int index, int count, int columns, bool down)
    {
        if (columns < 1 || index < 0 || index >= count)
            return -1;
        if (!down)
            return index >= columns ? index - columns : -1;
        if (index + columns < count)
            return index + columns;
        return index / columns < (count - 1) / columns ? count - 1 : -1;
    }
}
