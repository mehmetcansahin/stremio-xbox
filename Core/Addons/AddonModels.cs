using System;
using System.Collections.Generic;

namespace Stremio.Addons;

public sealed record AddonResourceDescriptor(
    string Name,
    IReadOnlyList<string> Types,
    IReadOnlyList<string> IdPrefixes);

/// <summary>
/// A declared catalog extra from an addon manifest.  Catalog URLs use
/// <see cref="Key"/> as the protocol key; <see cref="Options"/> contains the
/// addon-provided values when the manifest constrains the extra.
/// </summary>
public sealed record AddonCatalogExtra(
    string Key,
    bool IsRequired,
    IReadOnlyList<string> Options);

public sealed record AddonCatalogDescriptor(
    string Type,
    string Id,
    string Name,
    IReadOnlyList<string> SupportedExtras,
    IReadOnlyList<string> RequiredExtras,
    IReadOnlyList<string> Genres)
{
    private IReadOnlyList<AddonCatalogExtra>? declaredExtras;

    /// <summary>
    /// Full manifest declarations for every supported catalog extra.
    ///
    /// The legacy SupportedExtras/RequiredExtras/Genres fields remain the
    /// positional record contract for persisted and existing callers.  When a
    /// descriptor was created through that older contract, expose an equivalent
    /// declaration set so new dynamic clients can still render its controls.
    /// </summary>
    public IReadOnlyList<AddonCatalogExtra> Extras
    {
        get => declaredExtras ?? CreateLegacyExtras(
            SupportedExtras,
            RequiredExtras,
            Genres);
        init => declaredExtras = value ?? [];
    }

    public bool SupportsSearch => Contains(SupportedExtras, "search");

    public bool SupportsSkip => Contains(SupportedExtras, "skip");

    private static bool Contains(IReadOnlyList<string> values, string value)
    {
        for (int index = 0; index < values.Count; index++)
        {
            if (string.Equals(values[index], value, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    private static IReadOnlyList<AddonCatalogExtra> CreateLegacyExtras(
        IReadOnlyList<string> supportedExtras,
        IReadOnlyList<string> requiredExtras,
        IReadOnlyList<string> genres)
    {
        var result = new List<AddonCatalogExtra>();
        for (int index = 0; index < supportedExtras.Count; index++)
        {
            string key = supportedExtras[index];
            if (string.IsNullOrWhiteSpace(key) || ContainsExtra(result, key))
                continue;

            bool isRequired = Contains(requiredExtras, key);
            IReadOnlyList<string> options = string.Equals(
                key,
                "genre",
                StringComparison.OrdinalIgnoreCase)
                ? genres
                : [];
            result.Add(new AddonCatalogExtra(key, isRequired, options));
        }

        // A malformed-but-common legacy descriptor can declare an item required
        // without repeating it in extraSupported.  Keep it visible to a dynamic
        // client instead of silently dropping the requirement.
        for (int index = 0; index < requiredExtras.Count; index++)
        {
            string key = requiredExtras[index];
            if (string.IsNullOrWhiteSpace(key) || ContainsExtra(result, key))
                continue;
            result.Add(new AddonCatalogExtra(key, true, []));
        }

        return result;
    }

    private static bool ContainsExtra(IReadOnlyList<AddonCatalogExtra> extras, string key)
    {
        for (int index = 0; index < extras.Count; index++)
        {
            if (string.Equals(extras[index].Key, key, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }
}

public sealed record AddonManifest(
    string Id,
    string Version,
    string Name,
    string Description,
    Uri? LogoUri,
    IReadOnlyList<string> Types,
    IReadOnlyList<string> IdPrefixes,
    IReadOnlyList<AddonResourceDescriptor> Resources,
    IReadOnlyList<AddonCatalogDescriptor> Catalogs)
{
    public bool IsConfigurable { get; init; }

    public bool IsConfigurationRequired { get; init; }

    /// <summary>
    /// The manifest JSON this record was parsed from, pushed to the account
    /// unchanged. Empty for a manifest built in code. A copy made with
    /// <c>with</c> keeps it, so change a parsed manifest only by parsing again.
    /// </summary>
    public ReadOnlyMemory<byte> SourceJson { get; init; }

    public bool Supports(string resource, string type, string id)
    {
        if (string.Equals(resource, "catalog", StringComparison.OrdinalIgnoreCase))
        {
            for (int catalogIndex = 0; catalogIndex < Catalogs.Count; catalogIndex++)
            {
                AddonCatalogDescriptor catalog = Catalogs[catalogIndex];
                if (string.Equals(catalog.Type, type, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(catalog.Id, id, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        for (int index = 0; index < Resources.Count; index++)
        {
            AddonResourceDescriptor candidate = Resources[index];
            if (!string.Equals(candidate.Name, resource, StringComparison.OrdinalIgnoreCase))
                continue;

            IReadOnlyList<string> types = candidate.Types.Count == 0
                ? Types
                : candidate.Types;
            if (types.Count > 0 && !Contains(types, type))
                continue;

            IReadOnlyList<string> prefixes = candidate.IdPrefixes.Count == 0
                ? IdPrefixes
                : candidate.IdPrefixes;
            if (prefixes.Count == 0 || StartsWithAny(id, prefixes))
                return true;
        }

        return false;
    }

    private static bool Contains(IReadOnlyList<string> values, string value)
    {
        for (int index = 0; index < values.Count; index++)
        {
            if (string.Equals(values[index], value, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    private static bool StartsWithAny(string value, IReadOnlyList<string> prefixes)
    {
        for (int index = 0; index < prefixes.Count; index++)
        {
            if (value.StartsWith(prefixes[index], StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }
}

public sealed record AddonDescriptor(
    AddonManifest Manifest,
    Uri TransportUrl,
    bool IsOfficial,
    bool IsProtected = false)
{
    /// <summary>
    /// Stable stream-provider key. The official clients group stream responses
    /// by add-on transport URL, not by the manifest or per-stream display name.
    /// </summary>
    public string StreamProviderKey => TransportUrl.AbsoluteUri;

    /// <summary>
    /// The manifest identity retained alongside <see cref="StreamProviderKey"/>
    /// for diagnostics, persistence, and display disambiguation.
    /// </summary>
    public string StreamProviderAddonId => Manifest.Id;

    /// <summary>
    /// The add-on label to display when a stream does not provide its own name.
    /// A malformed community manifest must not make a provider unaddressable.
    /// </summary>
    public string StreamProviderDisplayName => !string.IsNullOrWhiteSpace(Manifest.Name)
        ? Manifest.Name
        : !string.IsNullOrWhiteSpace(Manifest.Id)
            ? Manifest.Id
            : TransportUrl.Host;
}

public sealed record AddonMetaPreview(
    string Id,
    string Type,
    string Name,
    Uri? PosterUri,
    Uri? BackgroundUri,
    Uri? LogoUri,
    string Description,
    string ReleaseInfo,
    string Runtime,
    double? Rating,
    IReadOnlyList<string> Genres);

public sealed record AddonVideo(
    string Id,
    string Title,
    int? Season,
    int? Episode,
    DateTimeOffset? Released,
    Uri? ThumbnailUri);

public sealed record AddonMetaDetails(
    AddonMetaPreview Preview,
    IReadOnlyList<string> Cast,
    IReadOnlyList<string> Directors,
    IReadOnlyList<AddonVideo> Videos)
{
    public IReadOnlyList<AddonTrailer> Trailers { get; init; } = [];

    /// <summary>The meta's behaviorHints.isLive: a live channel.</summary>
    public bool IsLive { get; init; }

    /// <summary>
    /// No addon gave the meta: these details are the catalog preview alone,
    /// because no installed addon supports the title's id or each one that
    /// does failed.
    /// </summary>
    public bool IsPreviewOnly { get; init; }
}

public sealed record AddonTrailer(string Source, string Title)
{
    public Uri WatchUri => new(
        "https://www.youtube.com/watch?v=" + Uri.EscapeDataString(Source),
        UriKind.Absolute);
}

public sealed record AddonStream(
    string Name,
    string Title,
    Uri? Url,
    string InfoHash,
    int? FileIndex,
    IReadOnlyList<string> Sources,
    string FileName,
    long? VideoSize,
    bool NotWebReady)
{
    /// <summary>
    /// Addon-provided continuity key from behaviorHints.bingeGroup.  Stremio
    /// uses this to keep the same release/quality when advancing episodes.
    /// </summary>
    public string BingeGroup { get; init; } = string.Empty;

    /// <summary>
    /// Protocol-native stream description. Older add-ons may send the same
    /// content as <c>title</c>; <see cref="Title"/> remains populated for both
    /// forms to preserve existing callers.
    /// </summary>
    public string Description { get; init; } = string.Empty;

    /// <summary>
    /// OpenSubtitles-compatible file hash supplied by behaviorHints.videoHash.
    /// This is distinct from the torrent infoHash identifying torrent metadata.
    /// </summary>
    public string VideoHash { get; init; } = string.Empty;

    /// <summary>
    /// Optional visual supplied by the stream response itself.
    /// </summary>
    public Uri? ThumbnailUri { get; init; }

    /// <summary>
    /// Stream-scoped subtitles, kept separate from the add-on's standalone
    /// subtitles resource.
    /// </summary>
    public IReadOnlyList<AddonSubtitle> Subtitles { get; init; } = [];

    public bool IsTorrent =>
        !string.IsNullOrWhiteSpace(InfoHash) ||
        (Url is { IsAbsoluteUri: true } url &&
         string.Equals(url.Scheme, "magnet", StringComparison.OrdinalIgnoreCase));

    public string DisplayTitle => string.IsNullOrWhiteSpace(Title)
        ? string.IsNullOrWhiteSpace(Name) ? "Stream" : Name
        : Title;
}

public sealed record AddonSubtitle(
    string Id,
    string Language,
    Uri Url)
{
    public string Label { get; init; } = string.Empty;

    public IReadOnlyList<Uri> Fonts { get; init; } = [];
}
