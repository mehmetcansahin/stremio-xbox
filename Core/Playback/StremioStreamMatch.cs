using System;
using System.Linq;
using Stremio.Addons;

namespace Stremio.Playback;

/// <summary>
/// stremio-core's Stream::is_source_match and Stream::is_binge_match, which
/// decide how much of a stream's saved player state another stream keeps.
/// </summary>
public static class StremioStreamMatch
{
    /// <summary>
    /// The same thing to play: a torrent's info hash (hex, any case), file
    /// and trackers, or the URL. The name and addon do not count.
    /// </summary>
    public static bool IsSourceMatch(AddonStream stream, AddonStream other)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(other);
        bool torrent = stream.InfoHash.Length > 0;
        if (torrent != other.InfoHash.Length > 0)
            return false;
        if (torrent)
        {
            return string.Equals(stream.InfoHash, other.InfoHash, StringComparison.OrdinalIgnoreCase) &&
                stream.FileIndex == other.FileIndex &&
                stream.Sources.SequenceEqual(other.Sources, StringComparer.Ordinal);
        }
        return stream.Url is not null &&
            other.Url is not null &&
            string.Equals(stream.Url.AbsoluteUri, other.Url.AbsoluteUri, StringComparison.Ordinal);
    }

    /// <summary>
    /// Both streams name the same behaviorHints.bingeGroup.
    /// </summary>
    public static bool IsBingeMatch(AddonStream stream, AddonStream other)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(other);
        return stream.BingeGroup.Length > 0 &&
            string.Equals(stream.BingeGroup, other.BingeGroup, StringComparison.Ordinal);
    }
}
