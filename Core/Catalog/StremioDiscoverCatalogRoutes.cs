using System;
using System.Collections.Generic;
using System.Linq;
using Stremio.Addons;

namespace Stremio.Catalog;

/// <summary>
/// What the Discover type and catalog pickers offer and select. See All on
/// a Board row fills them with the row's own type and catalog.
/// </summary>
internal static class StremioDiscoverCatalogRoutes
{
    /// <summary>
    /// Every installed catalog type once (its first spelling), in
    /// <see cref="AddonCatalogFilter.TypeSortOrder"/> order, then by name.
    /// </summary>
    public static string[] Types(IEnumerable<StremioCatalogRoute> catalogs)
    {
        ArgumentNullException.ThrowIfNull(catalogs);
        return catalogs
            .Select(route => route.Type)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(AddonCatalogFilter.TypeSortOrder)
            .ThenBy(type => type, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    /// <summary>
    /// The type picker's selection: <paramref name="preferredType"/> when
    /// offered, otherwise the first type, or -1 when there is none.
    /// </summary>
    public static int TypeIndex(IReadOnlyList<string> types, string? preferredType)
    {
        ArgumentNullException.ThrowIfNull(types);
        for (int index = 0; index < types.Count; index++)
        {
            if (string.Equals(types[index], preferredType, StringComparison.OrdinalIgnoreCase))
                return index;
        }

        return types.Count > 0 ? 0 : -1;
    }

    /// <summary>
    /// The catalogs of <paramref name="type"/> that Discover can open, in
    /// installed-addon/manifest order: a catalog that requires an extra
    /// Discover has no value for is left out.
    /// </summary>
    public static StremioCatalogRoute[] CatalogsOfType(
        IEnumerable<StremioCatalogRoute> catalogs,
        string type)
    {
        ArgumentNullException.ThrowIfNull(catalogs);
        return catalogs
            .Where(route => string.Equals(
                route.Type,
                type,
                StringComparison.OrdinalIgnoreCase))
            .Where(route => !route.Catalog.RequiredExtras.Any(IsNonDiscoverCatalogExtra))
            .ToArray();
    }

    /// <summary>
    /// The catalog picker's label: the catalog name, followed by its
    /// provider when another catalog in <paramref name="routes"/> has the
    /// same name.
    /// </summary>
    public static string Label(
        IReadOnlyList<StremioCatalogRoute> routes,
        StremioCatalogRoute route)
    {
        ArgumentNullException.ThrowIfNull(routes);
        ArgumentNullException.ThrowIfNull(route);
        bool duplicateName = routes.Count(candidate => string.Equals(
            candidate.Name,
            route.Name,
            StringComparison.OrdinalIgnoreCase)) > 1;
        return duplicateName
            ? $"{route.Name} — {route.ProviderName}"
            : route.Name;
    }

    /// <summary>
    /// The catalog picker's selection: the catalog with the id of
    /// <paramref name="preferred"/> from the same installation (the Board row
    /// of See All, or the catalog picked before), otherwise the first
    /// catalog, or -1 when there is none. Another installation's catalog with
    /// the same id, of another addon or of the same one under another
    /// address, is never taken for it.
    /// </summary>
    public static int CatalogIndex(
        IReadOnlyList<StremioCatalogRoute> routes,
        StremioCatalogRoute? preferred)
    {
        ArgumentNullException.ThrowIfNull(routes);
        if (preferred is not null)
        {
            for (int index = 0; index < routes.Count; index++)
            {
                StremioCatalogRoute route = routes[index];
                if (route.Addon.TransportUrl == preferred.Addon.TransportUrl &&
                    string.Equals(route.Id, preferred.Id, StringComparison.OrdinalIgnoreCase))
                {
                    return index;
                }
            }
        }

        return routes.Count > 0 ? 0 : -1;
    }

    /// <summary>
    /// Extras Discover has no value for: a search query, and the video ids
    /// the official app sends for library notifications and the calendar.
    /// </summary>
    public static bool IsNonDiscoverCatalogExtra(string key) =>
        string.Equals(key, "search", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(key, "lastVideosIds", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(key, "calendarVideosIds", StringComparison.OrdinalIgnoreCase);
}
