using System;
using System.Collections.Generic;
using System.Linq;
using Stremio.Addons;

namespace Stremio.Details;

/// <summary>What the sources list's status line says.</summary>
internal enum StremioStreamListStatus
{
    /// <summary>No addon returned a source: suggest installing one.</summary>
    NoStreams,

    /// <summary>Every source shows: "{n} streams available".</summary>
    AllStreams,

    /// <summary>One addon's sources show: "{shown} of {n} streams".</summary>
    Filtered,
}

/// <summary>
/// The provider filter of the details page's sources list. Like the
/// official clients, it groups sources by the addon that returned them
/// (its transport URL), not by the name a source shows.
/// </summary>
internal static class StremioStreamProviderFilter
{
    /// <summary>The filter key of "All", which shows every source.</summary>
    public const string AllProviders = "";

    /// <summary>
    /// One entry per addon in <paramref name="streams"/>, in the order its
    /// first source came, keyed by its transport URL (case-insensitive). The
    /// label is the addon's name, followed by its addon id when two addons
    /// share a name.
    /// </summary>
    public static IReadOnlyList<StremioStreamProvider> Providers(
        IEnumerable<AddonStreamResult> streams)
    {
        List<AddonStreamResult> providers = streams
            .GroupBy(stream => stream.Addon.StreamProviderKey, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .ToList();
        return providers
            .Select(stream =>
            {
                bool duplicateName = providers.Count(provider => string.Equals(
                    provider.ProviderName,
                    stream.ProviderName,
                    StringComparison.OrdinalIgnoreCase)) > 1;
                return new StremioStreamProvider(
                    stream.Addon.StreamProviderKey,
                    duplicateName
                        ? $"{stream.ProviderName} — {stream.Addon.StreamProviderAddonId}"
                        : stream.ProviderName);
            })
            .ToArray();
    }

    /// <summary>
    /// Whether the list shows <paramref name="stream"/> with the filter on
    /// <paramref name="providerKey"/>: every source for
    /// <see cref="AllProviders"/>, else the sources of that addon.
    /// </summary>
    public static bool Shows(AddonStreamResult stream, string providerKey) =>
        providerKey.Length == 0 || string.Equals(
            stream.Addon.StreamProviderKey,
            providerKey,
            StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The status line for <paramref name="loadedCount"/> loaded sources
    /// with the filter on <paramref name="providerKey"/>.
    /// </summary>
    public static StremioStreamListStatus Status(int loadedCount, string providerKey) =>
        loadedCount == 0
            ? StremioStreamListStatus.NoStreams
            : providerKey.Length == 0
                ? StremioStreamListStatus.AllStreams
                : StremioStreamListStatus.Filtered;
}

/// <param name="Key">The filter key: the addon's transport URL.</param>
/// <param name="Label">The name the filter shows.</param>
internal sealed record StremioStreamProvider(string Key, string Label);
