using System;
using System.Collections.Generic;
using System.Linq;
using Stremio.Addons;

namespace Stremio.Catalog;

/// <summary>
/// Which titles a catalog grid (Discover, Search) already shows. A title is
/// its type, ignoring case, and its id.
/// </summary>
internal static class StremioCatalogTitles
{
    /// <summary>
    /// Whether <paramref name="replacement"/> is the same titles in the same
    /// order as <paramref name="shown"/> (type ignoring case, id exactly), so
    /// the grid can keep its cards, their scroll position and focus.
    /// </summary>
    public static bool SameTitles(
        IReadOnlyList<AddonMetaPreview> shown,
        IReadOnlyList<AddonMetaPreview> replacement)
    {
        ArgumentNullException.ThrowIfNull(shown);
        ArgumentNullException.ThrowIfNull(replacement);
        return shown.Count == replacement.Count &&
            shown.Zip(replacement).All(pair =>
                string.Equals(pair.First.Type, pair.Second.Type, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(pair.First.Id, pair.Second.Id, StringComparison.Ordinal));
    }

    /// <summary>
    /// The items of a next <paramref name="page"/> to add after
    /// <paramref name="shown"/>, in page order: each title once, leaving out
    /// the ones already shown. Type and id both ignore case here.
    /// </summary>
    public static IReadOnlyList<AddonMetaPreview> NewTitles(
        IEnumerable<AddonMetaPreview> shown,
        IEnumerable<AddonMetaPreview> page)
    {
        ArgumentNullException.ThrowIfNull(shown);
        ArgumentNullException.ThrowIfNull(page);
        var existing = shown
            .Select(item => item.Type + "\n" + item.Id)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var added = new List<AddonMetaPreview>();
        foreach (AddonMetaPreview item in page)
        {
            if (existing.Add(item.Type + "\n" + item.Id))
                added.Add(item);
        }

        return added;
    }
}
