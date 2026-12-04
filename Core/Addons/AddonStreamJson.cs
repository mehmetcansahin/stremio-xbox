using System;
using System.IO;
using System.Text;
using System.Text.Json;

namespace Stremio.Addons;

/// <summary>
/// Writes a stream back in the shape of a stream response's stream object,
/// the shape stremio-core stores a played stream in. <see
/// cref="AddonProtocolParser.ParseStream(string)"/> reads it back with the
/// rules every addon stream goes through.
/// </summary>
public static class AddonStreamJson
{
    public static string Serialize(AddonStream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            WriteString(writer, "name", stream.Name);
            WriteString(
                writer,
                "description",
                string.IsNullOrEmpty(stream.Description) ? stream.Title : stream.Description);
            if (stream.Url is not null)
                writer.WriteString("url", stream.Url.OriginalString);
            WriteString(writer, "infoHash", stream.InfoHash);
            if (stream.FileIndex is int fileIndex)
                writer.WriteNumber("fileIdx", fileIndex);
            if (stream.Sources.Count > 0)
            {
                writer.WriteStartArray("sources");
                foreach (string source in stream.Sources)
                    writer.WriteStringValue(source);
                writer.WriteEndArray();
            }
            if (stream.ThumbnailUri is not null)
                writer.WriteString("thumbnail", stream.ThumbnailUri.OriginalString);
            if (stream.Subtitles.Count > 0)
            {
                writer.WriteStartArray("subtitles");
                foreach (AddonSubtitle subtitle in stream.Subtitles)
                    WriteSubtitle(writer, subtitle);
                writer.WriteEndArray();
            }
            writer.WriteStartObject("behaviorHints");
            WriteString(writer, "bingeGroup", stream.BingeGroup);
            WriteString(writer, "filename", stream.FileName);
            if (stream.VideoSize is long videoSize)
                writer.WriteNumber("videoSize", videoSize);
            if (stream.NotWebReady)
                writer.WriteBoolean("notWebReady", true);
            WriteString(writer, "videoHash", stream.VideoHash);
            writer.WriteEndObject();
            writer.WriteEndObject();
        }
        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    private static void WriteSubtitle(Utf8JsonWriter writer, AddonSubtitle subtitle)
    {
        writer.WriteStartObject();
        WriteString(writer, "id", subtitle.Id);
        WriteString(writer, "lang", subtitle.Language);
        writer.WriteString("url", subtitle.Url.OriginalString);
        WriteString(writer, "label", subtitle.Label);
        if (subtitle.Fonts.Count > 0)
        {
            writer.WriteStartArray("fonts");
            foreach (Uri font in subtitle.Fonts)
                writer.WriteStringValue(font.OriginalString);
            writer.WriteEndArray();
        }
        writer.WriteEndObject();
    }

    private static void WriteString(Utf8JsonWriter writer, string propertyName, string value)
    {
        if (!string.IsNullOrEmpty(value))
            writer.WriteString(propertyName, value);
    }
}
