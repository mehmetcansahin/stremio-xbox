using System;

namespace Stremio.Navigation;

/// <summary>
/// Where focus goes when a card menu action takes the focused card out of
/// its list or moves it: Dismiss and Mark watched on the Board's Continue
/// Watching row, Remove and Mark watched on the Library page. The menu's
/// Popup hands focus back to a card that has left; XAML then moved focus to
/// the next tab stop after the list, the first catalog row's See All on the
/// Board (QA 496). Focus stays in the list instead.
/// </summary>
internal static class CardMenuFocusPolicy
{
    /// <summary>
    /// The index of the card to focus once the card at
    /// <paramref name="removedIndex"/> has left a list that now holds
    /// <paramref name="remainingCount"/> cards: the next card, which now has
    /// the removed card's index, or the new last card when the removed one
    /// was last. -1 when the list is empty: the Board hides an emptied row
    /// and focus goes to the next Board row; the Library page keeps only its
    /// filters.
    /// </summary>
    public static int CardAfterRemoval(int removedIndex, int remainingCount) =>
        remainingCount <= 0 ? -1 : Math.Clamp(removedIndex, 0, remainingCount - 1);

    /// <summary>
    /// The index of the card to focus once a card menu action has changed a
    /// list that now holds <paramref name="count"/> cards, for a card that
    /// was at <paramref name="index"/> and is now at
    /// <paramref name="newIndex"/>, or -1 when it has left. A card the list
    /// still shows keeps focus where it is now (Mark watched re-sorts the
    /// Library's Most Watched order); a card that left gives focus to the
    /// card <see cref="CardAfterRemoval"/> picks.
    /// </summary>
    public static int CardAfterChange(int index, int newIndex, int count) =>
        newIndex >= 0 && newIndex < count ? newIndex : CardAfterRemoval(index, count);
}
