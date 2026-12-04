using Stremio.Addons;
using Stremio.Playback;

namespace Stremio.Torrents;

internal sealed record TorrentPlaybackContext(
    string DisplayName,
    string ContentType = "",
    string VideoId = "",
    AddonStream? Stream = null,
    System.TimeSpan? ResumePosition = null,
    StremioStreamItemState? StreamState = null);
