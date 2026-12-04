using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Stremio.Playback;

namespace Stremio.Addons;

/// <summary>
/// Builds the protocol extras and the bounded playback list shared by direct
/// HTTP and torrent streams. This mirrors the Stremio Core player contract:
/// stream behavior hints win, while runtime file metadata fills missing values.
/// </summary>
public static class AddonSubtitlePlayback
{
    public const int MaximumSubtitleCount = 24;

    public static IReadOnlyDictionary<string, string>? CreateRequestExtras(
        AddonStream stream,
        string? fallbackFileName = null,
        long? fallbackVideoSize = null)
    {
        ArgumentNullException.ThrowIfNull(stream);

        var extras = new Dictionary<string, string>(StringComparer.Ordinal);
        string videoHash = NormalizeValue(stream.VideoHash, maximumLength: 256);
        if (videoHash.Length > 0)
            extras["videoHash"] = videoHash;

        long? videoSize = stream.VideoSize is > 0
            ? stream.VideoSize
            : fallbackVideoSize is > 0
                ? fallbackVideoSize
                : null;
        if (videoSize is long size)
        {
            extras["videoSize"] = size.ToString(CultureInfo.InvariantCulture);
        }

        string fileName = NormalizeFileName(stream.FileName);
        if (fileName.Length == 0)
            fileName = NormalizeFileName(fallbackFileName);
        if (fileName.Length == 0 && stream.Url is { IsAbsoluteUri: true } url)
            fileName = NormalizeFileName(url.AbsolutePath);
        if (fileName.Length > 0)
            extras["filename"] = fileName;

        return extras.Count == 0 ? null : extras;
    }

    public static IReadOnlyList<PlaybackSubtitleSource> MergeForPlayback(
        AddonStream stream,
        IEnumerable<AddonSubtitleResult> standaloneSubtitles,
        Func<string?, int> languageRank,
        int maximumCount = MaximumSubtitleCount)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(standaloneSubtitles);
        ArgumentNullException.ThrowIfNull(languageRank);
        if (maximumCount <= 0)
            return [];

        var candidates = new List<RankedSubtitle>();
        int order = 0;
        foreach (AddonSubtitle subtitle in stream.Subtitles)
        {
            AddCandidate(
                candidates,
                subtitle,
                providerName: string.Empty,
                languageRank,
                order++);
        }

        foreach (AddonSubtitleResult result in standaloneSubtitles)
        {
            AddCandidate(
                candidates,
                result.Subtitle,
                result.ProviderName,
                languageRank,
                order++);
        }

        var uniqueUrls = new HashSet<string>(StringComparer.Ordinal);
        var merged = new List<PlaybackSubtitleSource>(Math.Min(maximumCount, candidates.Count));
        foreach (RankedSubtitle candidate in candidates
                     .OrderBy(candidate => candidate.LanguageRank)
                     .ThenBy(candidate => candidate.OriginalOrder))
        {
            string key = NormalizeUrlKey(candidate.Source.Url);
            if (!uniqueUrls.Add(key))
                continue;

            merged.Add(candidate.Source);
            if (merged.Count == maximumCount)
                break;
        }

        return merged;
    }

    private static void AddCandidate(
        ICollection<RankedSubtitle> candidates,
        AddonSubtitle subtitle,
        string providerName,
        Func<string?, int> languageRank,
        int order)
    {
        if (!IsSupportedRemoteUri(subtitle.Url))
            return;

        string language = NormalizeValue(subtitle.Language, maximumLength: 64);
        string label = NormalizeValue(subtitle.Label, maximumLength: 160);
        if (label.Length == 0)
            label = NormalizeValue(providerName, maximumLength: 160);
        if (label.Length == 0)
            label = language;

        candidates.Add(new RankedSubtitle(
            new PlaybackSubtitleSource(subtitle.Url, language, label),
            languageRank(language),
            order));
    }

    private static bool IsSupportedRemoteUri(Uri uri) =>
        uri.IsAbsoluteUri &&
        (string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
         string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase));

    private static string NormalizeUrlKey(Uri uri)
    {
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

    private static string NormalizeFileName(string? value)
    {
        string normalized = NormalizeValue(value, maximumLength: 512);
        if (normalized.Length == 0)
            return string.Empty;

        normalized = normalized.Replace('\\', '/');
        int slash = normalized.LastIndexOf('/');
        if (slash >= 0)
            normalized = normalized[(slash + 1)..];
        try
        {
            normalized = Uri.UnescapeDataString(normalized);
        }
        catch (UriFormatException)
        {
        }
        return NormalizeValue(Path.GetFileName(normalized), maximumLength: 255);
    }

    private static string NormalizeValue(string? value, int maximumLength)
    {
        string normalized = value?.Trim() ?? string.Empty;
        return normalized.Length <= maximumLength
            ? normalized
            : normalized[..maximumLength];
    }

    private sealed record RankedSubtitle(
        PlaybackSubtitleSource Source,
        int LanguageRank,
        int OriginalOrder);
}
