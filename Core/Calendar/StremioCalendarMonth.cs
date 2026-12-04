using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Stremio.Calendar;

/// <summary>
/// One day of the month grid and the releases shown on it.
/// </summary>
internal sealed record StremioCalendarGridDay<TCard>(
    DateTime Date,
    bool IsCurrentMonth,
    bool IsToday,
    IReadOnlyList<TCard> Releases);

/// <summary>
/// The month heading in the interface language: the month, the year, the
/// short names of the months either side, and the weekday names in grid
/// order (Monday first).
/// </summary>
internal sealed record StremioCalendarHeading(
    string MonthName,
    string Year,
    string PreviousMonthName,
    string NextMonthName,
    IReadOnlyList<string> WeekdayNames);

/// <summary>
/// The Calendar route's month: six Monday-first weeks starting on or before
/// the first of the month, so a month fits whatever weekday it starts on.
/// Months and grid days are calendar dates without a time zone (the first of
/// the month at midnight), so adding days never crosses a daylight-saving hour.
/// </summary>
internal static class StremioCalendarMonth
{
    public const int GridDayCount = 42;

    /// <summary>The grid's columns, as the weekday heading shows them.</summary>
    public static IReadOnlyList<DayOfWeek> WeekDays { get; } =
    [
        DayOfWeek.Monday,
        DayOfWeek.Tuesday,
        DayOfWeek.Wednesday,
        DayOfWeek.Thursday,
        DayOfWeek.Friday,
        DayOfWeek.Saturday,
        DayOfWeek.Sunday,
    ];

    public static DateTime FirstDayOf(DateTime date) => new(date.Year, date.Month, 1);

    /// <summary>The Monday on or before the first of <paramref name="month"/>.</summary>
    public static DateTime GridStart(DateTime month)
    {
        int mondayOffset = ((int)month.DayOfWeek + 6) % 7;
        return month.AddDays(-mondayOffset);
    }

    /// <summary>
    /// Whether a local release time falls in <paramref name="month"/>, from
    /// the first at midnight up to, but not including, the next first.
    /// </summary>
    public static bool Contains(DateTime month, DateTime localTime) =>
        localTime >= month && localTime < month.AddMonths(1);

    public static StremioCalendarHeading Heading(DateTime month, CultureInfo culture)
    {
        string[] dayNames = culture.DateTimeFormat.DayNames;
        return new StremioCalendarHeading(
            month.ToString("MMMM", culture),
            month.ToString("yyyy", culture),
            month.AddMonths(-1).ToString("MMM", culture),
            month.AddMonths(1).ToString("MMM", culture),
            WeekDays.Select(day => dayNames[(int)day]).ToArray());
    }

    /// <summary>
    /// The grid days of <paramref name="month"/>. A day's releases are the
    /// library items whose release info is that date, then the episodes
    /// released that day, each in their own order.
    /// </summary>
    public static IReadOnlyList<StremioCalendarGridDay<TCard>> BuildGrid<TCard>(
        DateTime month,
        DateTime today,
        IEnumerable<TCard> library,
        Func<TCard, string> releaseInfo,
        IEnumerable<(DateTime Date, TCard Card)> episodeReleases)
    {
        ArgumentNullException.ThrowIfNull(library);
        ArgumentNullException.ThrowIfNull(releaseInfo);
        ArgumentNullException.ThrowIfNull(episodeReleases);

        var days = new StremioCalendarGridDay<TCard>[GridDayCount];
        DateTime start = GridStart(month);
        for (int index = 0; index < GridDayCount; index++)
        {
            DateTime date = start.AddDays(index);
            TCard[] releases = library
                .Where(item => ReleaseMatchesDate(releaseInfo(item), date))
                .Concat(episodeReleases
                    .Where(item => item.Date.Date == date.Date)
                    .Select(item => item.Card))
                .ToArray();
            days[index] = new StremioCalendarGridDay<TCard>(
                date,
                date.Month == month.Month,
                date.Date == today.Date,
                releases);
        }
        return days;
    }

    /// <summary>
    /// Whether a library item's release info parses as a date on
    /// <paramref name="date"/>. Info with a UTC offset is read in local time.
    /// </summary>
    public static bool ReleaseMatchesDate(string releaseInfo, DateTime date) =>
        DateTime.TryParse(releaseInfo, CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime released) &&
        released.Date == date.Date;
}
