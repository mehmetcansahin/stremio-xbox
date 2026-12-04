using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Stremio.Networking;

namespace Stremio.Addons;

public interface IAddonProtocolClient
{
    Task<AddonManifest> GetManifestAsync(
        Uri transportUrl,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<AddonMetaPreview>> GetCatalogAsync(
        Uri transportUrl,
        string type,
        string id,
        IReadOnlyDictionary<string, string>? extras,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<AddonDescriptor>> GetAddonCatalogAsync(
        Uri transportUrl,
        string type,
        string id,
        CancellationToken cancellationToken);

    Task<AddonMetaDetails> GetMetaAsync(
        Uri transportUrl,
        string type,
        string id,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<AddonStream>> GetStreamsAsync(
        Uri transportUrl,
        string type,
        string id,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<AddonSubtitle>> GetSubtitlesAsync(
        Uri transportUrl,
        string type,
        string id,
        IReadOnlyDictionary<string, string>? extras,
        CancellationToken cancellationToken);
}

public sealed class AddonProtocolClient : IAddonProtocolClient
{
    private readonly IStremioHttpTransport transport;
    private readonly Action<string>? diagnostic;

    public AddonProtocolClient(
        IStremioHttpTransport transport,
        Action<string>? diagnostic = null)
    {
        this.transport = transport ?? throw new ArgumentNullException(nameof(transport));
        this.diagnostic = diagnostic;
    }

    public async Task<AddonManifest> GetManifestAsync(
        Uri transportUrl,
        CancellationToken cancellationToken)
    {
        string json = await GetStringAsync(transportUrl, cancellationToken)
            .ConfigureAwait(false);
        return AddonProtocolParser.ParseManifest(json);
    }

    public async Task<IReadOnlyList<AddonMetaPreview>> GetCatalogAsync(
        Uri transportUrl,
        string type,
        string id,
        IReadOnlyDictionary<string, string>? extras,
        CancellationToken cancellationToken)
    {
        Uri uri = AddonRequestBuilder.BuildResourceUri(
            transportUrl,
            "catalog",
            type,
            id,
            extras);
        string json = await GetStringAsync(uri, cancellationToken)
            .ConfigureAwait(false);
        diagnostic?.Invoke(
            $"Addon catalog parse starting: {type}/{id} ({json.Length} chars)");
        IReadOnlyList<AddonMetaPreview> result = AddonProtocolParser.ParseCatalog(json);
        diagnostic?.Invoke(
            $"Addon catalog parse completed: {type}/{id} ({result.Count} items)");
        return result;
    }

    public async Task<IReadOnlyList<AddonDescriptor>> GetAddonCatalogAsync(
        Uri transportUrl,
        string type,
        string id,
        CancellationToken cancellationToken)
    {
        Uri uri = AddonRequestBuilder.BuildResourceUri(
            transportUrl,
            "addon_catalog",
            type,
            id);
        string json = await GetStringAsync(uri, cancellationToken)
            .ConfigureAwait(false);
        return AddonProtocolParser.ParseAddonCatalog(json);
    }

    public async Task<AddonMetaDetails> GetMetaAsync(
        Uri transportUrl,
        string type,
        string id,
        CancellationToken cancellationToken)
    {
        Uri uri = AddonRequestBuilder.BuildResourceUri(
            transportUrl,
            "meta",
            type,
            id);
        string json = await GetStringAsync(uri, cancellationToken)
            .ConfigureAwait(false);
        return AddonProtocolParser.ParseMeta(json);
    }

    public async Task<IReadOnlyList<AddonStream>> GetStreamsAsync(
        Uri transportUrl,
        string type,
        string id,
        CancellationToken cancellationToken)
    {
        Uri uri = AddonRequestBuilder.BuildResourceUri(
            transportUrl,
            "stream",
            type,
            id);
        string json = await GetStringAsync(uri, cancellationToken)
            .ConfigureAwait(false);
        return AddonProtocolParser.ParseStreams(json);
    }

    public async Task<IReadOnlyList<AddonSubtitle>> GetSubtitlesAsync(
        Uri transportUrl,
        string type,
        string id,
        IReadOnlyDictionary<string, string>? extras,
        CancellationToken cancellationToken)
    {
        Uri uri = AddonRequestBuilder.BuildResourceUri(
            transportUrl,
            "subtitles",
            type,
            id,
            extras);
        diagnostic?.Invoke(
            $"Addon subtitles request: host={uri.DnsSafeHost}; " +
            $"type={type}; idLength={id.Length}; extras=" +
            (extras is null || extras.Count == 0
                ? "none"
                : string.Join(",", extras.Keys)));
        string json = await GetStringAsync(uri, cancellationToken)
            .ConfigureAwait(false);
        IReadOnlyList<AddonSubtitle> result = AddonProtocolParser.ParseSubtitles(json);
        diagnostic?.Invoke(
            $"Addon subtitles parsed: host={uri.DnsSafeHost}; items={result.Count}");
        return result;
    }

    private async Task<string> GetStringAsync(
        Uri uri,
        CancellationToken cancellationToken)
    {
        StremioHttpResponse response = await transport.SendAsync(
                StremioHttpMethod.Get,
                uri,
                jsonContent: null,
                cancellationToken)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        return response.Content;
    }
}
