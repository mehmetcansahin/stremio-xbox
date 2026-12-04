using System;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;

namespace Stremio.Playback;

/// <summary>
/// The player choices stremio-core keeps on a StreamsItem (StreamItemState),
/// limited to what stremio-web writes and this player has: the subtitle track,
/// the subtitle delay and the audio track. Web never writes the playback
/// speed, the audio delay or the player type, and the app's subtitle size is
/// the Settings value, not a per-stream one; there is no subtitle offset.
/// </summary>
public sealed record StremioStreamItemState
{
    /// <summary>
    /// The longest subtitle delay the player applies, either way.
    /// </summary>
    public static readonly TimeSpan SubtitleDelayLimit = TimeSpan.FromSeconds(60);

    public static StremioStreamItemState Empty { get; } = new();

    /// <summary>
    /// The track the user chose; null after Off, as web writes
    /// subtitleTrack: null then.
    /// </summary>
    public StremioSubtitleTrackState? SubtitleTrack { get; init; }

    /// <summary>
    /// In milliseconds, as core stores it.
    /// </summary>
    public long? SubtitleDelay { get; init; }

    public StremioAudioTrackState? AudioTrack { get; init; }

    public bool IsEmpty => SubtitleTrack is null && SubtitleDelay is null && AudioTrack is null;

    /// <summary>
    /// The delay to start with, within the player's limit.
    /// </summary>
    public TimeSpan RestoredSubtitleDelay => SubtitleDelay is long milliseconds
        ? TimeSpan.FromMilliseconds(Math.Clamp(
            milliseconds,
            -(long)SubtitleDelayLimit.TotalMilliseconds,
            (long)SubtitleDelayLimit.TotalMilliseconds))
        : TimeSpan.Zero;

    /// <summary>
    /// For the QA trace: kinds and languages only, never a subtitle URL.
    /// </summary>
    public static string Describe(StremioStreamItemState? state)
    {
        string subtitle = state?.SubtitleTrack is { } track
            ? (track.Embedded ? track.Id : "external") + "/" + Language(track.Language)
            : "none";
        string audio = state?.AudioTrack is { } audioTrack
            ? audioTrack.Id + "/" + Language(audioTrack.Language)
            : "none";
        string delay = state?.SubtitleDelay is long milliseconds
            ? milliseconds.ToString(CultureInfo.InvariantCulture)
            : "none";
        return $"subtitle={subtitle} audio={audio} delay={delay}";

        static string Language(string language) =>
            string.IsNullOrWhiteSpace(language) ? "-" : language.Trim();
    }

    /// <summary>
    /// The state in core's StreamItemState JSON shape (camelCase, absent
    /// fields left out).
    /// </summary>
    public string Serialize()
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            if (SubtitleTrack is { } subtitleTrack)
            {
                writer.WriteStartObject("subtitleTrack");
                writer.WriteString("id", subtitleTrack.Id);
                writer.WriteBoolean("embedded", subtitleTrack.Embedded);
                if (subtitleTrack.Language.Length > 0)
                    writer.WriteString("language", subtitleTrack.Language);
                writer.WriteEndObject();
            }
            if (SubtitleDelay is long subtitleDelay)
                writer.WriteNumber("subtitleDelay", subtitleDelay);
            if (AudioTrack is { } audioTrack)
            {
                writer.WriteStartObject("audioTrack");
                writer.WriteString("id", audioTrack.Id);
                if (audioTrack.Language.Length > 0)
                    writer.WriteString("language", audioTrack.Language);
                writer.WriteEndObject();
            }
            writer.WriteEndObject();
        }
        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    /// <summary>
    /// The state <see cref="Serialize"/> wrote; null when it is not a JSON
    /// object. A field that does not read is left out, and fields this player
    /// does not keep (core's subtitleSize, playbackSpeed...) are ignored.
    /// </summary>
    public static StremioStreamItemState? Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;
        try
        {
            using JsonDocument document = JsonDocument.Parse(json);
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return null;
            return new StremioStreamItemState
            {
                SubtitleTrack = root.TryGetProperty("subtitleTrack", out JsonElement subtitle) &&
                    subtitle.ValueKind == JsonValueKind.Object &&
                    String(subtitle, "id") is { Length: > 0 } subtitleId &&
                    subtitle.TryGetProperty("embedded", out JsonElement embedded) &&
                    embedded.ValueKind is JsonValueKind.True or JsonValueKind.False
                        ? new StremioSubtitleTrackState(
                            subtitleId,
                            embedded.GetBoolean(),
                            String(subtitle, "language") ?? string.Empty)
                        : null,
                SubtitleDelay = root.TryGetProperty("subtitleDelay", out JsonElement delay) &&
                    delay.ValueKind == JsonValueKind.Number &&
                    delay.TryGetInt64(out long milliseconds)
                        ? milliseconds
                        : null,
                AudioTrack = root.TryGetProperty("audioTrack", out JsonElement audio) &&
                    audio.ValueKind == JsonValueKind.Object &&
                    String(audio, "id") is { Length: > 0 } audioId
                        ? new StremioAudioTrackState(
                            audioId,
                            String(audio, "language") ?? string.Empty)
                        : null,
            };
        }
        catch (JsonException)
        {
            return null;
        }

        static string? String(JsonElement element, string name) =>
            element.TryGetProperty(name, out JsonElement value) &&
            value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;
    }
}

/// <summary>
/// core's SubtitleTrack: the track id, whether it is the video's own
/// (embedded) track or an addon or torrent file one, and its language, which
/// a next episode's track must also have before its id is trusted.
/// </summary>
public sealed record StremioSubtitleTrackState(string Id, bool Embedded, string Language);

/// <summary>
/// core's AudioTrack: the track id and its language.
/// </summary>
public sealed record StremioAudioTrackState(string Id, string Language);

/// <summary>
/// Track ids as stremio-video names the video's own tracks: EMBEDDED_ and
/// the track's position among them.
/// </summary>
public static class StremioEmbeddedTrackId
{
    private const string Prefix = "EMBEDDED_";

    public static string Create(int index)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(index);
        return Prefix + index.ToString(CultureInfo.InvariantCulture);
    }

    public static bool TryParse(string? id, out int index)
    {
        index = -1;
        return id is not null &&
            id.StartsWith(Prefix, StringComparison.Ordinal) &&
            int.TryParse(
                id.AsSpan(Prefix.Length),
                NumberStyles.None,
                CultureInfo.InvariantCulture,
                out index);
    }
}
