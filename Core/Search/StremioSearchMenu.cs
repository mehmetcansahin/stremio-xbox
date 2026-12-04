using System.Collections.Generic;

namespace Stremio.Search;

internal enum StremioSearchMenuEntryKind
{
    /// <summary>The "Search history" heading.</summary>
    HistoryHeader,

    /// <summary>A query to search: a recent search or a suggestion.</summary>
    Query,

    /// <summary>The "Clear history" button under the recent searches.</summary>
    ClearHistory,

    /// <summary>The line between the recent searches and the suggestions.</summary>
    Separator,

    /// <summary>The "Search suggestions" heading.</summary>
    SuggestionsHeader,
}

/// <summary>Where focus is, seen from the search box's menu.</summary>
internal enum StremioSearchMenuFocus
{
    /// <summary>No element has focus.</summary>
    None,

    /// <summary>The search box itself.</summary>
    SearchBox,

    /// <summary>One of the menu's entries.</summary>
    Menu,

    /// <summary>Anything else: the route's content, the rail, the header's buttons.</summary>
    Elsewhere,
}

/// <param name="Query">The query a <see cref="StremioSearchMenuEntryKind.Query"/> entry searches; null for the others.</param>
internal readonly record struct StremioSearchMenuEntry(
    StremioSearchMenuEntryKind Kind,
    string? Query = null);

/// <summary>
/// The menu under the search box: the recent searches with Clear history,
/// then the local index's suggestions for the query, like stremio-web's
/// search bar. The shell turns the entries into headings and buttons.
/// </summary>
internal static class StremioSearchMenu
{
    /// <summary>How many local index suggestions the menu shows.</summary>
    public const int SuggestionCount = 5;

    /// <summary>
    /// The entries for <paramref name="query"/>: empty, so the menu closes,
    /// when there is no recent search and no suggestion. The index is null
    /// until it has loaded; the history shows meanwhile.
    /// <paramref name="suggestionsFirst"/> (TV) lists the suggestions for a
    /// typed query above the history: the 540 px view fits about ten rows, so
    /// below eight recent searches they took ten Down presses (QA 567).
    /// </summary>
    public static IReadOnlyList<StremioSearchMenuEntry> Build(
        StremioSearchHistory history,
        StremioLocalSearchIndex? index,
        string query,
        bool suggestionsFirst = false)
    {
        IReadOnlyList<string> recent = history.Recent();
        IReadOnlyList<StremioLocalSearchItem> suggestions =
            index?.Search(query, SuggestionCount) ?? [];
        var entries = new List<StremioSearchMenuEntry>();
        if (suggestionsFirst)
            AddSuggestions(entries, suggestions);
        if (recent.Count > 0)
        {
            if (entries.Count > 0)
                entries.Add(new(StremioSearchMenuEntryKind.Separator));
            entries.Add(new(StremioSearchMenuEntryKind.HistoryHeader));
            foreach (string historyQuery in recent)
                entries.Add(new(StremioSearchMenuEntryKind.Query, historyQuery));
            entries.Add(new(StremioSearchMenuEntryKind.ClearHistory));
        }
        if (!suggestionsFirst)
            AddSuggestions(entries, suggestions);
        return entries;
    }

    private static void AddSuggestions(
        List<StremioSearchMenuEntry> entries,
        IReadOnlyList<StremioLocalSearchItem> suggestions)
    {
        if (suggestions.Count == 0)
            return;
        if (entries.Count > 0)
            entries.Add(new(StremioSearchMenuEntryKind.Separator));
        entries.Add(new(StremioSearchMenuEntryKind.SuggestionsHeader));
        foreach (StremioLocalSearchItem suggestion in suggestions)
            entries.Add(new(StremioSearchMenuEntryKind.Query, suggestion.Name));
    }

    /// <summary>
    /// Whether the open menu stays open with focus at
    /// <paramref name="focus"/>, when <paramref name="routeChanged"/> says
    /// the shell has just shown another route. It stays only on its own
    /// route, while focus is on the search box or one of its entries.
    /// Official SearchBar closes its history on a press outside its
    /// container (searchHistoryOnClose), and each route renders its own
    /// SearchBar in MainNavBars, so a route change drops an open history
    /// with the old route. The Xbox header box outlives the route: B from the
    /// box went back a route and left the history over it (wave 28).
    /// </summary>
    public static bool StaysOpen(StremioSearchMenuFocus focus, bool routeChanged) =>
        !routeChanged &&
        (focus is StremioSearchMenuFocus.SearchBox or StremioSearchMenuFocus.Menu);
}
