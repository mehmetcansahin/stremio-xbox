using System;
using Stremio.Torrents;

namespace Stremio.Playback;

public enum StremioPlayUrlKind
{
    DirectHttp,
    Magnet,
}

public sealed record StremioPlayUrl(
    StremioPlayUrlKind Kind,
    Uri Uri);

/// <summary>
/// Recognizes the URL inputs accepted by the official Stremio web shell's
/// usePlayUrl flow: direct HTTP(S) media and valid torrent magnet links.
/// </summary>
public static class StremioPlayUrlParser
{
    public static bool TryParse(string? input, out StremioPlayUrl? playUrl)
    {
        playUrl = null;
        string value = input?.Trim() ?? string.Empty;
        if (value.Length == 0 ||
            !Uri.TryCreate(value, UriKind.Absolute, out Uri? uri))
        {
            return false;
        }

        if (string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            playUrl = new StremioPlayUrl(StremioPlayUrlKind.DirectHttp, uri);
            return true;
        }

        if (!string.Equals(uri.Scheme, "magnet", StringComparison.OrdinalIgnoreCase) ||
            !MagnetInputValidator.Validate(value).IsValid)
        {
            return false;
        }

        playUrl = new StremioPlayUrl(StremioPlayUrlKind.Magnet, uri);
        return true;
    }

    /// <summary>
    /// A magnet: input that <see cref="TryParse"/> rejects, e.g. a missing or
    /// malformed btih. The web shell searches it as text; the Xbox shell
    /// reports it as an invalid link instead.
    /// </summary>
    public static bool IsMalformedMagnet(string? input)
    {
        string value = input?.Trim() ?? string.Empty;
        return value.StartsWith("magnet:", StringComparison.OrdinalIgnoreCase) &&
            !TryParse(value, out _);
    }
}
