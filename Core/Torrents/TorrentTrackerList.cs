using System;
using System.Collections.Generic;
using System.Linq;

namespace Stremio.Torrents;

// Native libtorrent owns tracker failure backoff; this only bounds the
// caller-supplied list while keeping its order.
internal static class TorrentTrackerList
{
    public static string[] Distinct(
        IEnumerable<string> trackers,
        int maximumCount,
        ISet<string>? excluded = null)
    {
        ArgumentNullException.ThrowIfNull(trackers);
        if (maximumCount < 0)
            throw new ArgumentOutOfRangeException(nameof(maximumCount));

        return trackers
            .Select(value => Uri.TryCreate(value, UriKind.Absolute, out Uri? parsed) ? parsed : null)
            .Where(uri => uri is not null && (excluded is null || !excluded.Contains(uri.AbsoluteUri)))
            .GroupBy(uri => uri!.AbsoluteUri, StringComparer.OrdinalIgnoreCase)
            .Take(maximumCount)
            .Select(group => group.Key)
            .ToArray();
    }
}
