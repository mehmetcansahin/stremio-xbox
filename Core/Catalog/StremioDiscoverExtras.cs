using System;
using System.Collections.Generic;
using System.Globalization;
using Stremio.Addons;

namespace Stremio.Catalog;

/// <summary>
/// The extra filters Discover shows after the type and catalog pickers, and
/// the extras it sends with a catalog page.
/// </summary>
internal static class StremioDiscoverExtras
{
    /// <summary>
    /// Whether Discover shows a filter for the extra: every extra except the
    /// page offset, which paging sets, and a search query.
    /// </summary>
    public static bool IsFilter(string key) =>
        !string.Equals(key, "skip", StringComparison.OrdinalIgnoreCase) &&
        !string.Equals(key, "search", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The filter's label: the key split before each inner capital and
    /// title-cased in <paramref name="culture"/> ("imdbRating" is "Imdb
    /// Rating"), or "Filter" for an empty key.
    /// </summary>
    public static string Label(string key, CultureInfo culture)
    {
        ArgumentNullException.ThrowIfNull(culture);
        if (string.IsNullOrWhiteSpace(key))
            return "Filter";
        string separated = System.Text.RegularExpressions.Regex.Replace(
            key.Trim(),
            "([a-z0-9])([A-Z])",
            "$1 $2");
        return culture.TextInfo.ToTitleCase(separated.ToLower(culture));
    }

    /// <summary>
    /// Collects the extras of a page of <paramref name="catalog"/>: the
    /// value <paramref name="valueOf"/> reads for each filter extra, in
    /// manifest order, leaving out blank ones. Returns false at the first
    /// required extra without a value, reading no further; the page must not
    /// be requested then.
    /// </summary>
    /// <param name="extras">
    /// The values by key, ignoring case, or null when no filter has one.
    /// </param>
    public static bool TryCollect(
        AddonCatalogDescriptor catalog,
        Func<string, string> valueOf,
        out IReadOnlyDictionary<string, string>? extras,
        out string? missingRequiredKey)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(valueOf);
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (AddonCatalogExtra extra in catalog.Extras)
        {
            if (!IsFilter(extra.Key))
                continue;

            string value = valueOf(extra.Key);
            if (extra.IsRequired && string.IsNullOrWhiteSpace(value))
            {
                extras = null;
                missingRequiredKey = extra.Key;
                return false;
            }
            if (!string.IsNullOrWhiteSpace(value))
                values[extra.Key] = value;
        }

        extras = values.Count == 0 ? null : values;
        missingRequiredKey = null;
        return true;
    }

    /// <summary>
    /// Discover's status when a required extra has no value:
    /// <paramref name="selectCatalog"/> (the localized "Select catalog"),
    /// a colon and the extra's <see cref="Label"/>.
    /// </summary>
    public static string MissingRequiredStatus(
        string selectCatalog,
        string? missingRequiredKey,
        CultureInfo culture) =>
        $"{selectCatalog}: {Label(missingRequiredKey ?? string.Empty, culture)}";
}
