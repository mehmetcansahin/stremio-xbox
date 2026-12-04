using System;

namespace Stremio.Addons;

public sealed record StremioDetailLink(
    string Type,
    string MetaId,
    string? VideoId);

public sealed record StremioSearchLink(string Query);

public static class StremioDeepLinkParser
{
    public static bool TryParseSearchUri(
        Uri uri,
        out StremioSearchLink? searchLink)
    {
        ArgumentNullException.ThrowIfNull(uri);
        searchLink = null;
        if (!IsStremioAppUri(uri))
            return false;

        string[] segments = uri.AbsolutePath.Split(
            '/',
            StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length != 1 ||
            !string.Equals(segments[0], "search", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string query = ParseQueryValue(uri.Query, "search") ??
            ParseQueryValue(uri.Query, "query") ??
            string.Empty;
        if (string.IsNullOrWhiteSpace(query))
            return false;

        searchLink = new StremioSearchLink(query.Trim());
        return true;
    }

    public static bool TryParseDetailUri(
        Uri uri,
        out StremioDetailLink? detailLink)
    {
        ArgumentNullException.ThrowIfNull(uri);
        detailLink = null;
        if (!IsStremioAppUri(uri))
            return false;

        string[] segments = uri.AbsolutePath.Split(
            '/',
            StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length is < 3 or > 4 ||
            !string.Equals(segments[0], "detail", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string type = Uri.UnescapeDataString(segments[1]);
        string metaId = Uri.UnescapeDataString(segments[2]);
        string? videoId = segments.Length == 4
            ? Uri.UnescapeDataString(segments[3])
            : null;
        if (string.IsNullOrWhiteSpace(type) || string.IsNullOrWhiteSpace(metaId))
            return false;

        detailLink = new StremioDetailLink(type, metaId, videoId);
        return true;
    }

    private static bool IsStremioAppUri(Uri uri) =>
        string.Equals(uri.Scheme, "stremio", StringComparison.OrdinalIgnoreCase) &&
        string.IsNullOrEmpty(uri.Host);

    private static string? ParseQueryValue(string query, string name)
    {
        foreach (string part in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            string[] pair = part.Split('=', 2);
            if (!string.Equals(
                    Uri.UnescapeDataString(pair[0]),
                    name,
                    StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            return pair.Length == 2
                ? Uri.UnescapeDataString(pair[1].Replace('+', ' '))
                : string.Empty;
        }

        return null;
    }
}
