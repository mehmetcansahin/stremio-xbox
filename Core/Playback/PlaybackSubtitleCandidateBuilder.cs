using System;
using System.Collections.Generic;
using System.Linq;
using Stremio.Torrents;

namespace Stremio.Playback;

public static class PlaybackSubtitleCandidateBuilder
{
    public static IReadOnlyList<PlaybackSubtitleCandidate> FromTorrentFiles(
        IReadOnlyList<TorrentFileItem> subtitleFiles)
    {
        ArgumentNullException.ThrowIfNull(subtitleFiles);
        var candidates = new List<PlaybackSubtitleCandidate>();
        var candidateIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (TorrentFileItem subtitle in subtitleFiles)
        {
            string extension = System.IO.Path.GetExtension(subtitle.Path);
            if (string.Equals(extension, ".idx", StringComparison.OrdinalIgnoreCase))
                continue;

            string? indexPath = null;
            if (string.Equals(extension, ".sub", StringComparison.OrdinalIgnoreCase))
            {
                TorrentFileItem? index = subtitleFiles.FirstOrDefault(candidate =>
                    string.Equals(
                        System.IO.Path.GetExtension(candidate.Path),
                        ".idx",
                        StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(
                        System.IO.Path.ChangeExtension(candidate.Path, null),
                        System.IO.Path.ChangeExtension(subtitle.Path, null),
                        StringComparison.OrdinalIgnoreCase));
                if (index is null)
                    continue;
                indexPath = index.Path;
            }

            PlaybackSubtitleCandidate candidate = PlaybackSubtitleCandidate.FromTorrent(
                subtitle.Path,
                TorrentSubtitleSelector.InferLanguage(subtitle.Path),
                subtitle.DisplayName,
                indexPath);
            if (candidateIds.Add(candidate.Id))
                candidates.Add(candidate);
        }
        return candidates;
    }
}
