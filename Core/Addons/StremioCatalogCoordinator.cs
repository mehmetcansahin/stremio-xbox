using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;

namespace Stremio.Addons;

/// <summary>
/// Identifies one catalog exposed by one installed addon.  The addon identity is
/// part of the route because different addons may publish the same type/id pair.
/// </summary>
public sealed record StremioCatalogRoute(
    AddonDescriptor Addon,
    AddonCatalogDescriptor Catalog)
{
    public string ProviderName => Addon.StreamProviderDisplayName;

    public string Type => Catalog.Type;

    public string Id => Catalog.Id;

    public string Name => Catalog.Name;
}

public sealed record StremioHomeCatalogRow(
    StremioCatalogRoute Route,
    IReadOnlyList<AddonMetaPreview> Items,
    bool Failed = false);

public enum StremioHomeCatalogOutcome
{
    Populated,
    Empty,
    Failed,
}

public static class StremioHomeCatalogOutcomePolicy
{
    public static StremioHomeCatalogOutcome Determine(
        IReadOnlyList<StremioHomeCatalogRow> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);
        if (rows.Any(row => row.Items.Count > 0))
            return StremioHomeCatalogOutcome.Populated;
        if (rows.Any(row => row.Failed))
            return StremioHomeCatalogOutcome.Failed;
        return StremioHomeCatalogOutcome.Empty;
    }
}

public sealed record AddonStreamResult(
    AddonDescriptor Addon,
    AddonStream Stream)
{
    public string ProviderName => Addon.StreamProviderDisplayName;
}

public sealed record AddonSubtitleResult(
    AddonDescriptor Addon,
    AddonSubtitle Subtitle)
{
    public string ProviderName => Addon.StreamProviderDisplayName;
}

public sealed class StremioCatalogCoordinator(
    IAddonProtocolClient client,
    IReadOnlyList<AddonDescriptor> addons,
    Action<string>? diagnostic = null)
{
    /// <summary>
    /// How long one Board row may take. It is shorter than the transport's
    /// 20 s attempt, so a stalled addon gives up after one attempt instead of
    /// two. In the 462-476 console QA logs a second attempt never rescued a
    /// Home catalog, and fewer than 0.1 % of rows arrived after 15 s.
    /// </summary>
    public static readonly TimeSpan HomeCatalogRowBudget = TimeSpan.FromSeconds(15);

    /// <summary>
    /// Returns every installed-addon catalog in addon/manifest order.  Callers
    /// should retain the route, rather than only type/id, so duplicate catalog
    /// identifiers from different providers remain addressable.
    /// </summary>
    public IReadOnlyList<StremioCatalogRoute> GetCatalogs()
    {
        var result = new List<StremioCatalogRoute>();
        for (int addonIndex = 0; addonIndex < addons.Count; addonIndex++)
        {
            AddonDescriptor addon = addons[addonIndex];
            for (int catalogIndex = 0; catalogIndex < addon.Manifest.Catalogs.Count; catalogIndex++)
                result.Add(new StremioCatalogRoute(addon, addon.Manifest.Catalogs[catalogIndex]));
        }

        return result;
    }

    /// <summary>
    /// The catalogs the Board loads: every installed-addon catalog without
    /// user-provided required extras, in addon/manifest order.
    /// </summary>
    public IReadOnlyList<StremioCatalogRoute> GetHomeCatalogs() =>
        GetCatalogs().Where(route => route.Catalog.RequiredExtras.Count == 0).ToArray();

    /// <summary>
    /// Loads every <see cref="GetHomeCatalogs"/> catalog at once and returns
    /// the rows in that order.  Rows retain their provider/catalog identity
    /// even when a provider is offline and therefore returns no items.
    /// <paramref name="rowLoaded"/> receives each row with its catalog index
    /// as soon as it settles, on the thread that completed it, so the Board
    /// need not wait for the slowest addon.  A row that takes longer than
    /// <paramref name="rowBudget"/> settles as failed.
    /// </summary>
    public async Task<IReadOnlyList<StremioHomeCatalogRow>> LoadHomeCatalogRowsAsync(
        CancellationToken cancellationToken,
        TimeSpan? rowBudget = null,
        Action<int, StremioHomeCatalogRow>? rowLoaded = null)
    {
        if (rowBudget is { } budget)
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(budget, TimeSpan.Zero);
        IReadOnlyList<StremioCatalogRoute> catalogs = GetHomeCatalogs();
        if (catalogs.Count == 0)
            return [];

        var tasks = new Task<StremioHomeCatalogRow>[catalogs.Count];
        for (int index = 0; index < catalogs.Count; index++)
        {
            tasks[index] = LoadAndReportHomeCatalogRowAsync(
                index,
                catalogs[index],
                rowBudget,
                rowLoaded,
                cancellationToken);
        }

        return await Task.WhenAll(tasks);
    }

    /// <summary>
    /// Loads a specific installed-addon catalog and forwards any extras declared
    /// by its manifest.  Required extras are validated before network activity.
    /// A failed request reaches the caller, which offers a retry, rather than
    /// reading as an empty page.
    /// </summary>
    public async Task<IReadOnlyList<AddonMetaPreview>> LoadCatalogPageAsync(
        StremioCatalogRoute route,
        IReadOnlyDictionary<string, string>? extras,
        int skip,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(route);
        ArgumentOutOfRangeException.ThrowIfNegative(skip);
        IReadOnlyDictionary<string, string>? normalizedExtras = NormalizeCatalogExtras(
            route.Catalog,
            extras,
            skip);
        return await client.GetCatalogAsync(
            route.Addon.TransportUrl,
            route.Type,
            route.Id,
            normalizedExtras,
            cancellationToken);
    }

    /// <summary>
    /// Searches every search catalog at once and merges the results. A failed
    /// addon leaves out its results; when every one failed, the first failure
    /// is thrown rather than an empty result.
    /// </summary>
    public async Task<IReadOnlyList<AddonMetaPreview>> SearchAsync(
        string query,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(query))
            return [];

        var tasks = new List<Task<SearchCatalogResult>>();
        for (int addonIndex = 0; addonIndex < addons.Count; addonIndex++)
        {
            AddonDescriptor addon = addons[addonIndex];
            for (int catalogIndex = 0; catalogIndex < addon.Manifest.Catalogs.Count; catalogIndex++)
            {
                AddonCatalogDescriptor catalog = addon.Manifest.Catalogs[catalogIndex];
                if (!catalog.SupportsSearch || catalog.RequiredExtras.Any(
                    extra => !string.Equals(extra, "search", StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                tasks.Add(TrySearchCatalogAsync(
                    addon,
                    catalog.Type,
                    catalog.Id,
                    query.Trim(),
                    cancellationToken));
            }
        }

        if (tasks.Count == 0)
            return [];

        SearchCatalogResult[] responses = await Task.WhenAll(tasks);
        if (Array.TrueForAll(responses, response => response.Failure is not null))
            ExceptionDispatchInfo.Throw(responses[0].Failure!);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<AddonMetaPreview>();
        for (int responseIndex = 0; responseIndex < responses.Length; responseIndex++)
        {
            IReadOnlyList<AddonMetaPreview> response = responses[responseIndex].Items;
            for (int itemIndex = 0; itemIndex < response.Count; itemIndex++)
            {
                AddonMetaPreview item = response[itemIndex];
                if (seen.Add(item.Type + "\n" + item.Id))
                    result.Add(item);
            }
        }

        return result;
    }

    public async Task<AddonMetaDetails> LoadDetailsAsync(
        AddonMetaPreview preview,
        CancellationToken cancellationToken)
    {
        for (int index = 0; index < addons.Count; index++)
        {
            AddonDescriptor addon = addons[index];
            if (!addon.Manifest.Supports("meta", preview.Type, preview.Id))
                continue;

            try
            {
                return await client.GetMetaAsync(
                    addon.TransportUrl,
                    preview.Type,
                    preview.Id,
                    cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception) when (IsRecoverableAddonFailure(exception))
            {
            }
        }

        return new AddonMetaDetails(preview, [], [], []) { IsPreviewOnly = true };
    }

    public async Task<IReadOnlyList<AddonStreamResult>> LoadStreamsAsync(
        string type,
        string videoId,
        CancellationToken cancellationToken)
    {
        var tasks = new List<Task<IReadOnlyList<AddonStreamResult>>>();
        for (int index = 0; index < addons.Count; index++)
        {
            AddonDescriptor addon = addons[index];
            if (addon.Manifest.Supports("stream", type, videoId))
                tasks.Add(TryLoadStreamsAsync(addon, type, videoId, cancellationToken));
        }

        if (tasks.Count == 0)
            return [];

        IReadOnlyList<AddonStreamResult>[] responses = await Task.WhenAll(tasks);
        return responses.SelectMany(response => response).ToArray();
    }

    public async Task<IReadOnlyList<AddonSubtitleResult>> LoadSubtitlesAsync(
        string type,
        string videoId,
        IReadOnlyDictionary<string, string>? extras,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<AddonDescriptor> supportingAddons = GetSubtitleAddons(type, videoId);
        diagnostic?.Invoke(
            $"Subtitle providers selected: {supportingAddons.Count}; " +
            $"type={SafeDiagnosticValue(type)}; extras={FormatExtraKeys(extras)}");
        using var providerGate = new SemaphoreSlim(2, 2);
        var tasks = new List<Task<IReadOnlyList<AddonSubtitleResult>>>(supportingAddons.Count);
        for (int index = 0; index < supportingAddons.Count; index++)
        {
            AddonDescriptor addon = supportingAddons[index];
            tasks.Add(LoadSubtitleProviderWithLimitAsync(
                addon,
                type,
                videoId,
                extras,
                providerGate,
                cancellationToken));
        }

        if (tasks.Count == 0)
            return [];

        IReadOnlyList<AddonSubtitleResult>[] responses = await Task.WhenAll(tasks);
        return responses.SelectMany(response => response).ToArray();
    }

    private async Task<IReadOnlyList<AddonSubtitleResult>> LoadSubtitleProviderWithLimitAsync(
        AddonDescriptor addon,
        string type,
        string videoId,
        IReadOnlyDictionary<string, string>? extras,
        SemaphoreSlim providerGate,
        CancellationToken cancellationToken)
    {
        await providerGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await TryLoadSubtitlesAsync(
                addon,
                type,
                videoId,
                extras,
                cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            providerGate.Release();
        }
    }

    public IReadOnlyList<AddonDescriptor> GetSubtitleAddons(string type, string videoId)
    {
        var result = new List<AddonDescriptor>();
        for (int index = 0; index < addons.Count; index++)
        {
            AddonDescriptor addon = addons[index];
            if (addon.Manifest.Supports("subtitles", type, videoId))
                result.Add(addon);
        }
        return result;
    }

    private readonly record struct SearchCatalogResult(
        IReadOnlyList<AddonMetaPreview> Items,
        Exception? Failure);

    private async Task<SearchCatalogResult> TrySearchCatalogAsync(
        AddonDescriptor addon,
        string type,
        string catalogId,
        string query,
        CancellationToken cancellationToken)
    {
        try
        {
            return new(
                await client.GetCatalogAsync(
                    addon.TransportUrl,
                    type,
                    catalogId,
                    new Dictionary<string, string> { ["search"] = query },
                    cancellationToken),
                Failure: null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (IsRecoverableAddonFailure(exception))
        {
            return new([], exception);
        }
    }

    private async Task<StremioHomeCatalogRow> LoadAndReportHomeCatalogRowAsync(
        int index,
        StremioCatalogRoute route,
        TimeSpan? budget,
        Action<int, StremioHomeCatalogRow>? rowLoaded,
        CancellationToken cancellationToken)
    {
        StremioHomeCatalogRow row = await LoadHomeCatalogRowAsync(
            route,
            budget,
            cancellationToken).ConfigureAwait(false);
        rowLoaded?.Invoke(index, row);
        return row;
    }

    private async Task<StremioHomeCatalogRow> LoadHomeCatalogRowAsync(
        StremioCatalogRoute route,
        TimeSpan? budget,
        CancellationToken cancellationToken)
    {
        // The budget cancels only this row's request. A transport that
        // retries a timed-out attempt stops there instead of starting the
        // next attempt; other requests keep the full retry policy.
        using var budgetCancellation =
            CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (budget is { } limit)
            budgetCancellation.CancelAfter(limit);
        CancellationToken requestToken = budgetCancellation.Token;
        try
        {
            IReadOnlyList<AddonMetaPreview> items = await client.GetCatalogAsync(
                route.Addon.TransportUrl,
                route.Type,
                route.Id,
                extras: null,
                requestToken).ConfigureAwait(false);
            return new StremioHomeCatalogRow(route, items);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException) when (requestToken.IsCancellationRequested)
        {
            string seconds = budget!.Value.TotalSeconds.ToString(
                "0.###",
                System.Globalization.CultureInfo.InvariantCulture);
            diagnostic?.Invoke(
                $"Home catalog row timed out after {seconds} s: " +
                $"{SafeAddonId(route.Addon)} " +
                $"{SafeDiagnosticValue(route.Type)}/{SafeDiagnosticValue(route.Id)}");
            return new StremioHomeCatalogRow(route, [], Failed: true);
        }
        catch (Exception exception) when (IsRecoverableAddonFailure(exception))
        {
            return new StremioHomeCatalogRow(route, [], Failed: true);
        }
    }

    private static IReadOnlyDictionary<string, string>? NormalizeCatalogExtras(
        AddonCatalogDescriptor catalog,
        IReadOnlyDictionary<string, string>? extras,
        int skip)
    {
        var normalized = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (extras is not null)
        {
            foreach (KeyValuePair<string, string> extra in extras)
            {
                string requestedName = extra.Key?.Trim() ?? string.Empty;
                string? manifestName = FindExtraName(catalog.SupportedExtras, requestedName);
                if (manifestName is null)
                {
                    throw new ArgumentException(
                        $"Catalog '{catalog.Type}/{catalog.Id}' does not support extra '{requestedName}'.",
                        nameof(extras));
                }

                normalized[manifestName] = extra.Value ?? string.Empty;
            }
        }

        if (catalog.SupportsSkip &&
            (skip > 0 || ContainsExtra(catalog.RequiredExtras, "skip")))
        {
            normalized[FindExtraName(catalog.SupportedExtras, "skip") ?? "skip"] =
                skip.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        for (int index = 0; index < catalog.RequiredExtras.Count; index++)
        {
            string required = catalog.RequiredExtras[index];
            if (!normalized.TryGetValue(required, out string? value) ||
                string.IsNullOrWhiteSpace(value))
            {
                throw new ArgumentException(
                    $"Catalog '{catalog.Type}/{catalog.Id}' requires extra '{required}'.",
                    nameof(extras));
            }
        }

        return normalized.Count == 0 ? null : normalized;
    }

    private static bool ContainsExtra(IReadOnlyList<string> extras, string name) =>
        FindExtraName(extras, name) is not null;

    private static string? FindExtraName(IReadOnlyList<string> extras, string name)
    {
        for (int index = 0; index < extras.Count; index++)
        {
            if (string.Equals(extras[index], name, StringComparison.OrdinalIgnoreCase))
                return extras[index];
        }

        return null;
    }

    private async Task<IReadOnlyList<AddonStreamResult>> TryLoadStreamsAsync(
        AddonDescriptor addon,
        string type,
        string videoId,
        CancellationToken cancellationToken)
    {
        try
        {
            IReadOnlyList<AddonStream> streams = await client.GetStreamsAsync(
                addon.TransportUrl,
                type,
                videoId,
                cancellationToken);
            return streams.Select(stream => new AddonStreamResult(addon, stream)).ToArray();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (IsRecoverableAddonFailure(exception))
        {
            return [];
        }
    }

    private async Task<IReadOnlyList<AddonSubtitleResult>> TryLoadSubtitlesAsync(
        AddonDescriptor addon,
        string type,
        string videoId,
        IReadOnlyDictionary<string, string>? extras,
        CancellationToken cancellationToken)
    {
        try
        {
            IReadOnlyList<AddonSubtitle> subtitles = await client.GetSubtitlesAsync(
                addon.TransportUrl,
                type,
                videoId,
                extras,
                cancellationToken);
            diagnostic?.Invoke(
                $"Subtitle provider completed: {SafeAddonId(addon)}; " +
                $"items={subtitles.Count}");
            return subtitles.Select(
                subtitle => new AddonSubtitleResult(addon, subtitle)).ToArray();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (IsRecoverableAddonFailure(exception))
        {
            diagnostic?.Invoke(
                $"Subtitle provider failed: {SafeAddonId(addon)}; " +
                $"error={exception.GetType().Name}");
            return [];
        }
    }

    private static string SafeAddonId(AddonDescriptor addon) =>
        SafeDiagnosticValue(addon.Manifest.Id);

    private static string SafeDiagnosticValue(string? value)
    {
        string normalized = value?.Trim() ?? string.Empty;
        if (normalized.Length == 0)
            return "unknown";
        return normalized.Length <= 80 ? normalized : normalized[..80];
    }

    private static string FormatExtraKeys(IReadOnlyDictionary<string, string>? extras) =>
        extras is null || extras.Count == 0
            ? "none"
            : string.Join(",", extras.Keys
                .Where(key => !string.IsNullOrWhiteSpace(key))
                .Select(SafeDiagnosticValue)
                .OrderBy(key => key, StringComparer.Ordinal));

    private static bool IsRecoverableAddonFailure(Exception exception)
    {
        return exception is FormatException or InvalidOperationException or
            System.Net.Http.HttpRequestException or TaskCanceledException or
            TimeoutException;
    }
}
