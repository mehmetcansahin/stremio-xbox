using System;

namespace Stremio.Calendar;

/// <summary>The month selector's buttons above the grid.</summary>
internal enum StremioCalendarMonthButton
{
    Previous,
    Next,
}

/// <summary>
/// How the gamepad enters and leaves the Calendar's month grid, after
/// official stremio-web 55d8b33.
/// </summary>
internal static class StremioCalendarNavigation
{
    /// <summary>
    /// The month the route shows when it is entered from the rail, LT/RT or
    /// a shortcut: the current one. Official's Calendar tab links to
    /// <c>/calendar</c> without a month (MainNavBars.tsx), useCalendar then
    /// loads the model with no selection, and core's selected_update picks
    /// the month of today. A month reached with Previous/Next stays only
    /// while the route is shown, or comes back with Back.
    /// </summary>
    public static DateTime EntryMonth(DateTime today) => StremioCalendarMonth.FirstDayOf(today);

    /// <summary>
    /// Where Up from the cell at <paramref name="cellIndex"/> goes: from the
    /// grid's first week, the month button nearer the cell; from the other
    /// weeks nothing here, because the grid moves up a week itself.
    /// Official useContentGamepadNavigation moves to the nearest focusable
    /// above in the route's content by |dy| + 3|dx|. Above the first week
    /// that is only the Selector's Previous and Next buttons, which share a
    /// row, so the nearer centre wins and a tie keeps Previous (the first in
    /// the page, as official keeps the first found). The centres are
    /// horizontal positions in one coordinate space, so a mirrored
    /// right-to-left page needs no special case.
    /// </summary>
    public static StremioCalendarMonthButton? MonthButtonAbove(
        int cellIndex,
        double cellCenter,
        double previousCenter,
        double nextCenter)
    {
        if (cellIndex < 0 || cellIndex >= StremioCalendarMonth.WeekDays.Count)
            return null;
        return Math.Abs(nextCenter - cellCenter) < Math.Abs(previousCenter - cellCenter)
            ? StremioCalendarMonthButton.Next
            : StremioCalendarMonthButton.Previous;
    }

    /// <summary>
    /// Where Up from a month button goes: nowhere, focus stays on
    /// <paramref name="button"/>. Official useContentGamepadNavigation
    /// searches only MainNavBars' content container, and nothing in the
    /// Calendar's content is above the Selector, so it finds no element and
    /// focus stays. The header's search bar and the nav bar are outside that
    /// scope. XY focus took Up to the search box instead and opened the
    /// search history (waves 28 and 29); Left still reaches the rail.
    /// </summary>
    public static StremioCalendarMonthButton UpFromMonthButton(StremioCalendarMonthButton button) => button;

    /// <summary>
    /// The cell that stands for <paramref name="cell"/> of
    /// <paramref name="shownMonth"/> once the grid is rebuilt for
    /// <paramref name="rebuiltMonth"/>: the focused cell, to focus again, or
    /// the one Back returns to. A rebuild replaces every day (the month's
    /// releases arrived, or the library or the language changed), which took
    /// the focused cell's container away. For the shown month the same index
    /// is the same date, because its grid always starts on the same Monday,
    /// so that cell stays, as official's Table keeps a cell's button across
    /// a render (its key is the day). Another month starts on another date
    /// and keeps none: Previous and Next keep focus on their button. None
    /// either while the route is not shown (<paramref name="calendarShown"/>
    /// false), so entering it starts over on Previous, as official mounts the
    /// route with nothing focused; nor when nothing was shown yet or no cell
    /// is given (-1).
    /// </summary>
    public static int? CellAfterRebuild(
        bool calendarShown,
        DateTime? shownMonth,
        DateTime rebuiltMonth,
        int cell)
    {
        if (!calendarShown ||
            shownMonth is not DateTime shown ||
            cell < 0 ||
            cell >= StremioCalendarMonth.GridDayCount)
        {
            return null;
        }
        return StremioCalendarMonth.FirstDayOf(shown) == StremioCalendarMonth.FirstDayOf(rebuiltMonth)
            ? cell
            : null;
    }
}
