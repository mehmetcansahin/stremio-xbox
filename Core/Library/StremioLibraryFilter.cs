using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Stremio.Account;

namespace Stremio.Library;

/// <summary>
/// The Library page's type filter and sort. The sort values are the Tags
/// of the page's sort buttons.
/// </summary>
internal static class StremioLibraryFilter
{
    /// <summary>The type filter value that shows every type.</summary>
    public const string AllTypes = "all";

    /// <summary>
    /// The sort the page starts with: the Library's own order. An unknown
    /// sort value keeps that order too.
    /// </summary>
    public const string LastWatchedSort = "last";

    /// <summary>
    /// The cards of <paramref name="library"/> of <paramref name="type"/>
    /// (any type for <see cref="AllTypes"/>), sorted or filtered by
    /// <paramref name="sort"/>: "az"/"za" by name in
    /// <paramref name="culture"/> ignoring case, "most" by watch count (core's
    /// Sort::TimesWatched), "watched"/"unwatched" by whether the title is
    /// watched (<see cref="StremioWatchedState.IsTitleWatched"/>).
    /// </summary>
    public static TCard[] Apply<TCard>(
        IEnumerable<TCard> library,
        string type,
        string sort,
        CultureInfo culture)
        where TCard : IStremioAccountMediaCard
    {
        IEnumerable<TCard> items = library;
        if (!string.Equals(type, AllTypes, StringComparison.OrdinalIgnoreCase))
            items = items.Where(item => string.Equals(item.Type, type, StringComparison.OrdinalIgnoreCase));

        StringComparer names = StringComparer.Create(culture, ignoreCase: true);
        items = sort switch
        {
            "az" => items.OrderBy(item => item.Name, names),
            "za" => items.OrderByDescending(item => item.Name, names),
            "most" => items.OrderByDescending(item => item.TimesWatched),
            "watched" => items.Where(item => StremioWatchedState.IsTitleWatched(item)),
            "unwatched" => items.Where(item => !StremioWatchedState.IsTitleWatched(item)),
            _ => items,
        };
        return items.ToArray();
    }
}
