using System.Collections.Generic;

namespace Stremio.Library;

internal enum StremioMediaCardMenuEntry
{
    /// <summary>Replays the stream last played for the title's video.</summary>
    Play,

    /// <summary>Opens the details.</summary>
    Details,

    /// <summary>Takes the title off Continue Watching.</summary>
    Dismiss,

    /// <summary>Marks an unwatched title as watched.</summary>
    MarkWatched,

    /// <summary>Marks a watched title as unwatched.</summary>
    MarkUnwatched,

    /// <summary>Removes the title from the Library.</summary>
    Remove,
}

/// <summary>
/// The context menu of a media card. Only a title in the Library or in
/// Continue Watching has one. The shell turns the entries into menu items.
/// </summary>
internal static class StremioMediaCardMenu
{
    /// <summary>
    /// The entries, in menu order. Empty, so no menu opens, when the title
    /// is in neither the Library nor Continue Watching. Like the official
    /// LibItem, Play is there only when this device has a last played
    /// stream for the title's video (core's LibraryItemDeepLinks.player).
    /// </summary>
    public static IReadOnlyList<StremioMediaCardMenuEntry> Build(
        bool inLibrary,
        bool inContinueWatching,
        bool watched,
        bool hasLastStream)
    {
        if (!inLibrary && !inContinueWatching)
            return [];

        var entries = new List<StremioMediaCardMenuEntry>();
        if (hasLastStream)
            entries.Add(StremioMediaCardMenuEntry.Play);
        entries.Add(StremioMediaCardMenuEntry.Details);
        if (inContinueWatching)
            entries.Add(StremioMediaCardMenuEntry.Dismiss);
        entries.Add(watched
            ? StremioMediaCardMenuEntry.MarkUnwatched
            : StremioMediaCardMenuEntry.MarkWatched);
        if (inLibrary)
            entries.Add(StremioMediaCardMenuEntry.Remove);
        return entries;
    }
}
