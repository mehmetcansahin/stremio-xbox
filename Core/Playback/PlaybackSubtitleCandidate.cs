using System;
using System.Collections.Generic;

namespace Stremio.Playback;

public enum PlaybackSubtitleCandidateKind
{
    Remote,
    Torrent,
}

public enum PlaybackSubtitleSelectionResult
{
    Attached,
    AlreadySelected,
    Disabled,
    NotFound,
    Stale,
    Unavailable,
}

public sealed record PlaybackSubtitleCandidate(
    string Id,
    PlaybackSubtitleCandidateKind Kind,
    string Label,
    string Language,
    Uri? RemoteUrl,
    IReadOnlyList<string> TorrentPaths)
{
    public static PlaybackSubtitleCandidate FromRemote(
        PlaybackSubtitleSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        return new PlaybackSubtitleCandidate(
            RemoteId(source.Url),
            PlaybackSubtitleCandidateKind.Remote,
            source.Label,
            source.Language,
            source.Url,
            []);
    }

    public static PlaybackSubtitleCandidate FromTorrent(
        string path,
        string language,
        string? label = null,
        string? indexPath = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        IReadOnlyList<string> paths = string.IsNullOrWhiteSpace(indexPath)
            ? [path]
            : [path, indexPath];
        return new PlaybackSubtitleCandidate(
            TorrentId(path),
            PlaybackSubtitleCandidateKind.Torrent,
            string.IsNullOrWhiteSpace(label)
                ? System.IO.Path.GetFileName(path)
                : label.Trim(),
            language?.Trim() ?? string.Empty,
            null,
            paths);
    }

    /// <summary>
    /// The id of the addon subtitle at <paramref name="url"/>, whether it is
    /// offered for loading or attached when the video opens.
    /// </summary>
    public static string RemoteId(Uri url) => "remote:" + NormalizeRemoteKey(url);

    /// <summary>
    /// The id of the torrent's subtitle file at <paramref name="path"/>.
    /// </summary>
    public static string TorrentId(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        return "torrent:" + NormalizeTorrentPath(path).ToLowerInvariant();
    }

    private static string NormalizeRemoteKey(Uri uri)
    {
        ArgumentNullException.ThrowIfNull(uri);
        var builder = new UriBuilder(uri)
        {
            Fragment = string.Empty,
            Host = uri.DnsSafeHost.ToLowerInvariant(),
            Scheme = uri.Scheme.ToLowerInvariant(),
        };
        if (uri.IsDefaultPort)
            builder.Port = -1;
        return builder.Uri.AbsoluteUri;
    }

    private static string NormalizeTorrentPath(string path) =>
        path.Trim().Replace('\\', '/').TrimStart('/');
}
