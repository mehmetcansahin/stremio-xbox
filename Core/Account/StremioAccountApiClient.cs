using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Stremio.Addons;
using Stremio.Networking;

namespace Stremio.Account;

public sealed class StremioAccountApiClient : IStremioAccountApiClient
{
    private readonly IStremioHttpTransport transport;

    public StremioAccountApiClient(IStremioHttpTransport transport)
    {
        this.transport = transport ?? throw new ArgumentNullException(nameof(transport));
    }

    public static Uri ApiBaseUri { get; } = new("https://api.strem.io/api/");

    public static Uri LinkApiBaseUri { get; } = new("https://link.stremio.com/api/v2/");

    public Task<StremioAccountSession> LoginAsync(
        string email,
        string password,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(email);
        ArgumentException.ThrowIfNullOrWhiteSpace(password);
        return AuthenticateAsync(
            "login",
            writer =>
            {
                // stremio-core serializes the outer API request and nested AuthRequest
                // as two consecutive `type` properties. Preserve that wire contract.
                writer.WriteString("type", "Auth");
                writer.WriteString("type", "Login");
                writer.WriteString("email", email.Trim());
                writer.WriteString("password", password);
                writer.WriteBoolean("facebook", false);
            },
            cancellationToken);
    }

    public Task<StremioAccountSession> RegisterAsync(
        string email,
        string password,
        bool marketingConsent,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(email);
        ArgumentException.ThrowIfNullOrWhiteSpace(password);
        return AuthenticateAsync(
            "register",
            writer =>
            {
                writer.WriteString("type", "Auth");
                writer.WriteString("type", "Register");
                writer.WriteString("email", email.Trim());
                writer.WriteString("password", password);
                writer.WritePropertyName("gdpr_consent");
                writer.WriteStartObject();
                writer.WriteBoolean("tos", true);
                writer.WriteBoolean("privacy", true);
                writer.WriteBoolean("marketing", marketingConsent);
                writer.WriteString("from", "xbox");
                writer.WriteEndObject();
            },
            cancellationToken);
    }

    public async Task LogoutAsync(
        string authKey,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(authKey);
        using StreamingJsonDocument document = await PostApiAsync(
            "logout",
            writer =>
            {
                writer.WriteString("type", "Logout");
                writer.WriteString("authKey", authKey);
            },
            cancellationToken);
        _ = UnwrapApiResult(document.RootElement);
    }

    public async Task<StremioLinkCode> CreateLinkCodeAsync(
        CancellationToken cancellationToken)
    {
        using StreamingJsonDocument document = await GetJsonAsync(
            new Uri(LinkApiBaseUri, "create"),
            cancellationToken);
        StreamingJsonElement root = UnwrapResult(document.RootElement);
        return new StremioLinkCode(
            RequiredString(root, "code"),
            RequiredAbsoluteUri(root, "link"),
            RequiredAbsoluteUri(root, "qrcode"));
    }

    public async Task<string?> TryReadLinkAuthKeyAsync(
        string code,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(code);
        Uri uri = new(
            LinkApiBaseUri,
            "read?code=" + Uri.EscapeDataString(code.Trim()));
        StremioHttpResponse response = await transport.SendAsync(
            StremioHttpMethod.Get,
            uri,
            jsonContent: null,
            cancellationToken);
        if (response.StatusCode is 404 or 204)
            return null;

        response.EnsureSuccessStatusCode();
        using StreamingJsonDocument document = Parse(response.Content);
        StreamingJsonElement root = UnwrapResult(document.RootElement);
        string authKey = OptionalString(root, "authKey");
        return string.IsNullOrWhiteSpace(authKey) ? null : authKey;
    }

    public async Task<StremioAccountUser> GetUserAsync(
        string authKey,
        CancellationToken cancellationToken)
    {
        using StreamingJsonDocument document = await PostApiAsync(
            "getUser",
            writer => writer.WriteString("authKey", authKey),
            cancellationToken);
        StreamingJsonElement user = UnwrapApiResult(document.RootElement);
        return ParseUser(user);
    }

    private async Task<StremioAccountSession> AuthenticateAsync(
        string endpoint,
        Action<Utf8JsonWriter> writeProperties,
        CancellationToken cancellationToken)
    {
        using StreamingJsonDocument document = await PostApiAsync(
            endpoint,
            writeProperties,
            cancellationToken);
        StreamingJsonElement result = UnwrapApiResult(document.RootElement);
        string authKey = RequiredString(result, "authKey");
        if (!result.TryGetProperty("user", out StreamingJsonElement user) ||
            user.ValueKind != JsonValueKind.Object)
        {
            throw new FormatException("The Stremio authentication response has no user.");
        }
        return new StremioAccountSession(authKey, ParseUser(user));
    }

    private static StremioAccountUser ParseUser(StreamingJsonElement user)
    {
        string email = OptionalString(user, "email");
        string displayName = OptionalString(user, "name");
        if (string.IsNullOrWhiteSpace(displayName))
            displayName = email;
        if (string.IsNullOrWhiteSpace(displayName))
            displayName = "Stremio account";

        return new StremioAccountUser(
            OptionalString(user, "_id"),
            email,
            displayName,
            OptionalAbsoluteUri(user, "avatar"),
            ParseTraktInfo(user));
    }

    public async Task LogoutTraktAsync(
        string authKey,
        CancellationToken cancellationToken)
    {
        using StreamingJsonDocument userDocument = await PostApiAsync(
            "getUser",
            writer => writer.WriteString("authKey", authKey),
            cancellationToken);
        StreamingJsonElement user = UnwrapApiResult(userDocument.RootElement);
        using StreamingJsonDocument saveDocument = await PostApiAsync(
            "saveUser",
            writer =>
            {
                writer.WriteString("authKey", authKey);
                foreach (StreamingJsonProperty property in user.EnumerateObject())
                {
                    if (!string.Equals(property.Name, "trakt", StringComparison.Ordinal) &&
                        !string.Equals(property.Name, "authKey", StringComparison.Ordinal))
                    {
                        property.WriteTo(writer);
                    }
                }
                writer.WriteNull("trakt");
            },
            cancellationToken);
        _ = UnwrapApiResult(saveDocument.RootElement);
    }

    public async Task<Uri> ExportDataAsync(
        string authKey,
        CancellationToken cancellationToken)
    {
        using StreamingJsonDocument document = await PostApiAsync(
            "dataExport",
            writer => writer.WriteString("authKey", authKey),
            cancellationToken);
        StreamingJsonElement result = UnwrapApiResult(document.RootElement);
        string exportId = RequiredString(result, "exportId");
        return new Uri(
            "https://api.strem.io/data-export/" +
            Uri.EscapeDataString(exportId) +
            "/export.json",
            UriKind.Absolute);
    }

    public async Task<StremioAddonCollection> GetAddonCollectionAsync(
        string authKey,
        CancellationToken cancellationToken)
    {
        using StreamingJsonDocument document = await PostApiAsync(
            "addonCollectionGet",
            writer =>
            {
                writer.WriteString("authKey", authKey);
                writer.WriteBoolean("update", true);
            },
            cancellationToken);
        StreamingJsonElement result = UnwrapApiResult(document.RootElement);
        var addons = new List<AddonDescriptor>();
        if (result.TryGetProperty("addons", out StreamingJsonElement array) &&
            array.ValueKind == JsonValueKind.Array)
        {
            foreach (StreamingJsonElement descriptor in array.EnumerateArray())
            {
                if (descriptor.ValueKind != JsonValueKind.Object ||
                    !descriptor.TryGetProperty("manifest", out StreamingJsonElement manifestElement))
                {
                    continue;
                }

                string transport = OptionalString(descriptor, "transportUrl");
                if (string.IsNullOrWhiteSpace(transport))
                    continue;

                try
                {
                    Uri manifestUri = AddonRequestBuilder.NormalizeManifestUri(transport);
                    AddonManifest manifest = AddonProtocolParser.ParseManifest(manifestElement);
                    bool official = false;
                    bool isProtected = false;
                    if (descriptor.TryGetProperty("flags", out StreamingJsonElement flags) &&
                        flags.ValueKind == JsonValueKind.Object)
                    {
                        official = OptionalBoolean(flags, "official");
                        isProtected = OptionalBoolean(flags, "protected");
                    }
                    addons.Add(new AddonDescriptor(
                        manifest,
                        manifestUri,
                        official,
                        isProtected));
                }
                catch (Exception exception) when (
                    exception is FormatException or InvalidOperationException or UriFormatException)
                {
                    // The official core skips malformed descriptors and keeps the valid collection.
                }
            }
        }

        DateTimeOffset? lastModified = null;
        string modified = OptionalString(result, "lastModified");
        if (DateTimeOffset.TryParse(
            modified,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal,
            out DateTimeOffset parsed))
        {
            lastModified = parsed;
        }
        return new StremioAddonCollection(addons, lastModified);
    }

    public async Task SetAddonCollectionAsync(
        string authKey,
        IReadOnlyList<AddonDescriptor> addons,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(addons);
        using StreamingJsonDocument document = await PostApiAsync(
            "addonCollectionSet",
            writer =>
            {
                writer.WriteString("authKey", authKey);
                writer.WritePropertyName("addons");
                writer.WriteStartArray();
                for (int index = 0; index < addons.Count; index++)
                    WriteAddonDescriptor(writer, addons[index]);
                writer.WriteEndArray();
            },
            cancellationToken);
        StreamingJsonElement result = UnwrapApiResult(document.RootElement);
        if (result.ValueKind == JsonValueKind.Object &&
            result.TryGetProperty("success", out StreamingJsonElement success) &&
            success.ValueKind == JsonValueKind.False)
        {
            throw new StremioApiException("Stremio did not accept the addon collection.");
        }
    }

    public async Task<IReadOnlyList<StremioLibraryItem>> GetLibraryAsync(
        string authKey,
        CancellationToken cancellationToken)
    {
        using StreamingJsonDocument document = await PostApiAsync(
            "datastoreGet",
            writer =>
            {
                writer.WriteString("authKey", authKey);
                writer.WriteString("collection", "libraryItem");
                writer.WritePropertyName("ids");
                writer.WriteStartArray();
                writer.WriteEndArray();
                writer.WriteBoolean("all", true);
            },
            cancellationToken);
        StreamingJsonElement result = UnwrapApiResult(document.RootElement);
        if (result.ValueKind != JsonValueKind.Array)
            throw new FormatException("The Stremio library response must be an array.");

        var items = new List<StremioLibraryItem>();
        foreach (StreamingJsonElement element in result.EnumerateArray())
        {
            try
            {
                items.Add(ParseLibraryItem(element));
            }
            catch (FormatException)
            {
                // Match stremio-core's VecSkipError behavior for malformed records.
            }
        }
        return items;
    }

    public async Task PutLibraryAsync(
        string authKey,
        IReadOnlyList<StremioLibraryItem> changes,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(changes);
        if (changes.Count == 0)
            return;

        using StreamingJsonDocument document = await PostApiAsync(
            "datastorePut",
            writer =>
            {
                writer.WriteString("authKey", authKey);
                writer.WriteString("collection", "libraryItem");
                writer.WritePropertyName("changes");
                writer.WriteStartArray();
                foreach (StremioLibraryItem item in changes)
                    WriteLibraryItem(writer, item);
                writer.WriteEndArray();
            },
            cancellationToken);
        StreamingJsonElement result = UnwrapApiResult(document.RootElement);
        if (result.ValueKind == JsonValueKind.Object &&
            result.TryGetProperty("success", out StreamingJsonElement success) &&
            success.ValueKind == JsonValueKind.False)
        {
            throw new StremioApiException("Stremio did not accept the library changes.");
        }
    }

    private async Task<StreamingJsonDocument> GetJsonAsync(
        Uri uri,
        CancellationToken cancellationToken)
    {
        StremioHttpResponse response = await transport.SendAsync(
            StremioHttpMethod.Get,
            uri,
            jsonContent: null,
            cancellationToken);
        response.EnsureSuccessStatusCode();
        return Parse(response.Content);
    }

    private async Task<StreamingJsonDocument> PostApiAsync(
        string method,
        Action<Utf8JsonWriter> writeProperties,
        CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writeProperties(writer);
            writer.WriteEndObject();
        }
        string json = Encoding.UTF8.GetString(buffer.ToArray());
        StremioHttpResponse response = await transport.SendAsync(
            StremioHttpMethod.Post,
            new Uri(ApiBaseUri, method),
            json,
            cancellationToken);
        response.EnsureSuccessStatusCode();
        return Parse(response.Content);
    }

    private static StreamingJsonDocument Parse(string json)
    {
        try
        {
            return StreamingJsonDocument.Parse(json);
        }
        catch (JsonException exception)
        {
            throw new FormatException("The Stremio API returned invalid JSON.", exception);
        }
    }

    private static StreamingJsonElement UnwrapResult(StreamingJsonElement root)
    {
        return root.ValueKind == JsonValueKind.Object &&
            root.TryGetProperty("result", out StreamingJsonElement result)
                ? result
                : root;
    }

    private static StreamingJsonElement UnwrapApiResult(StreamingJsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
            throw new FormatException("The Stremio API response must be an object.");
        if (root.TryGetProperty("error", out StreamingJsonElement error) &&
            error.ValueKind == JsonValueKind.Object)
        {
            string message = OptionalString(error, "message");
            long? code = error.TryGetProperty("code", out StreamingJsonElement codeElement) &&
                codeElement.TryGetInt64(out long parsedCode)
                    ? parsedCode
                    : null;
            throw new StremioApiException(
                string.IsNullOrWhiteSpace(message) ? "The Stremio API rejected the request." : message,
                code);
        }
        if (!root.TryGetProperty("result", out StreamingJsonElement result))
            throw new FormatException("The Stremio API response has no result.");
        return result;
    }

    private static string RequiredString(StreamingJsonElement element, string property)
    {
        string value = OptionalString(element, property);
        return string.IsNullOrWhiteSpace(value)
            ? throw new FormatException($"The Stremio API response is missing '{property}'.")
            : value;
    }

    private static string OptionalString(StreamingJsonElement element, string property)
    {
        return element.ValueKind == JsonValueKind.Object &&
            element.TryGetProperty(property, out StreamingJsonElement value) &&
            value.ValueKind == JsonValueKind.String
                ? value.GetString() ?? ""
                : "";
    }

    private static Uri RequiredAbsoluteUri(StreamingJsonElement element, string property)
    {
        string value = RequiredString(element, property);
        return Uri.TryCreate(value, UriKind.Absolute, out Uri? uri)
            ? uri
            : throw new FormatException($"The Stremio API response contains an invalid '{property}' URL.");
    }

    private static Uri? OptionalAbsoluteUri(StreamingJsonElement element, string property)
    {
        string value = OptionalString(element, property);
        return Uri.TryCreate(value, UriKind.Absolute, out Uri? uri) ? uri : null;
    }

    private static StremioTraktInfo? ParseTraktInfo(StreamingJsonElement user)
    {
        if (!user.TryGetProperty("trakt", out StreamingJsonElement trakt) ||
            trakt.ValueKind != JsonValueKind.Object ||
            !trakt.TryGetProperty("created_at", out StreamingJsonElement createdAtElement) ||
            !createdAtElement.TryGetInt64(out long createdAt) ||
            !trakt.TryGetProperty("expires_in", out StreamingJsonElement expiresInElement) ||
            !expiresInElement.TryGetInt64(out long expiresIn) ||
            expiresIn <= 0)
        {
            return null;
        }

        try
        {
            return new StremioTraktInfo(
                DateTimeOffset.FromUnixTimeSeconds(createdAt),
                TimeSpan.FromSeconds(expiresIn));
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }
        catch (OverflowException)
        {
            return null;
        }
    }

    private static bool OptionalBoolean(StreamingJsonElement element, string property)
    {
        return element.TryGetProperty(property, out StreamingJsonElement value) &&
            value.ValueKind is JsonValueKind.True;
    }

    private static StremioLibraryItem ParseLibraryItem(StreamingJsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object)
            throw new FormatException("A Stremio library item must be an object.");
        string id = RequiredString(element, "_id");
        string type = RequiredString(element, "type");
        string name = OptionalString(element, "name");
        if (string.IsNullOrWhiteSpace(name))
            name = id;
        DateTimeOffset modifiedAt = OptionalDateTime(element, "_mtime")
            ?? throw new FormatException("A Stremio library item has no modification time.");
        StreamingJsonElement state = element.TryGetProperty("state", out StreamingJsonElement stateElement) &&
            stateElement.ValueKind == JsonValueKind.Object
                ? stateElement
                : StreamingJsonElement.EmptyObject;
        string behaviorHints = element.TryGetProperty(
                "behaviorHints",
                out StreamingJsonElement behaviorElement) &&
            behaviorElement.ValueKind == JsonValueKind.Object
                ? behaviorElement.GetRawText()
                : "{}";
        return new StremioLibraryItem(
            id,
            name,
            type,
            OptionalAbsoluteUri(element, "poster"),
            OptionalString(element, "posterShape") is { Length: > 0 } shape
                ? shape
                : "poster",
            OptionalBoolean(element, "removed"),
            OptionalBoolean(element, "temp"),
            OptionalDateTime(element, "_ctime"),
            modifiedAt,
            new StremioLibraryItemState(
                OptionalDateTime(state, "lastWatched"),
                OptionalNonNegativeLong(state, "timeWatched"),
                OptionalNonNegativeLong(state, "timeOffset"),
                OptionalNonNegativeLong(state, "overallTimeWatched"),
                OptionalNonNegativeInteger(state, "timesWatched"),
                OptionalNonNegativeInteger(state, "flaggedWatched"),
                OptionalNonNegativeLong(state, "duration"),
                OptionalString(state, "video_id"),
                OptionalString(state, "watched"),
                OptionalBoolean(state, "noNotif")),
            behaviorHints);
    }

    private static DateTimeOffset? OptionalDateTime(
        StreamingJsonElement element,
        string property)
    {
        if (element.ValueKind != JsonValueKind.Object ||
            !element.TryGetProperty(property, out StreamingJsonElement value) ||
            value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return null;
        }
        if (value.ValueKind == JsonValueKind.String &&
            DateTimeOffset.TryParse(
                value.GetString(),
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out DateTimeOffset parsed))
        {
            return parsed;
        }
        if (value.ValueKind == JsonValueKind.Number &&
            value.TryGetInt64(out long milliseconds))
        {
            try
            {
                return DateTimeOffset.FromUnixTimeMilliseconds(milliseconds);
            }
            catch (ArgumentOutOfRangeException)
            {
            }
        }
        return null;
    }

    private static long OptionalNonNegativeLong(
        StreamingJsonElement element,
        string property)
    {
        return element.ValueKind == JsonValueKind.Object &&
            element.TryGetProperty(property, out StreamingJsonElement value) &&
            value.TryGetInt64(out long parsed)
                ? Math.Max(0, parsed)
                : 0;
    }

    private static int OptionalNonNegativeInteger(
        StreamingJsonElement element,
        string property)
    {
        long parsed = OptionalNonNegativeLong(element, property);
        return (int)Math.Min(parsed, int.MaxValue);
    }

    private static void WriteLibraryItem(
        Utf8JsonWriter writer,
        StremioLibraryItem item)
    {
        writer.WriteStartObject();
        writer.WriteString("_id", item.Id);
        writer.WriteString("name", item.Name);
        writer.WriteString("type", item.Type);
        if (item.PosterUri is null)
            writer.WriteNull("poster");
        else
            writer.WriteString("poster", item.PosterUri.AbsoluteUri);
        writer.WriteString("posterShape", item.PosterShape);
        writer.WriteBoolean("removed", item.Removed);
        writer.WriteBoolean("temp", item.Temporary);
        if (item.CreatedAt is DateTimeOffset createdAt)
            writer.WriteString("_ctime", FormatDate(createdAt));
        else
            writer.WriteNull("_ctime");
        writer.WriteString("_mtime", FormatDate(item.ModifiedAt));
        writer.WritePropertyName("state");
        WriteLibraryItemState(writer, item.State);
        writer.WritePropertyName("behaviorHints");
        WriteRawObject(writer, item.BehaviorHintsJson);
        writer.WriteEndObject();
    }

    private static void WriteLibraryItemState(
        Utf8JsonWriter writer,
        StremioLibraryItemState state)
    {
        writer.WriteStartObject();
        if (state.LastWatched is DateTimeOffset lastWatched)
            writer.WriteString("lastWatched", FormatDate(lastWatched));
        else
            writer.WriteNull("lastWatched");
        writer.WriteNumber("timeWatched", Math.Max(0, state.TimeWatched));
        writer.WriteNumber("timeOffset", Math.Max(0, state.TimeOffset));
        writer.WriteNumber("overallTimeWatched", Math.Max(0, state.OverallTimeWatched));
        writer.WriteNumber("timesWatched", Math.Max(0, state.TimesWatched));
        writer.WriteNumber("flaggedWatched", Math.Max(0, state.FlaggedWatched));
        writer.WriteNumber("duration", Math.Max(0, state.Duration));
        if (string.IsNullOrWhiteSpace(state.VideoId))
            writer.WriteNull("video_id");
        else
            writer.WriteString("video_id", state.VideoId);
        if (string.IsNullOrWhiteSpace(state.Watched))
            writer.WriteNull("watched");
        else
            writer.WriteString("watched", state.Watched);
        writer.WriteBoolean("noNotif", state.NoNotifications);
        writer.WriteEndObject();
    }

    private static string FormatDate(DateTimeOffset value) =>
        value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

    private static void WriteRawObject(Utf8JsonWriter writer, string json)
    {
        try
        {
            using StreamingJsonDocument document = StreamingJsonDocument.Parse(json);
            if (document.RootElement.ValueKind == JsonValueKind.Object)
            {
                document.RootElement.WriteTo(writer);
                return;
            }
        }
        catch (JsonException)
        {
        }
        writer.WriteStartObject();
        writer.WriteEndObject();
    }

    private static void WriteAddonDescriptor(
        Utf8JsonWriter writer,
        AddonDescriptor descriptor)
    {
        writer.WriteStartObject();
        writer.WriteString("transportUrl", descriptor.TransportUrl.AbsoluteUri);
        writer.WritePropertyName("manifest");
        WriteManifest(writer, descriptor.Manifest);
        writer.WritePropertyName("flags");
        writer.WriteStartObject();
        writer.WriteBoolean("official", descriptor.IsOfficial);
        writer.WriteBoolean("protected", descriptor.IsProtected);
        writer.WriteEndObject();
        writer.WriteEndObject();
    }

    private static void WriteManifest(Utf8JsonWriter writer, AddonManifest manifest)
    {
        // A manifest that came from JSON goes back as it came: core reads
        // fields this client does not model (behaviorHints, short resources,
        // background, legacy extraSupported) and so does every other client.
        if (!manifest.SourceJson.IsEmpty)
        {
            writer.WriteRawValue(manifest.SourceJson.Span, skipInputValidation: true);
            return;
        }

        writer.WriteStartObject();
        writer.WriteString("id", manifest.Id);
        writer.WriteString("version", manifest.Version);
        writer.WriteString("name", manifest.Name);
        writer.WriteString("description", manifest.Description);
        if (manifest.LogoUri is not null)
            writer.WriteString("logo", manifest.LogoUri.AbsoluteUri);
        WriteStringArray(writer, "types", manifest.Types);
        WriteStringArray(writer, "idPrefixes", manifest.IdPrefixes);

        writer.WritePropertyName("resources");
        writer.WriteStartArray();
        foreach (AddonResourceDescriptor resource in manifest.Resources)
        {
            // Mirrors AddonManifest.Supports: a resource without its own types
            // and prefixes uses the manifest's. Core reads a full resource with
            // empty types as supporting nothing, so that one stays short.
            if (resource.Types.Count == 0 && resource.IdPrefixes.Count == 0)
            {
                writer.WriteStringValue(resource.Name);
                continue;
            }

            writer.WriteStartObject();
            writer.WriteString("name", resource.Name);
            WriteStringArray(
                writer,
                "types",
                resource.Types.Count > 0 ? resource.Types : manifest.Types);
            IReadOnlyList<string> prefixes = resource.IdPrefixes.Count > 0
                ? resource.IdPrefixes
                : manifest.IdPrefixes;
            if (prefixes.Count > 0)
                WriteStringArray(writer, "idPrefixes", prefixes);
            writer.WriteEndObject();
        }
        writer.WriteEndArray();

        writer.WritePropertyName("catalogs");
        writer.WriteStartArray();
        foreach (AddonCatalogDescriptor catalog in manifest.Catalogs)
        {
            writer.WriteStartObject();
            writer.WriteString("type", catalog.Type);
            writer.WriteString("id", catalog.Id);
            writer.WriteString("name", catalog.Name);
            writer.WritePropertyName("extra");
            writer.WriteStartArray();
            // Extras also synthesizes equivalent declarations for descriptors
            // created with the older SupportedExtras/RequiredExtras/Genres
            // positional contract.
            foreach (AddonCatalogExtra extra in catalog.Extras)
            {
                if (string.IsNullOrWhiteSpace(extra.Key))
                    continue;

                writer.WriteStartObject();
                writer.WriteString("name", extra.Key);
                if (extra.IsRequired)
                    writer.WriteBoolean("isRequired", true);
                WriteStringArray(writer, "options", extra.Options);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WriteEndObject();
        }
        writer.WriteEndArray();

        writer.WritePropertyName("behaviorHints");
        writer.WriteStartObject();
        writer.WriteBoolean("configurable", manifest.IsConfigurable);
        writer.WriteBoolean("configurationRequired", manifest.IsConfigurationRequired);
        writer.WriteEndObject();
        writer.WriteEndObject();
    }

    private static void WriteStringArray(
        Utf8JsonWriter writer,
        string property,
        IReadOnlyList<string> values)
    {
        writer.WritePropertyName(property);
        writer.WriteStartArray();
        for (int index = 0; index < values.Count; index++)
            writer.WriteStringValue(values[index]);
        writer.WriteEndArray();
    }
}
