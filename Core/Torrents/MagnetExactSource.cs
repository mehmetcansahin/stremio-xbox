using System;

namespace Stremio.Torrents;

internal static class MagnetExactSource
{
    public static bool TryGetHttpsTorrentUri(string magnetUri, out Uri? source)
    {
        source = null;

        if (!Uri.TryCreate(magnetUri, UriKind.Absolute, out Uri? magnet) ||
            !string.Equals(magnet.Scheme, "magnet", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string query = magnet.Query.TrimStart('?');
        foreach (string parameter in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int separator = parameter.IndexOf('=');
            if (separator <= 0 ||
                !string.Equals(
                    Uri.UnescapeDataString(parameter[..separator]),
                    "xs",
                    StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string encodedValue = parameter[(separator + 1)..];
            if (Uri.TryCreate(
                    Uri.UnescapeDataString(encodedValue),
                    UriKind.Absolute,
                    out Uri? candidate) &&
                string.Equals(
                    candidate.Scheme,
                    Uri.UriSchemeHttps,
                    StringComparison.OrdinalIgnoreCase))
            {
                source = candidate;
                return true;
            }
        }

        return false;
    }
}
