using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

namespace Stremio.Addons;

/// <summary>
/// Shapes protocol-native stream labels for the two-column stream list used by
/// the official clients. Addon-provided line breaks remain meaningful: the
/// stream name identifies the provider/quality column, while the description
/// carries the release title and its peer, size, source, and language details.
/// </summary>
public sealed record AddonStreamDisplay(
    string SourceLabel,
    string Title,
    string Details)
{
    public string CompactDetails
    {
        get
        {
            string[] lines = SplitLines(Details);
            // Some addons repeat the release filename before the useful size/peer/language line.
            // Keep the complete original in Details; the compact TV row prioritizes that metadata.
            if (lines.Length > 1 && new[] { ".mkv", ".mp4", ".avi", ".webm", ".mov", ".m4v", ".ts" }
                .Any(extension => lines[0].EndsWith(extension, StringComparison.OrdinalIgnoreCase)))
                lines = lines.Skip(1).ToArray();
            return string.Join("  •  ", lines);
        }
    }

    public static AddonStreamDisplay Create(string providerName, AddonStream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);

        string provider = providerName.Trim();
        string[] nameLines = SplitLines(stream.Name);
        string sourceLabel = CreateSourceLabel(provider, nameLines);

        string[] descriptionLines = SplitLines(stream.DisplayTitle);
        string title = descriptionLines.FirstOrDefault() ?? "Stream";
        string details = descriptionLines.Length > 1
            ? string.Join(Environment.NewLine, descriptionLines.Skip(1))
            : CreateFallbackDetails(stream);

        return new AddonStreamDisplay(sourceLabel, title, details);
    }

    private static string CreateSourceLabel(string provider, string[] nameLines)
    {
        if (nameLines.Length == 0)
            return provider.Length > 0 ? provider : "Stream";

        string streamName = string.Join(Environment.NewLine, nameLines);
        if (provider.Length == 0 ||
            string.Equals(nameLines[0], provider, StringComparison.OrdinalIgnoreCase))
        {
            return streamName;
        }

        return string.Concat(provider, Environment.NewLine, streamName);
    }

    private static string CreateFallbackDetails(AddonStream stream)
    {
        var parts = new List<string>();
        if (stream.IsTorrent)
            parts.Add("Torrent");
        else if (stream.Url is not null)
            parts.Add(stream.Url.Scheme.ToUpperInvariant());

        if (stream.VideoSize is long size && size > 0)
            parts.Add(FormatSize(size));

        if (!string.IsNullOrWhiteSpace(stream.FileName))
        {
            string extension = Path.GetExtension(stream.FileName)
                .TrimStart('.')
                .ToUpperInvariant();
            if (extension.Length > 0)
                parts.Add(extension);
        }

        return string.Join("  •  ", parts);
    }

    private static string[] SplitLines(string value) =>
        value
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static string FormatSize(long size)
    {
        const double gibibyte = 1024d * 1024d * 1024d;
        const double mebibyte = 1024d * 1024d;
        return size >= gibibyte
            ? string.Concat(
                (size / gibibyte).ToString("0.##", CultureInfo.InvariantCulture),
                " GiB")
            : string.Concat(
                (size / mebibyte).ToString("0.#", CultureInfo.InvariantCulture),
                " MiB");
    }
}
