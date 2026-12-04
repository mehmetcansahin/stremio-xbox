using System;
using System.Linq;
using Stremio.Addons;

namespace Stremio.Library;

/// <summary>
/// Mirrors stremio-core's notification retention rule for series episodes:
/// released after the library item's last-watched time and not in the future.
/// </summary>
public static class StremioNotificationCounter
{
    public static int CountNewEpisodes(
        AddonMetaDetails details,
        DateTimeOffset? lastWatched,
        DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(details);
        if (lastWatched is null)
            return 0;

        return details.Videos
            .Where(video => video.Released is DateTimeOffset released &&
                released > lastWatched.Value &&
                released <= now)
            .Select(video => video.Id)
            .Distinct(StringComparer.Ordinal)
            .Count();
    }
}
