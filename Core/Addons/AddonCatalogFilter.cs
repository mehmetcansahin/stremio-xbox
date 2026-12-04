using System;
using System.Collections.Generic;
using System.Linq;

namespace Stremio.Addons;

/// <summary>
/// The Addons page filters: media type, search text, and the order of types
/// in the type menu (Discover's type filter uses the same order).
/// </summary>
public static class AddonCatalogFilter
{
    public static int TypeSortOrder(string type) =>
        type.ToLowerInvariant() switch
        {
            "movie" => 0,
            "series" => 1,
            "tv" => 2,
            "channel" => 3,
            _ => 4,
        };

    /// <summary>
    /// The types the type menu offers for these addons, without "all".
    /// </summary>
    public static string[] DistinctTypes(IEnumerable<AddonDescriptor> source) =>
        source
            .SelectMany(addon => addon.Manifest.Types)
            .Where(type => !string.IsNullOrWhiteSpace(type))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(TypeSortOrder)
            .ThenBy(type => type, StringComparer.CurrentCultureIgnoreCase)
            .ToArray();

    /// <summary>
    /// The addons of the selected type (or "all") that match the search
    /// text, in their original order.
    /// </summary>
    public static IEnumerable<AddonDescriptor> Filter(
        IEnumerable<AddonDescriptor> addons,
        string type,
        string query) =>
        addons.Where(addon => MatchesType(addon, type) && MatchesQuery(addon, query));

    public static bool MatchesType(AddonDescriptor addon, string type) =>
        string.Equals(type, "all", StringComparison.OrdinalIgnoreCase) ||
        addon.Manifest.Types.Any(candidate => string.Equals(
            candidate,
            type,
            StringComparison.OrdinalIgnoreCase));

    public static bool MatchesQuery(AddonDescriptor addon, string query) =>
        query.Length == 0 ||
        addon.Manifest.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
        addon.Manifest.Description.Contains(query, StringComparison.OrdinalIgnoreCase) ||
        addon.Manifest.Types.Any(type =>
            type.Contains(query, StringComparison.OrdinalIgnoreCase));
}
