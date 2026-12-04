using System;

namespace Stremio.Images;

/// <summary>
/// Addon artwork may name an http:// address (the OpenSubtitles v3 logo does). Browsers upgrade
/// such images to https on the https stremio-web page, so the image transport, which only speaks
/// HTTPS, asks for the same upgraded address instead of rejecting the image.
/// </summary>
public static class RemoteImageAddress
{
    public static Uri ToHttps(Uri uri)
    {
        ArgumentNullException.ThrowIfNull(uri);
        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase))
            return uri;

        var https = new UriBuilder(uri) { Scheme = Uri.UriSchemeHttps };
        // Port 80 was implicit; the upgraded address uses https's own default.
        if (uri.IsDefaultPort)
            https.Port = -1;
        return https.Uri;
    }
}
