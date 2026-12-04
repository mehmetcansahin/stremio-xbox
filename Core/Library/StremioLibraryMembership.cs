using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using Stremio.Account;
using Stremio.Playback;

namespace Stremio.Library;

/// <summary>
/// Which titles are in the Library: the same-title rule, the add/remove
/// toggle with its account change, tombstone and Continue Watching card,
/// the account record a card shows and changes, and the in-library flag on
/// catalog cards.
/// Like the official library, this device keeps a record for every title
/// the account has one for: the Library's card, the Continue Watching card
/// of a temporary record in progress, or the title's tombstone, which holds
/// every other removed record: a title removed from the Library, or a
/// temporary record that is finished, dismissed or only marked.
/// </summary>
internal static class StremioLibraryMembership
{
    /// <summary>
    /// Whether two cards are the same title: the same type and id, ignoring
    /// case.
    /// </summary>
    public static bool SameMedia(
        IStremioAccountMediaCard left,
        IStremioAccountMediaCard right) =>
        string.Equals(left.Type, right.Type, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(left.Id, right.Id, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Adds <paramref name="card"/> to the top of <paramref name="library"/>,
    /// or removes the library's card for the same title, and returns the
    /// account change to push. Like the official AddToLibrary and
    /// RemoveFromLibrary, both keep the title's account record and its
    /// watch state; only the removed and temporary flags change, and the
    /// record is modified now.
    /// An add takes the record this device holds for the title (see
    /// <see cref="TakeAccountRecord"/>) and drops the title's tombstone. A
    /// title in progress then leads Continue Watching, which official orders
    /// by modification time.
    /// A removal leaves a tombstone, so the next sync does not bring the
    /// title back, and takes the title out of Continue Watching: a removed
    /// record is not temporary. A removal through another card object for
    /// the title clears the in-library flag on every card of the title.
    /// </summary>
    public static StremioLibraryItem Toggle<TCard>(
        IList<TCard> library,
        ObservableCollection<TCard> continueWatching,
        List<StremioLibraryItem> tombstones,
        TCard card,
        DateTimeOffset now)
        where TCard : class, IStremioAccountMediaCard
    {
        TCard? existing = library.FirstOrDefault(
            item => SameMedia(item, card));
        TCard? continueCard = continueWatching.FirstOrDefault(
            item => SameMedia(item, card));
        StremioLibraryItem accountChange;
        if (existing is null)
        {
            TakeAccountRecord(card, continueCard, tombstones, now);
            card.IsInLibrary = true;
            card.ModifiedAt = now;
            library.Insert(0, card);
            tombstones.RemoveAll(item => string.Equals(
                item.Id,
                card.Id,
                StringComparison.Ordinal));
            StremioContinueWatching.Update(continueWatching, card);
            if (continueCard is not null)
                continueCard.IsInLibrary = true;
            accountChange = StremioAccountLibrary.ToAccountLibraryItem(
                card,
                removed: false,
                temporary: false);
        }
        else
        {
            existing.ModifiedAt = now;
            accountChange = StremioAccountLibrary.ToAccountLibraryItem(
                existing,
                removed: true,
                temporary: false);
            tombstones.RemoveAll(item => string.Equals(
                item.Id,
                existing.Id,
                StringComparison.Ordinal));
            tombstones.Add(accountChange);
            library.Remove(existing);
            existing.IsInLibrary = false;
            card.IsInLibrary = false;
            if (continueCard is not null)
            {
                continueWatching.Remove(continueCard);
                continueCard.IsInLibrary = false;
            }
        }

        return accountChange;
    }

    /// <summary>
    /// Gives <paramref name="card"/>, a title not in the Library, the state
    /// of its account record, as the official AddToLibrary builds the item
    /// from the meta preview and the stored record. This device holds a
    /// temporary record in progress as the title's Continue Watching card
    /// and any other removed one as its tombstone; when it holds both, the
    /// one changed last wins, as a sync merges them. Without either the
    /// title is new to the account: it is created now, and last watched now
    /// unless the card was watched here already.
    /// </summary>
    private static void TakeAccountRecord<TCard>(
        TCard card,
        TCard? continueCard,
        IEnumerable<StremioLibraryItem> tombstones,
        DateTimeOffset now)
        where TCard : class, IStremioAccountMediaCard
    {
        if (NewerTombstone(tombstones, card, continueCard) is StremioLibraryItem tombstone)
        {
            StremioAccountLibrary.ApplyAccountState(tombstone, card);
        }
        else if (continueCard is not null)
        {
            StremioAccountLibrary.CopyAccountState(continueCard, card);
        }
        else
        {
            card.CreatedAt = now;
            card.LastWatched ??= now;
        }
    }

    /// <summary>
    /// Gives <paramref name="card"/> the state of the title's account record
    /// before the card's state is shown or changed: in the details, the card
    /// menu or the Discover preview. A Board, Discover or Search card has
    /// none of its own. The official meta details and watched actions read
    /// the item the library holds for the title whatever its flags, so the
    /// watched marks, the watched buttons, the menu's Play and where a source
    /// resumes follow that record.
    /// For a title in the Library it is the Library's card; otherwise it is
    /// the record an add takes (<see cref="TakeAccountRecord"/>): the
    /// tombstone when it changed after the Continue Watching card, else that
    /// card. The tombstone of a finished or dismissed title is its temporary
    /// record. A title with neither keeps the card's own state.
    /// </summary>
    public static void TakeTitleRecord<TCard>(
        IEnumerable<TCard> library,
        IEnumerable<TCard> continueWatching,
        IEnumerable<StremioLibraryItem> tombstones,
        TCard card)
        where TCard : class, IStremioAccountMediaCard
    {
        TCard? record = library.FirstOrDefault(item => SameMedia(item, card));
        if (record is null)
        {
            TCard? continueCard = continueWatching.FirstOrDefault(
                item => SameMedia(item, card));
            if (NewerTombstone(tombstones, card, continueCard) is StremioLibraryItem tombstone)
            {
                StremioAccountLibrary.ApplyAccountState(tombstone, card);
                return;
            }
            record = continueCard;
        }

        if (record is not null && !ReferenceEquals(record, card))
            StremioAccountLibrary.CopyAccountState(record, card);
    }

    /// <summary>
    /// A watched action changed the state of <paramref name="card"/>: the
    /// details' watched button, episode or season marks, Mark watched or
    /// Dismiss in the card menu, or Mark watched in the Discover preview.
    /// Like the official UpdateLibraryItem, the title's account record (the
    /// one <see cref="TakeTitleRecord"/> takes) gets the new state and keeps
    /// its removed and temporary flags. Returns the account change to push.
    /// In the Library, the Library's card takes the state. A record removed
    /// from the Library replaces its tombstone and stays out of Continue
    /// Watching. Any other record is temporary: Continue Watching follows
    /// its progress, and its tombstone holds it outside Continue Watching,
    /// so a finished, dismissed or marked title keeps it after a restart
    /// without joining the Library or Continue Watching.
    /// </summary>
    public static StremioLibraryItem UpdateTitleRecord<TCard>(
        IList<TCard> library,
        ObservableCollection<TCard> continueWatching,
        List<StremioLibraryItem> tombstones,
        TCard card)
        where TCard : class, IStremioAccountMediaCard
    {
        TCard? libraryCard = library.FirstOrDefault(item => SameMedia(item, card));
        TCard? continueCard = continueWatching.FirstOrDefault(
            item => SameMedia(item, card));
        if (libraryCard is null &&
            NewerTombstone(tombstones, card, continueCard) is { Temporary: false })
        {
            StremioLibraryItem removedRecord = StremioAccountLibrary.ToAccountLibraryItem(
                card,
                removed: true,
                temporary: false);
            tombstones.RemoveAll(item => string.Equals(
                item.Id,
                card.Id,
                StringComparison.Ordinal));
            tombstones.Add(removedRecord);
            return removedRecord;
        }

        if (libraryCard is not null && !ReferenceEquals(libraryCard, card))
            StremioAccountLibrary.CopyAccountState(card, libraryCard);
        StremioContinueWatching.Update(continueWatching, card);
        StremioLibraryItem accountChange = StremioAccountLibrary.ToAccountLibraryItem(
            card,
            removed: libraryCard is null,
            temporary: libraryCard is null);
        if (libraryCard is null)
            HoldTemporaryRecord(continueWatching, tombstones, card, accountChange);
        return accountChange;
    }

    /// <summary>
    /// <paramref name="card"/> is playing, and playback changed its state:
    /// a source started, its place was saved, or it played to its end. The
    /// official player makes a played removed record temporary, and the
    /// official library keeps a temporary record whatever its progress. So
    /// the played card is the title's record now: in the Library, the
    /// Library's card, which the shell keeps in step; else the Continue
    /// Watching card while in progress; else the title's tombstone, as a
    /// temporary record (a finished title, or a watched one played again).
    /// Returns whether the tombstones changed.
    /// </summary>
    public static bool KeepPlayedRecord<TCard>(
        IEnumerable<TCard> library,
        IEnumerable<TCard> continueWatching,
        List<StremioLibraryItem> tombstones,
        TCard card)
        where TCard : class, IStremioAccountMediaCard
    {
        if (library.Any(item => SameMedia(item, card)))
            return RemoveTombstone(tombstones, card);
        return HoldTemporaryRecord(
            continueWatching,
            tombstones,
            card,
            StremioAccountLibrary.ToAccountLibraryItem(
                card,
                removed: true,
                temporary: true));
    }

    /// <summary>
    /// <paramref name="record"/> is the temporary record of
    /// <paramref name="card"/>'s title, outside the Library. Continue
    /// Watching holds it while the title is there; otherwise it replaces
    /// the title's tombstone. Any older tombstone of the title goes either
    /// way. Returns whether the tombstones changed.
    /// </summary>
    private static bool HoldTemporaryRecord<TCard>(
        IEnumerable<TCard> continueWatching,
        List<StremioLibraryItem> tombstones,
        TCard card,
        StremioLibraryItem record)
        where TCard : class, IStremioAccountMediaCard
    {
        bool removed = RemoveTombstone(tombstones, card);
        if (continueWatching.Any(item => SameMedia(item, card)))
            return removed;
        tombstones.Add(record);
        return true;
    }

    private static bool RemoveTombstone(
        List<StremioLibraryItem> tombstones,
        IStremioAccountMediaCard card) =>
        tombstones.RemoveAll(item => string.Equals(
            item.Id,
            card.Id,
            StringComparison.Ordinal)) > 0;

    /// <summary>
    /// The tombstone of <paramref name="card"/>'s title when it is the
    /// removed record this device holds for a title outside the Library:
    /// it changed after the title's Continue Watching card, as a sync keeps
    /// the record changed last and the Continue Watching card on a tie. It
    /// may be temporary (<see cref="StremioLibraryItem.Temporary"/>).
    /// </summary>
    private static StremioLibraryItem? NewerTombstone(
        IEnumerable<StremioLibraryItem> tombstones,
        IStremioAccountMediaCard card,
        IStremioAccountMediaCard? continueCard)
    {
        StremioLibraryItem? tombstone = tombstones.FirstOrDefault(item => string.Equals(
            item.Id,
            card.Id,
            StringComparison.Ordinal));
        return tombstone is not null &&
            (continueCard is null || tombstone.ModifiedAt > continueCard.ModifiedAt)
            ? tombstone
            : null;
    }

    /// <summary>
    /// Sets each card's in-library flag from <paramref name="library"/>.
    /// </summary>
    public static void SynchronizeFlags<TCard>(
        IEnumerable<TCard> cards,
        IEnumerable<TCard> library)
        where TCard : IStremioAccountMediaCard
    {
        foreach (TCard card in cards)
            card.IsInLibrary = library.Any(item => SameMedia(item, card));
    }
}
