using System;
using System.Collections.Generic;
using System.Linq;

namespace Stremio.Torrents;

public static class TorrentSubtitleSelector
{
    public const long MaximumSubtitleBytes = 16L * 1024 * 1024;
    public const long MaximumTotalSubtitleBytes = 32L * 1024 * 1024;
    public const int MaximumSubtitleCount = 12;

    public static IReadOnlyList<TorrentFileItem> SelectForVideo(
        IEnumerable<TorrentFileItem> files,
        TorrentFileItem video)
    {
        ArgumentNullException.ThrowIfNull(files);
        ArgumentNullException.ThrowIfNull(video);

        string videoDirectory = NormalizeDirectory(video.Path);
        string videoStem = System.IO.Path.GetFileNameWithoutExtension(video.Path);
        long totalBytes = 0;
        var selected = new List<TorrentFileItem>();

        foreach (TorrentFileItem subtitle in files
                     .Where(file => file.IsSubtitle &&
                                    file.Length > 0 &&
                                    file.Length <= MaximumSubtitleBytes)
                     .OrderBy(file => MatchRank(file, videoDirectory, videoStem))
                     .ThenBy(file => file.Length)
                     .ThenBy(file => file.Path, StringComparer.OrdinalIgnoreCase))
        {
            int rank = MatchRank(subtitle, videoDirectory, videoStem);
            if (rank > 2 || selected.Count >= MaximumSubtitleCount)
                break;

            if (totalBytes + subtitle.Length > MaximumTotalSubtitleBytes)
                continue;

            selected.Add(subtitle);
            totalBytes += subtitle.Length;
        }

        return selected;
    }

    public static string InferLanguage(string path) =>
        SubtitleFileLanguageTable.Infer(path);

    private static int MatchRank(
        TorrentFileItem subtitle,
        string videoDirectory,
        string videoStem)
    {
        string subtitleDirectory = NormalizeDirectory(subtitle.Path);
        string subtitleStem = System.IO.Path.GetFileNameWithoutExtension(subtitle.Path);
        bool sameDirectory = string.Equals(
            subtitleDirectory,
            videoDirectory,
            StringComparison.OrdinalIgnoreCase);
        bool matchingStem = subtitleStem.Equals(
                                videoStem,
                                StringComparison.OrdinalIgnoreCase) ||
                            subtitleStem.StartsWith(
                                videoStem + ".",
                                StringComparison.OrdinalIgnoreCase) ||
                            subtitleStem.StartsWith(
                                videoStem + "_",
                                StringComparison.OrdinalIgnoreCase) ||
                            subtitleStem.StartsWith(
                                videoStem + "-",
                                StringComparison.OrdinalIgnoreCase);

        if (sameDirectory && matchingStem)
            return 0;
        if (sameDirectory)
            return 1;
        if (matchingStem || subtitle.Path.Contains(
                videoStem,
                StringComparison.OrdinalIgnoreCase))
        {
            return 2;
        }

        return 3;
    }

    private static string NormalizeDirectory(string path) =>
        (System.IO.Path.GetDirectoryName(path) ?? string.Empty)
        .Replace('\\', '/')
        .TrimEnd('/');
}
