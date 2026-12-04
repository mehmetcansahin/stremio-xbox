using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using Stremio.Account;
using Stremio.Library;

namespace Stremio.Playback;

/// <summary>
/// The Continue Watching row: the last played title first, and only titles
/// whose progress keeps them there (started, not finished).
/// </summary>
internal static class StremioContinueWatching
{
    /// <summary>
    /// <paramref name="card"/> was played or changed. While its progress
    /// keeps it in Continue Watching it goes first: a new title is inserted,
    /// and the row's card for the same title takes its state and moves up.
    /// Otherwise the row's card for the title leaves.
    /// </summary>
    public static void Update<TCard>(ObservableCollection<TCard> items, TCard card)
        where TCard : class, IStremioAccountMediaCard
    {
        TCard? existing = items.FirstOrDefault(
            item => StremioLibraryMembership.SameMedia(item, card));
        if (PlaybackProgressPolicy.ShouldContinueWatching(card.Progress))
        {
            if (existing is null)
            {
                items.Insert(0, card);
            }
            else
            {
                StremioAccountLibrary.CopyAccountState(card, existing);
                int index = items.IndexOf(existing);
                if (index > 0)
                    items.Move(index, 0);
            }
        }
        else if (existing is not null)
        {
            items.Remove(existing);
        }
    }

    /// <summary>
    /// The video whose sources the details open on from the row's card, or
    /// null when they open as from any other card. Core's
    /// LibraryItemDeepLinks.meta_details_streams names the record's video
    /// while it has a resume point (time_offset &gt; 0), and stremio-web's
    /// Continue Watching card and its Details entry open that link first;
    /// the Library page's card opens meta_details_videos first.
    /// </summary>
    public static string? SourcesVideoId(IStremioAccountMediaCard card) =>
        card.ResumePosition > TimeSpan.Zero && !string.IsNullOrWhiteSpace(card.ResumeVideoId)
            ? card.ResumeVideoId
            : null;

    /// <summary>
    /// A saved entry at startup, in saved order. It is added only while its
    /// progress keeps it in Continue Watching: as the Library's card for the
    /// title (<paramref name="libraryCardFor"/>) with the saved state when
    /// there is one, so both show the same card, else as itself.
    /// </summary>
    public static void Restore<TCard>(
        IList<TCard> items,
        TCard card,
        Func<TCard, TCard?> libraryCardFor)
        where TCard : class, IStremioAccountMediaCard
    {
        if (!PlaybackProgressPolicy.ShouldContinueWatching(card.Progress))
            return;
        TCard? libraryCard = libraryCardFor(card);
        if (libraryCard is not null)
        {
            StremioAccountLibrary.CopyAccountState(card, libraryCard);
            items.Add(libraryCard);
        }
        else
        {
            items.Add(card);
        }
    }
}
