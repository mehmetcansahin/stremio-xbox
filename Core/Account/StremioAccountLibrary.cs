using System;
using System.Collections.Generic;
using System.Linq;
using Stremio.Addons;
using Stremio.Playback;

namespace Stremio.Account;

/// <summary>
/// The fields of a media card that account sync reads and writes. The
/// shell's StremioMediaCard implements it.
/// </summary>
internal interface IStremioAccountMediaCard
{
    AddonMetaPreview Metadata { get; }

    string Id { get; }

    string Type { get; }

    string Name { get; }

    double Progress { get; set; }

    string ResumeVideoId { get; set; }

    TimeSpan ResumePosition { get; set; }

    TimeSpan ResumeDuration { get; set; }

    /// <summary>
    /// Core's time_watched: how long the record's video
    /// (<see cref="ResumeVideoId"/>) has played. It restarts when the record
    /// moves to another video.
    /// </summary>
    TimeSpan TimeWatched { get; set; }

    TimeSpan OverallTimeWatched { get; set; }

    int TimesWatched { get; set; }

    /// <summary>
    /// Core's flagged_watched: the record's video (<see cref="ResumeVideoId"/>)
    /// already counted its watch, so playing it again counts none until the
    /// record moves to another video.
    /// </summary>
    bool FlaggedWatched { get; set; }

    bool NoNotifications { get; set; }

    DateTimeOffset? LastWatched { get; set; }

    int NotificationCount { get; set; }

    string WatchedField { get; set; }

    string BehaviorHintsJson { get; set; }

    DateTimeOffset CreatedAt { get; set; }

    DateTimeOffset ModifiedAt { get; set; }

    bool IsInLibrary { get; set; }
}

/// <summary>
/// Converts between media cards and account library items, and rebuilds
/// the local Library, Continue Watching and tombstones from a merged
/// account library. The tombstones are the removed items outside Continue
/// Watching: titles removed from the Library, and temporary items (played
/// or marked, never added) that are not in progress.
/// </summary>
internal static class StremioAccountLibrary
{
    public static IReadOnlyList<StremioLibraryItem> BuildLocalAccountLibrary<TCard>(
        IEnumerable<TCard> libraryItems,
        IEnumerable<TCard> continueWatchingItems,
        IEnumerable<StremioLibraryItem> libraryTombstones,
        Func<TCard, TCard, bool> sameMedia)
        where TCard : IStremioAccountMediaCard
    {
        var items = new List<StremioLibraryItem>();
        foreach (TCard card in libraryItems)
        {
            items.Add(ToAccountLibraryItem(
                card,
                removed: false,
                temporary: false));
        }
        foreach (TCard card in continueWatchingItems)
        {
            if (libraryItems.Any(item => sameMedia(item, card)))
                continue;
            items.Add(ToAccountLibraryItem(
                card,
                removed: true,
                temporary: true));
        }
        items.AddRange(libraryTombstones);
        return items;
    }

    public static void ApplyAccountLibrary<TCard>(
        IReadOnlyList<StremioLibraryItem> items,
        IList<TCard> libraryItems,
        IList<TCard> continueWatchingItems,
        IList<StremioLibraryItem> libraryTombstones,
        Func<AddonMetaPreview, TCard> createCard)
        where TCard : class, IStremioAccountMediaCard
    {
        TCard[] existingCards = libraryItems
            .Concat(continueWatchingItems)
            .GroupBy(card => card.Id, StringComparer.Ordinal)
            .Select(group => group.First())
            .ToArray();
        libraryItems.Clear();
        continueWatchingItems.Clear();
        libraryTombstones.Clear();
        foreach (StremioLibraryItem item in items.OrderByDescending(item => item.ModifiedAt))
        {
            TCard card = existingCards.FirstOrDefault(candidate =>
                    string.Equals(candidate.Id, item.Id, StringComparison.Ordinal) &&
                    string.Equals(candidate.Type, item.Type, StringComparison.OrdinalIgnoreCase))
                ?? createCard(CreateAccountLibraryMetadata(item));
            ApplyAccountState(item, card);
            bool continueWatching =
                PlaybackProgressPolicy.ShouldContinueWatching(card.Progress) &&
                (!item.Removed || item.Temporary);
            if (!item.Removed && !item.Temporary)
            {
                card.IsInLibrary = true;
                libraryItems.Add(card);
            }
            else
            {
                card.IsInLibrary = false;
                // Official keeps every removed item. Continue Watching
                // holds a temporary one in progress; the tombstones hold
                // the rest, a finished or dismissed temporary one too.
                if (item.Removed && !continueWatching)
                    libraryTombstones.Add(item);
            }

            if (continueWatching)
                continueWatchingItems.Add(card);
        }
    }

    public static AddonMetaPreview CreateAccountLibraryMetadata(StremioLibraryItem item)
    {
        return new AddonMetaPreview(
            item.Id,
            item.Type,
            item.Name,
            item.PosterUri,
            null,
            null,
            "",
            "",
            "",
            null,
            []);
    }

    public static void ApplyAccountState(
        StremioLibraryItem item,
        IStremioAccountMediaCard card)
    {
        card.Progress = item.State.Progress;
        card.ResumeVideoId = item.State.VideoId;
        card.ResumePosition = TimeSpan.FromMilliseconds(item.State.TimeOffset);
        card.ResumeDuration = TimeSpan.FromMilliseconds(item.State.Duration);
        card.TimeWatched = TimeSpan.FromMilliseconds(item.State.TimeWatched);
        card.OverallTimeWatched = TimeSpan.FromMilliseconds(
            item.State.OverallTimeWatched);
        card.TimesWatched = item.State.TimesWatched;
        card.FlaggedWatched = item.State.FlaggedWatched > 0;
        card.NoNotifications = item.State.NoNotifications;
        card.LastWatched = item.State.LastWatched;
        card.WatchedField = item.State.Watched;
        card.BehaviorHintsJson = item.BehaviorHintsJson;
        card.CreatedAt = item.CreatedAt ?? item.ModifiedAt;
        card.ModifiedAt = item.ModifiedAt;
    }

    public static void CopyAccountState(
        IStremioAccountMediaCard source,
        IStremioAccountMediaCard target)
    {
        target.Progress = source.Progress;
        target.ResumeVideoId = source.ResumeVideoId;
        target.ResumePosition = source.ResumePosition;
        target.ResumeDuration = source.ResumeDuration;
        target.TimeWatched = source.TimeWatched;
        target.OverallTimeWatched = source.OverallTimeWatched;
        target.TimesWatched = source.TimesWatched;
        target.FlaggedWatched = source.FlaggedWatched;
        target.NoNotifications = source.NoNotifications;
        target.LastWatched = source.LastWatched;
        target.NotificationCount = source.NotificationCount;
        target.WatchedField = source.WatchedField;
        target.BehaviorHintsJson = source.BehaviorHintsJson;
        target.CreatedAt = source.CreatedAt;
        target.ModifiedAt = source.ModifiedAt;
    }

    public static StremioLibraryItem ToAccountLibraryItem(
        IStremioAccountMediaCard card,
        bool removed,
        bool temporary)
    {
        long duration = Math.Max(0, (long)card.ResumeDuration.TotalMilliseconds);
        long offset = Math.Max(0, (long)card.ResumePosition.TotalMilliseconds);
        // The card's own count: playback counts a watch as core's player
        // does, and Mark unwatched clears it whatever the progress.
        int timesWatched = card.TimesWatched;
        return new StremioLibraryItem(
            card.Id,
            card.Name,
            card.Type,
            card.Metadata.PosterUri,
            "poster",
            removed,
            temporary,
            card.CreatedAt,
            card.ModifiedAt,
            new StremioLibraryItemState(
                card.LastWatched,
                Math.Max(0, (long)card.TimeWatched.TotalMilliseconds),
                offset,
                Math.Max(0, (long)card.OverallTimeWatched.TotalMilliseconds),
                timesWatched,
                // The card's own flag, which playback keeps as core's player
                // does, not one made up from the count.
                card.FlaggedWatched ? 1 : 0,
                duration,
                card.ResumeVideoId,
                card.WatchedField,
                card.NoNotifications),
            card.BehaviorHintsJson);
    }
}
