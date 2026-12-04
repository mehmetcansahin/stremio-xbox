using System;
using System.Collections.Generic;
using System.Globalization;

namespace Stremio.Calendar;

/// <summary>What a press on a month cell (A, Enter, Space or a click) does.</summary>
internal enum StremioCalendarCellPress
{
    /// <summary>
    /// A day of another month without releases: official renders no cell
    /// for it (Table.tsx pads the first week with empty spans), so nothing opens.
    /// </summary>
    Nothing,

    /// <summary>
    /// A day of the month without releases: say so, as official's day sheet
    /// does (Details.tsx, CALENDAR_NO_NEW_EPISODES).
    /// </summary>
    ShowEmptyDay,

    /// <summary>The day shows one release: open it, as its poster does.</summary>
    OpenRelease,

    /// <summary>The day shows several: list them, so each one can be opened.</summary>
    ChooseRelease,
}

/// <summary>
/// The month cell is the Calendar's focus stop, as in official stremio-web
/// 55d8b33 Calendar Table/Cell/Cell.tsx: the cell is the button and its
/// posters have tabIndex -1. Selecting a cell there shows the day's episodes
/// (Calendar Details, a bottom sheet at the console's 960 px width), each
/// linking to core <c>CalendarItemDeepLinks.meta_details_streams</c>, or
/// "No new episodes for this day". A gamepad on the Xbox reaches only the
/// cell, so pressing it opens the one release it shows, lists several and
/// says when a day of the month has none.
/// </summary>
internal static class StremioCalendarCell
{
    public static StremioCalendarCellPress Press<TCard>(
        IReadOnlyCollection<TCard> releases,
        bool isCurrentMonth)
    {
        ArgumentNullException.ThrowIfNull(releases);
        return releases.Count switch
        {
            0 when isCurrentMonth => StremioCalendarCellPress.ShowEmptyDay,
            0 => StremioCalendarCellPress.Nothing,
            1 => StremioCalendarCellPress.OpenRelease,
            _ => StremioCalendarCellPress.ChooseRelease,
        };
    }

    /// <summary>
    /// What Narrator reads for a cell or a release list item: the long date
    /// in the interface language, then each release by name (the poster's
    /// name, "Series — S1E2"). A day of the month without releases adds
    /// <paramref name="noReleasesText"/>; a day of another month adds
    /// nothing, because only the shown month's episodes are loaded.
    /// </summary>
    public static string AutomationName(
        DateTime date,
        CultureInfo culture,
        IReadOnlyList<string> releaseNames,
        bool isCurrentMonth,
        string noReleasesText)
    {
        ArgumentNullException.ThrowIfNull(culture);
        ArgumentNullException.ThrowIfNull(releaseNames);
        ArgumentNullException.ThrowIfNull(noReleasesText);
        var parts = new List<string> { date.ToString("D", culture) };
        if (releaseNames.Count > 0)
            parts.AddRange(releaseNames);
        else if (isCurrentMonth)
            parts.Add(noReleasesText);
        return string.Join(", ", parts);
    }
}
