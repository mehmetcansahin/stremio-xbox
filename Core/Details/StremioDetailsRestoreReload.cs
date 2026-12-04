namespace Stremio.Details;

/// <summary>
/// What details opened during the startup restore load again when it ends.
/// They loaded the rating without the signed-in user, and the meta and the
/// sources with the built-in addons only: a cold protocol link showed no
/// sources and no like/love buttons (QA 521), and a title of an addon that
/// is not built in kept its bare preview, with no episode list. Official
/// stremio-core updates an open MetaDetails' meta items, streams and rating
/// when the profile changes.
/// </summary>
internal readonly record struct StremioDetailsRestoreReload(bool Rating, bool Streams, bool Meta)
{
    /// <summary>
    /// <paramref name="detailsLoaded"/>: the title's details have arrived.
    /// Until then the load in flight reaches the rating and the sources
    /// after the restore, so nothing loads again. <paramref name="previewOnly"/>:
    /// no addon gave the meta, so the details show the catalog preview alone;
    /// the meta loads again from the restored addons, and the sources load
    /// after it for the video it opens on. <paramref name="episodePickerShown"/>:
    /// a series shows its episode list, and an episode's sources load when
    /// it opens. <paramref name="playerShown"/>: a source already plays over
    /// the details, and a new list would take the focus from the player.
    /// </summary>
    public static StremioDetailsRestoreReload For(
        bool detailsLoaded,
        bool previewOnly,
        bool episodePickerShown,
        bool playerShown) =>
        new(
            Rating: detailsLoaded,
            Streams: detailsLoaded && !previewOnly && !episodePickerShown && !playerShown,
            Meta: detailsLoaded && previewOnly && !playerShown);
}
