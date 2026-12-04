using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Stremio.Torrents;

public static class AutomaticPlaybackSelector
{
    public static TorrentFileSelectionResult Select(
        IReadOnlyList<TorrentFileItem> files,
        TorrentFileSelectionHint? hint)
    {
        ArgumentNullException.ThrowIfNull(files);

        if (hint?.FileIndex is int requestedIndex && requestedIndex != -1)
        {
            if (requestedIndex < 0)
            {
                return new TorrentFileSelectionResult(
                    null,
                    TorrentFileSelectionSource.FileIndex,
                    TorrentFileSelectionError.FileIndexOutOfRange);
            }

            TorrentFileItem? indexed = files.FirstOrDefault(
                file => file.Index == requestedIndex);
            if (indexed is null && files.All(file => file.Index < 0) &&
                requestedIndex < files.Count)
            {
                indexed = files[requestedIndex];
            }

            if (indexed is null)
            {
                return new TorrentFileSelectionResult(
                    null,
                    TorrentFileSelectionSource.FileIndex,
                    TorrentFileSelectionError.FileIndexOutOfRange);
            }

            return indexed.IsSelectable
                ? Success(indexed, TorrentFileSelectionSource.FileIndex)
                : new TorrentFileSelectionResult(
                    indexed,
                    TorrentFileSelectionSource.FileIndex,
                    TorrentFileSelectionError.UnsupportedMedia);
        }

        string normalizedName = NormalizePath(hint?.FileName);
        if (normalizedName.Length > 0)
        {
            TorrentFileItem[] fullPathMatches = files
                .Where(file => file.IsSelectable && string.Equals(
                    NormalizePath(file.Path),
                    normalizedName,
                    StringComparison.OrdinalIgnoreCase))
                .ToArray();
            if (fullPathMatches.Length == 1)
                return Success(fullPathMatches[0], TorrentFileSelectionSource.FileName);

            string requestedBaseName = Path.GetFileName(normalizedName);
            TorrentFileItem[] baseNameMatches = files
                .Where(file => file.IsSelectable && string.Equals(
                    Path.GetFileName(NormalizePath(file.Path)),
                    requestedBaseName,
                    StringComparison.OrdinalIgnoreCase))
                .ToArray();
            if (baseNameMatches.Length == 1)
                return Success(baseNameMatches[0], TorrentFileSelectionSource.FileName);
        }

        if (hint?.VideoSize is long requestedSize && requestedSize > 0)
        {
            TorrentFileItem[] sizeMatches = files
                .Where(file => file.IsSelectable && file.Length == requestedSize)
                .ToArray();
            if (sizeMatches.Length == 1)
                return Success(sizeMatches[0], TorrentFileSelectionSource.VideoSize);
        }

        TorrentFileItem? automatic = SelectAutomatically(files);
        return automatic is null
            ? new TorrentFileSelectionResult(
                null,
                TorrentFileSelectionSource.None,
                TorrentFileSelectionError.NoPlayableFile)
            : Success(automatic, TorrentFileSelectionSource.Automatic);
    }

    private static TorrentFileItem? SelectAutomatically(
        IReadOnlyList<TorrentFileItem> files) =>
        files
            .Where(file => file.IsSelectable)
            .OrderByDescending(file => file.Length)
            .ThenBy(file => file.Path, StringComparer.Ordinal)
            .FirstOrDefault();

    private static TorrentFileSelectionResult Success(
        TorrentFileItem file,
        TorrentFileSelectionSource source) =>
        new(file, source, TorrentFileSelectionError.None);

    private static string NormalizePath(string? path)
    {
        string normalized = path?.Trim().Replace('\\', '/') ?? string.Empty;
        while (normalized.StartsWith("./", StringComparison.Ordinal))
            normalized = normalized[2..];
        return normalized.TrimStart('/');
    }
}
