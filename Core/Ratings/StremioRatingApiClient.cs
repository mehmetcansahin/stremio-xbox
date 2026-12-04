using System;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Stremio.Networking;

namespace Stremio.Ratings;

public enum StremioRatingStatus
{
    Watched,
    Liked,
    Loved,
}

public interface IStremioRatingApiClient
{
    Task<StremioRatingStatus?> GetStatusAsync(
        string authKey,
        string mediaId,
        string mediaType,
        CancellationToken cancellationToken);

    Task<StremioRatingStatus?> SetStatusAsync(
        string authKey,
        string mediaId,
        string mediaType,
        StremioRatingStatus? status,
        CancellationToken cancellationToken);
}

/// <summary>
/// Implements stremio-core's likes.stremio.com rating requests. The official
/// Windows UI exposes Liked and Loved; Watched remains accepted for protocol
/// compatibility with the core enum.
/// </summary>
public sealed class StremioRatingApiClient : IStremioRatingApiClient
{
    private readonly IStremioHttpTransport transport;

    public StremioRatingApiClient(IStremioHttpTransport transport)
    {
        this.transport = transport ?? throw new ArgumentNullException(nameof(transport));
    }

    public static Uri ApiBaseUri { get; } = new("https://likes.stremio.com/");

    public static bool IsSupported(string mediaId, string mediaType) =>
        (mediaId.StartsWith("tt", StringComparison.OrdinalIgnoreCase) ||
         mediaId.StartsWith("tmdb", StringComparison.OrdinalIgnoreCase) ||
         mediaId.StartsWith("kitsu", StringComparison.OrdinalIgnoreCase)) &&
        (string.Equals(mediaType, "movie", StringComparison.OrdinalIgnoreCase) ||
         string.Equals(mediaType, "series", StringComparison.OrdinalIgnoreCase));

    public async Task<StremioRatingStatus?> GetStatusAsync(
        string authKey,
        string mediaId,
        string mediaType,
        CancellationToken cancellationToken)
    {
        Validate(authKey, mediaId, mediaType);
        var builder = new UriBuilder(new Uri(ApiBaseUri, "api/get_status"))
        {
            Query = "authToken=" + Uri.EscapeDataString(authKey) +
                "&mediaId=" + Uri.EscapeDataString(mediaId) +
                "&mediaType=" + Uri.EscapeDataString(mediaType),
        };
        StremioHttpResponse response = await transport.SendAsync(
            StremioHttpMethod.Get,
            builder.Uri,
            jsonContent: null,
            cancellationToken);
        response.EnsureSuccessStatusCode();
        using StreamingJsonDocument document = Parse(response.Content);
        return ReadStatus(document.RootElement, "status");
    }

    public async Task<StremioRatingStatus?> SetStatusAsync(
        string authKey,
        string mediaId,
        string mediaType,
        StremioRatingStatus? status,
        CancellationToken cancellationToken)
    {
        Validate(authKey, mediaId, mediaType);
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("authToken", authKey);
            writer.WriteString("mediaId", mediaId);
            writer.WriteString("mediaType", mediaType);
            if (status is StremioRatingStatus value)
                writer.WriteString("status", ToWireValue(value));
            else
                writer.WriteNull("status");
            writer.WriteEndObject();
        }

        StremioHttpResponse response = await transport.SendAsync(
            StremioHttpMethod.Post,
            new Uri(ApiBaseUri, "api/send"),
            Encoding.UTF8.GetString(buffer.ToArray()),
            cancellationToken);
        response.EnsureSuccessStatusCode();
        using StreamingJsonDocument document = Parse(response.Content);
        if (document.RootElement.TryGetProperty("rating", out StreamingJsonElement rating) &&
            rating.ValueKind == JsonValueKind.Object)
        {
            return ReadStatus(rating, "status");
        }
        return null;
    }

    private static void Validate(string authKey, string mediaId, string mediaType)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(authKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(mediaId);
        ArgumentException.ThrowIfNullOrWhiteSpace(mediaType);
        if (!IsSupported(mediaId, mediaType))
            throw new ArgumentException("This media identity does not support Stremio ratings.");
    }

    private static StreamingJsonDocument Parse(string json)
    {
        try
        {
            return StreamingJsonDocument.Parse(json);
        }
        catch (JsonException exception)
        {
            throw new FormatException("The Stremio ratings API returned invalid JSON.", exception);
        }
    }

    private static StremioRatingStatus? ReadStatus(
        StreamingJsonElement element,
        string property)
    {
        if (!element.TryGetProperty(property, out StreamingJsonElement status) ||
            status.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return null;
        }
        if (status.ValueKind != JsonValueKind.String)
            throw new FormatException("The Stremio ratings API returned an invalid status.");
        return (status.GetString() ?? "").ToLowerInvariant() switch
        {
            "watched" => StremioRatingStatus.Watched,
            "liked" => StremioRatingStatus.Liked,
            "loved" => StremioRatingStatus.Loved,
            _ => throw new FormatException("The Stremio ratings API returned an unknown status."),
        };
    }

    private static string ToWireValue(StremioRatingStatus status) => status switch
    {
        StremioRatingStatus.Watched => "watched",
        StremioRatingStatus.Liked => "liked",
        StremioRatingStatus.Loved => "loved",
        _ => throw new ArgumentOutOfRangeException(nameof(status)),
    };
}
