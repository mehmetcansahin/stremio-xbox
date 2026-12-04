using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Stremio.Networking;

namespace Stremio.Addons;

public static class AddonProtocolParser
{
    public static AddonManifest ParseManifest(string json)
    {
        using StreamingJsonDocument document = Parse(json);
        return ParseManifest(document.RootElement);
    }

    internal static AddonManifest ParseManifest(StreamingJsonElement root)
    {
        string id = RequiredString(root, "id");
        string version = RequiredString(root, "version");
        string name = RequiredString(root, "name");
        string description = String(root, "description");
        Uri? logo = Uri(root, "logo");
        IReadOnlyList<string> types = StringArray(root, "types");
        IReadOnlyList<string> prefixes = StringArray(root, "idPrefixes");

        var resources = new List<AddonResourceDescriptor>();
        if (root.TryGetProperty("resources", out StreamingJsonElement resourceArray) &&
            resourceArray.ValueKind == JsonValueKind.Array)
        {
            foreach (StreamingJsonElement resource in resourceArray.EnumerateArray())
            {
                if (resource.ValueKind == JsonValueKind.String)
                {
                    string? resourceName = resource.GetString();
                    if (!string.IsNullOrWhiteSpace(resourceName))
                        resources.Add(new AddonResourceDescriptor(resourceName, [], []));
                }
                else if (resource.ValueKind == JsonValueKind.Object)
                {
                    string resourceName = String(resource, "name");
                    if (!string.IsNullOrWhiteSpace(resourceName))
                    {
                        resources.Add(new AddonResourceDescriptor(
                            resourceName,
                            StringArray(resource, "types"),
                            StringArray(resource, "idPrefixes")));
                    }
                }
            }
        }

        var catalogs = new List<AddonCatalogDescriptor>();
        if (root.TryGetProperty("catalogs", out StreamingJsonElement catalogArray) &&
            catalogArray.ValueKind == JsonValueKind.Array)
        {
            foreach (StreamingJsonElement catalog in catalogArray.EnumerateArray())
            {
                if (catalog.ValueKind != JsonValueKind.Object)
                    continue;

                string catalogType = String(catalog, "type");
                string catalogId = String(catalog, "id");
                if (string.IsNullOrWhiteSpace(catalogType) || string.IsNullOrWhiteSpace(catalogId))
                    continue;

                var supportedExtras = new UniqueStrings();
                var requiredExtras = new UniqueStrings();
                var genres = new UniqueStrings();
                var declaredExtras = new CatalogExtras();
                if (catalog.TryGetProperty("extra", out StreamingJsonElement extraArray) &&
                    extraArray.ValueKind == JsonValueKind.Array)
                {
                    foreach (StreamingJsonElement extra in extraArray.EnumerateArray())
                    {
                        if (extra.ValueKind != JsonValueKind.Object)
                            continue;

                        string extraName = String(extra, "name");
                        if (string.IsNullOrWhiteSpace(extraName))
                            continue;

                        bool isRequired = Boolean(extra, "isRequired");
                        IReadOnlyList<string> options = StringArray(extra, "options");
                        supportedExtras.Add(extraName);
                        if (isRequired)
                            requiredExtras.Add(extraName);
                        if (string.Equals(extraName, "genre", StringComparison.OrdinalIgnoreCase))
                            genres.AddRange(options);
                        declaredExtras.AddOrMerge(extraName, isRequired, options);
                    }
                }

                IReadOnlyList<string> legacySupported = StringArray(catalog, "extraSupported");
                IReadOnlyList<string> legacyRequired = StringArray(catalog, "extraRequired");
                IReadOnlyList<string> legacyGenres = StringArray(catalog, "genres");
                supportedExtras.AddRange(legacySupported);
                supportedExtras.AddRange(legacyRequired);
                requiredExtras.AddRange(legacyRequired);
                genres.AddRange(legacyGenres);

                for (int extraIndex = 0; extraIndex < legacySupported.Count; extraIndex++)
                {
                    string extraName = legacySupported[extraIndex];
                    declaredExtras.AddOrMerge(
                        extraName,
                        requiredExtras.Contains(extraName),
                        []);
                }

                for (int extraIndex = 0; extraIndex < legacyRequired.Count; extraIndex++)
                {
                    declaredExtras.AddOrMerge(legacyRequired[extraIndex], true, []);
                }

                if (legacyGenres.Count > 0)
                {
                    declaredExtras.AddOrMerge(
                        "genre",
                        requiredExtras.Contains("genre"),
                        legacyGenres);
                }

                catalogs.Add(new AddonCatalogDescriptor(
                    catalogType,
                    catalogId,
                    String(catalog, "name", catalogId),
                    supportedExtras.Items,
                    requiredExtras.Items,
                    genres.Items)
                {
                    Extras = declaredExtras.ToList(),
                });
            }
        }

        StreamingJsonElement behaviorHints;
        bool hasBehaviorHints = root.TryGetProperty(
            "behaviorHints",
            out behaviorHints) && behaviorHints.ValueKind == JsonValueKind.Object;

        return new AddonManifest(
            id,
            version,
            name,
            description,
            logo,
            types,
            prefixes,
            resources,
            catalogs)
        {
            IsConfigurable = hasBehaviorHints && Boolean(behaviorHints, "configurable"),
            IsConfigurationRequired = hasBehaviorHints &&
                Boolean(behaviorHints, "configurationRequired"),
            SourceJson = root.GetRawUtf8().ToArray(),
        };
    }

    public static IReadOnlyList<AddonMetaPreview> ParseCatalog(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
            throw new FormatException("Addon response cannot be empty.");

        try
        {
            byte[] utf8 = Encoding.UTF8.GetBytes(json);
            var reader = new Utf8JsonReader(utf8, isFinalBlock: true, state: default);
            while (reader.Read())
            {
                if (reader.TokenType != JsonTokenType.PropertyName ||
                    !reader.ValueTextEquals("metas"u8))
                {
                    continue;
                }

                if (!reader.Read() || reader.TokenType != JsonTokenType.StartArray)
                    return [];

                var result = new List<AddonMetaPreview>();
                while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                {
                    if (reader.TokenType == JsonTokenType.StartObject)
                        result.Add(ParseCatalogPreview(ref reader));
                    else
                        SkipJsonValue(ref reader);
                }
                return result;
            }

            return [];
        }
        catch (JsonException exception)
        {
            throw new FormatException("Addon response is not valid JSON.", exception);
        }
    }

    private static AddonMetaPreview ParseCatalogPreview(ref Utf8JsonReader reader)
    {
        string id = string.Empty;
        string type = string.Empty;
        string name = string.Empty;
        string poster = string.Empty;
        string background = string.Empty;
        string logo = string.Empty;
        string description = string.Empty;
        string releaseInfo = string.Empty;
        string year = string.Empty;
        string runtime = string.Empty;
        double? rating = null;
        IReadOnlyList<string> genres = [];

        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            if (reader.TokenType != JsonTokenType.PropertyName)
                continue;

            string property = reader.GetString() ?? string.Empty;
            if (!reader.Read())
                throw new JsonException("Catalog meta object ended before its property value.");

            switch (property)
            {
                case "id":
                    id = CatalogScalar(ref reader);
                    break;
                case "type":
                    type = CatalogScalar(ref reader);
                    break;
                case "name":
                    name = CatalogScalar(ref reader);
                    break;
                case "poster":
                    poster = CatalogScalar(ref reader);
                    break;
                case "background":
                    background = CatalogScalar(ref reader);
                    break;
                case "logo":
                    logo = CatalogScalar(ref reader);
                    break;
                case "description":
                    description = CatalogScalar(ref reader);
                    break;
                case "releaseInfo":
                    releaseInfo = CatalogScalar(ref reader);
                    break;
                case "year":
                    year = CatalogScalar(ref reader);
                    break;
                case "runtime":
                    runtime = CatalogScalar(ref reader);
                    break;
                case "imdbRating":
                    rating = CatalogDouble(ref reader) ?? rating;
                    break;
                case "rating" when rating is null:
                    rating = CatalogDouble(ref reader);
                    break;
                case "genres":
                    genres = CatalogStringArray(ref reader);
                    break;
                default:
                    SkipJsonValue(ref reader);
                    break;
            }
        }

        if (string.IsNullOrWhiteSpace(id))
            throw new FormatException("Addon response is missing 'id'.");
        if (string.IsNullOrWhiteSpace(type))
            throw new FormatException("Addon response is missing 'type'.");
        if (string.IsNullOrWhiteSpace(name))
            throw new FormatException("Addon response is missing 'name'.");

        return new AddonMetaPreview(
            id,
            type,
            name,
            CatalogUri(poster),
            CatalogUri(background),
            CatalogUri(logo),
            description,
            string.IsNullOrWhiteSpace(releaseInfo) ? year : releaseInfo,
            runtime,
            rating,
            genres);
    }

    private static string CatalogScalar(ref Utf8JsonReader reader) =>
        reader.TokenType switch
        {
            JsonTokenType.String => reader.GetString() ?? string.Empty,
            JsonTokenType.Number => Encoding.UTF8.GetString(reader.ValueSpan),
            _ => string.Empty,
        };

    private static double? CatalogDouble(ref Utf8JsonReader reader)
    {
        if (reader.TokenType == JsonTokenType.Number && reader.TryGetDouble(out double numeric))
            return numeric;
        if (reader.TokenType == JsonTokenType.String &&
            double.TryParse(
                reader.GetString(),
                NumberStyles.Float,
                CultureInfo.InvariantCulture,
                out double parsed))
        {
            return parsed;
        }
        return null;
    }

    private static IReadOnlyList<string> CatalogStringArray(ref Utf8JsonReader reader)
    {
        if (reader.TokenType == JsonTokenType.String)
        {
            string? value = reader.GetString();
            return string.IsNullOrWhiteSpace(value) ? [] : [value];
        }
        if (reader.TokenType != JsonTokenType.StartArray)
            return [];

        var values = new List<string>();
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            if (reader.TokenType != JsonTokenType.String)
            {
                SkipJsonValue(ref reader);
                continue;
            }
            string? value = reader.GetString();
            if (!string.IsNullOrWhiteSpace(value))
                values.Add(value);
        }
        return values;
    }

    private static Uri? CatalogUri(string value) =>
        System.Uri.TryCreate(value, UriKind.Absolute, out Uri? parsed)
            ? parsed
            : null;

    private static void SkipJsonValue(ref Utf8JsonReader reader)
    {
        if (reader.TokenType is not JsonTokenType.StartArray and not JsonTokenType.StartObject)
            return;

        int depth = reader.CurrentDepth;
        while (reader.Read())
        {
            if ((reader.TokenType == JsonTokenType.EndArray ||
                 reader.TokenType == JsonTokenType.EndObject) &&
                reader.CurrentDepth == depth)
            {
                return;
            }
        }
    }

    public static IReadOnlyList<AddonDescriptor> ParseAddonCatalog(string json)
    {
        using StreamingJsonDocument document = Parse(json);
        if (!document.RootElement.TryGetProperty("addons", out StreamingJsonElement addons) ||
            addons.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var result = new List<AddonDescriptor>();
        foreach (StreamingJsonElement addon in addons.EnumerateArray())
        {
            if (addon.ValueKind != JsonValueKind.Object ||
                !addon.TryGetProperty("manifest", out StreamingJsonElement manifestElement) ||
                manifestElement.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            Uri transportUri;
            try
            {
                // Same policy as manual and account installs: HTTPS, or HTTP on
                // loopback. Its configure link is launched as an external URI.
                transportUri = AddonRequestBuilder.NormalizeManifestUri(
                    String(addon, "transportUrl"));
            }
            catch (Exception exception) when (
                exception is ArgumentException or FormatException)
            {
                continue;
            }

            StreamingJsonElement flags;
            bool hasFlags = addon.TryGetProperty("flags", out flags) &&
                flags.ValueKind == JsonValueKind.Object;
            try
            {
                result.Add(new AddonDescriptor(
                    ParseManifest(manifestElement),
                    transportUri,
                    IsOfficial: hasFlags && Boolean(flags, "official"),
                    IsProtected: hasFlags && Boolean(flags, "protected")));
            }
            catch (FormatException)
            {
                // A malformed catalog entry must not hide the remaining addons.
            }
        }

        return result;
    }

    public static AddonMetaDetails ParseMeta(string json)
    {
        using StreamingJsonDocument document = Parse(json);
        if (!document.RootElement.TryGetProperty("meta", out StreamingJsonElement meta) ||
            meta.ValueKind != JsonValueKind.Object)
        {
            throw new FormatException("Addon meta response does not contain a meta object.");
        }

        var videos = new List<AddonVideo>();
        if (meta.TryGetProperty("videos", out StreamingJsonElement videoArray) &&
            videoArray.ValueKind == JsonValueKind.Array)
        {
            foreach (StreamingJsonElement video in videoArray.EnumerateArray())
            {
                if (video.ValueKind != JsonValueKind.Object)
                    continue;

                videos.Add(new AddonVideo(
                    String(video, "id"),
                    String(video, "title", String(video, "name")),
                    Integer(video, "season"),
                    Integer(video, "episode"),
                    DateTime(video, "released"),
                    HttpUri(video, "thumbnail")));
            }
        }

        IReadOnlyList<string> directors = StringArray(meta, "director");
        if (directors.Count == 0)
            directors = StringArray(meta, "directors");

        StreamingJsonElement behaviorHints;
        bool hasBehaviorHints = meta.TryGetProperty(
            "behaviorHints",
            out behaviorHints) && behaviorHints.ValueKind == JsonValueKind.Object;

        return new AddonMetaDetails(
            ParsePreview(meta),
            StringArray(meta, "cast"),
            directors,
            videos)
        {
            Trailers = ParseTrailers(meta),
            IsLive = hasBehaviorHints && Boolean(behaviorHints, "isLive"),
        };
    }

    private static IReadOnlyList<AddonTrailer> ParseTrailers(StreamingJsonElement meta)
    {
        var result = new List<AddonTrailer>();
        var sources = new HashSet<string>(StringComparer.Ordinal);
        if (meta.TryGetProperty("trailers", out StreamingJsonElement trailers) &&
            trailers.ValueKind == JsonValueKind.Array)
        {
            foreach (StreamingJsonElement trailer in trailers.EnumerateArray())
            {
                if (trailer.ValueKind != JsonValueKind.Object)
                    continue;
                string source = String(trailer, "source").Trim();
                if (source.Length == 0 || !sources.Add(source))
                    continue;
                result.Add(new AddonTrailer(
                    source,
                    String(trailer, "type", "Trailer")));
            }
        }

        if (meta.TryGetProperty("trailerStreams", out StreamingJsonElement streams) &&
            streams.ValueKind == JsonValueKind.Array)
        {
            foreach (StreamingJsonElement stream in streams.EnumerateArray())
            {
                if (stream.ValueKind != JsonValueKind.Object)
                    continue;
                string source = String(stream, "ytId").Trim();
                if (source.Length == 0 || !sources.Add(source))
                    continue;
                result.Add(new AddonTrailer(
                    source,
                    String(stream, "title", "Trailer")));
            }
        }

        return result;
    }

    public static IReadOnlyList<AddonStream> ParseStreams(string json)
    {
        using StreamingJsonDocument document = Parse(json);
        if (!document.RootElement.TryGetProperty("streams", out StreamingJsonElement streams) ||
            streams.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var result = new List<AddonStream>();
        foreach (StreamingJsonElement stream in streams.EnumerateArray())
        {
            if (stream.ValueKind != JsonValueKind.Object)
                continue;

            result.Add(ParseStream(stream));
        }

        return result;
    }

    /// <summary>
    /// One stream object, read by the rules of a stream response; null when
    /// the JSON is not an object.
    /// </summary>
    public static AddonStream? ParseStream(string json)
    {
        using StreamingJsonDocument document = Parse(json);
        return document.RootElement.ValueKind == JsonValueKind.Object
            ? ParseStream(document.RootElement)
            : null;
    }

    private static AddonStream ParseStream(StreamingJsonElement stream)
    {
        StreamingJsonElement behaviorHints;
        bool hasBehaviorHints =
            stream.TryGetProperty("behaviorHints", out behaviorHints) &&
            behaviorHints.ValueKind == JsonValueKind.Object;
        string description = String(stream, "description");
        if (string.IsNullOrWhiteSpace(description))
            description = String(stream, "title");
        return new AddonStream(
            String(stream, "name"),
            description,
            HttpUri(stream, "url"),
            String(stream, "infoHash"),
            Integer(stream, "fileIdx"),
            StringArray(stream, "sources"),
            hasBehaviorHints ? String(behaviorHints, "filename") : string.Empty,
            hasBehaviorHints ? Long(behaviorHints, "videoSize") : null,
            hasBehaviorHints && Boolean(behaviorHints, "notWebReady"))
        {
            BingeGroup = hasBehaviorHints
                ? String(behaviorHints, "bingeGroup")
                : string.Empty,
            Description = description,
            VideoHash = hasBehaviorHints
                ? String(behaviorHints, "videoHash")
                : string.Empty,
            ThumbnailUri = HttpUri(stream, "thumbnail"),
            Subtitles = ParseStreamSubtitles(stream),
        };
    }

    public static IReadOnlyList<AddonSubtitle> ParseSubtitles(string json)
    {
        using StreamingJsonDocument document = Parse(json);
        if (!document.RootElement.TryGetProperty("subtitles", out StreamingJsonElement subtitles) ||
            subtitles.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var result = new List<AddonSubtitle>();
        foreach (StreamingJsonElement subtitle in subtitles.EnumerateArray())
        {
            AddonSubtitle? parsed = ParseSubtitle(subtitle);
            if (parsed is not null)
                result.Add(parsed);
        }

        return result;
    }

    private static IReadOnlyList<AddonSubtitle> ParseStreamSubtitles(
        StreamingJsonElement stream)
    {
        if (!stream.TryGetProperty("subtitles", out StreamingJsonElement subtitles) ||
            subtitles.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var result = new List<AddonSubtitle>();
        foreach (StreamingJsonElement subtitle in subtitles.EnumerateArray())
        {
            AddonSubtitle? parsed = ParseSubtitle(subtitle);
            if (parsed is not null)
                result.Add(parsed);
        }

        return result;
    }

    private static AddonSubtitle? ParseSubtitle(StreamingJsonElement subtitle)
    {
        if (subtitle.ValueKind != JsonValueKind.Object)
            return null;

        Uri? url = Uri(subtitle, "url");
        if (url is null)
            return null;

        return new AddonSubtitle(
            String(subtitle, "id"),
            String(subtitle, "lang"),
            url)
        {
            Label = String(subtitle, "label"),
            Fonts = UriArray(subtitle, "fonts"),
        };
    }

    private static AddonMetaPreview ParsePreview(StreamingJsonElement meta)
    {
        string id = RequiredString(meta, "id");
        string type = RequiredString(meta, "type");
        string name = RequiredString(meta, "name");
        double? rating = Double(meta, "imdbRating") ?? Double(meta, "rating");
        return new AddonMetaPreview(
            id,
            type,
            name,
            Uri(meta, "poster"),
            Uri(meta, "background"),
            Uri(meta, "logo"),
            String(meta, "description"),
            String(meta, "releaseInfo", String(meta, "year")),
            String(meta, "runtime"),
            rating,
            StringArray(meta, "genres"));
    }

    private static StreamingJsonDocument Parse(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
            throw new FormatException("Addon response cannot be empty.");

        try
        {
            return StreamingJsonDocument.Parse(json);
        }
        catch (JsonException exception)
        {
            throw new FormatException("Addon response is not valid JSON.", exception);
        }
    }

    private static string RequiredString(StreamingJsonElement element, string propertyName)
    {
        string value = String(element, propertyName);
        if (string.IsNullOrWhiteSpace(value))
            throw new FormatException($"Addon response is missing '{propertyName}'.");
        return value;
    }

    private static string String(
        StreamingJsonElement element,
        string propertyName,
        string fallback = "")
    {
        if (!element.TryGetProperty(propertyName, out StreamingJsonElement property))
            return fallback;

        return property.ValueKind switch
        {
            JsonValueKind.String => property.GetString() ?? fallback,
            JsonValueKind.Number => property.GetRawText(),
            _ => fallback,
        };
    }

    private static bool Boolean(StreamingJsonElement element, string propertyName)
    {
        return element.TryGetProperty(propertyName, out StreamingJsonElement property) &&
            property.ValueKind == JsonValueKind.True;
    }

    private static int? Integer(StreamingJsonElement element, string propertyName)
    {
        if (!element.TryGetProperty(propertyName, out StreamingJsonElement property))
            return null;
        if (property.ValueKind == JsonValueKind.Number && property.TryGetInt32(out int value))
            return value;
        if (property.ValueKind == JsonValueKind.String &&
            int.TryParse(property.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out value))
        {
            return value;
        }

        return null;
    }

    private static long? Long(StreamingJsonElement element, string propertyName)
    {
        if (!element.TryGetProperty(propertyName, out StreamingJsonElement property))
            return null;
        if (property.ValueKind == JsonValueKind.Number && property.TryGetInt64(out long value))
            return value;
        if (property.ValueKind == JsonValueKind.String &&
            long.TryParse(property.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out value))
        {
            return value;
        }

        return null;
    }

    private static double? Double(StreamingJsonElement element, string propertyName)
    {
        if (!element.TryGetProperty(propertyName, out StreamingJsonElement property))
            return null;
        if (property.ValueKind == JsonValueKind.Number && property.TryGetDouble(out double value))
            return value;
        if (property.ValueKind == JsonValueKind.String &&
            double.TryParse(property.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out value))
        {
            return value;
        }

        return null;
    }

    private static DateTimeOffset? DateTime(StreamingJsonElement element, string propertyName)
    {
        string value = String(element, propertyName);
        return DateTimeOffset.TryParse(
            value,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal,
            out DateTimeOffset parsed)
            ? parsed
            : null;
    }

    private static Uri? Uri(StreamingJsonElement element, string propertyName)
    {
        string value = String(element, propertyName);
        return System.Uri.TryCreate(value, UriKind.Absolute, out Uri? parsed)
            ? parsed
            : null;
    }

    // Stream responses are untrusted addon data that reaches MediaSource and
    // image loaders directly; only network schemes are playable or displayable.
    private static Uri? HttpUri(StreamingJsonElement element, string propertyName) =>
        Uri(element, propertyName) is Uri parsed &&
        (parsed.Scheme == System.Uri.UriSchemeHttps || parsed.Scheme == System.Uri.UriSchemeHttp)
            ? parsed
            : null;

    private static IReadOnlyList<string> StringArray(StreamingJsonElement element, string propertyName)
    {
        if (!element.TryGetProperty(propertyName, out StreamingJsonElement property))
            return [];

        if (property.ValueKind == JsonValueKind.String)
        {
            string? single = property.GetString();
            return string.IsNullOrWhiteSpace(single) ? [] : [single];
        }

        if (property.ValueKind != JsonValueKind.Array)
            return [];

        var values = new List<string>();
        foreach (StreamingJsonElement item in property.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String)
                continue;
            string? value = item.GetString();
            if (!string.IsNullOrWhiteSpace(value))
                values.Add(value);
        }

        return values;
    }

    private static IReadOnlyList<Uri> UriArray(
        StreamingJsonElement element,
        string propertyName)
    {
        IReadOnlyList<string> values = StringArray(element, propertyName);
        if (values.Count == 0)
            return [];

        var result = new List<Uri>();
        for (int index = 0; index < values.Count; index++)
        {
            if (System.Uri.TryCreate(values[index], UriKind.Absolute, out Uri? uri))
                result.Add(uri);
        }

        return result;
    }

    // Case-insensitive set that keeps first-seen order.
    private sealed class UniqueStrings
    {
        private readonly HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);

        public List<string> Items { get; } = [];

        public bool Contains(string value) => seen.Contains(value);

        public void Add(string value)
        {
            if (seen.Add(value))
                Items.Add(value);
        }

        public void AddRange(IReadOnlyList<string> values)
        {
            for (int index = 0; index < values.Count; index++)
                Add(values[index]);
        }
    }

    // Catalog extras by case-insensitive key in first-seen order. A key
    // declared again ORs its required flag and adds its new options.
    private sealed class CatalogExtras
    {
        private readonly Dictionary<string, int> indexes = new(StringComparer.OrdinalIgnoreCase);
        private readonly List<(string Key, bool IsRequired, UniqueStrings Options)> extras = [];

        public void AddOrMerge(string key, bool isRequired, IReadOnlyList<string> options)
        {
            if (string.IsNullOrWhiteSpace(key))
                return;

            if (indexes.TryGetValue(key, out int index))
            {
                (string existingKey, bool wasRequired, UniqueStrings existingOptions) = extras[index];
                existingOptions.AddRange(options);
                extras[index] = (existingKey, wasRequired || isRequired, existingOptions);
                return;
            }

            var newOptions = new UniqueStrings();
            newOptions.AddRange(options);
            indexes.Add(key, extras.Count);
            extras.Add((key, isRequired, newOptions));
        }

        public List<AddonCatalogExtra> ToList()
        {
            var result = new List<AddonCatalogExtra>(extras.Count);
            foreach ((string key, bool isRequired, UniqueStrings options) in extras)
                result.Add(new AddonCatalogExtra(key, isRequired, options.Items));
            return result;
        }
    }
}
