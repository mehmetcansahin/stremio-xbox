using System;
using System.Collections.Generic;
using System.Text;
using Stremio.Torrents;

namespace Stremio.Addons;

/// <summary>
/// Produces the same raw stream and magnet links exposed by stremio-core's
/// stream context menu. Native Xbox playback does not require a loopback
/// streaming-server URL, so direct URLs and raw torrent magnets are the
/// portable links that can truthfully be copied from this shell.
/// </summary>
public static class AddonStreamLinkBuilder
{
    // Pinned Stremio server 4.21.0 default peer-search trackers. They are used
    // only for source-less infoHash streams. When an add-on provides sources,
    // the official server preserves that source set instead. The torrent engine owns
    // DHT separately, so only tracker sources are materialized as magnet `tr`
    // parameters here.
    public static Uri? GetMagnetUri(AddonStream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (stream.Url is { IsAbsoluteUri: true } url &&
            string.Equals(url.Scheme, "magnet", StringComparison.OrdinalIgnoreCase))
        {
            return url;
        }

        string infoHash = stream.InfoHash.Trim();
        if (infoHash.Length == 0)
            return null;

        var builder = new StringBuilder("magnet:?");
        if (!string.IsNullOrWhiteSpace(stream.FileName))
        {
            builder.Append("dn=")
                .Append(Uri.EscapeDataString(stream.FileName.Trim()))
                .Append('&');
        }
        builder.Append("xt=urn:btih:")
            .Append(Uri.EscapeDataString(infoHash.ToLowerInvariant()));

        foreach (string tracker in NormalizeTrackers(stream.Sources))
        {
            builder.Append("&tr=")
                .Append(Uri.EscapeDataString(tracker));
        }

        return Uri.TryCreate(builder.ToString(), UriKind.Absolute, out Uri? magnet)
            ? magnet
            : null;
    }

    private static IEnumerable<string> NormalizeTrackers(IReadOnlyList<string> sources)
    {
        var emitted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (sources.Count == 0)
        {
            foreach (string tracker in MagnetPlaybackPolicy.DefaultTrackers)
            {
                if (emitted.Add(tracker))
                    yield return tracker;
            }

            yield break;
        }

        for (int index = 0; index < sources.Count; index++)
        {
            string value = sources[index].Trim();
            if (value.StartsWith("tracker:", StringComparison.OrdinalIgnoreCase))
                value = value["tracker:".Length..];
            else if (value.StartsWith("dht:", StringComparison.OrdinalIgnoreCase))
                continue;

            if (IsSupportedTracker(value) && emitted.Add(value))
                yield return value;
        }
    }

    private static bool IsSupportedTracker(string value) =>
        Uri.TryCreate(value, UriKind.Absolute, out Uri? uri) &&
        (uri.Scheme == Uri.UriSchemeHttp ||
         uri.Scheme == Uri.UriSchemeHttps ||
         uri.Scheme.Equals("udp", StringComparison.OrdinalIgnoreCase));
}
