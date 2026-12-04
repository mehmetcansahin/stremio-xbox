using System.Collections.Generic;

namespace Stremio.Navigation;

/// <summary>Where a realized Board card sits across the screen, by its item index in the row.</summary>
internal readonly record struct HomeCatalogCardSpan(int Index, double Left, double Right);

/// <summary>
/// Up/Down between a Board row's cards and its See All button, which sits
/// above the row's right end. Xbox projection focus prefers a card in the
/// row above whenever one overlaps the focused card, so Up reached See All
/// only where the row above had no card there (QA 484). The official web
/// Board picks the nearest element, which from the row's last card is See
/// All. Its rows show every card, so a row that scrolls uses the last card
/// on screen instead.
/// </summary>
internal static class HomeCatalogSeeAllFocusPolicy
{
    // Layout rounding can leave a card a fraction of a pixel past the edge.
    private const double Tolerance = 0.5;

    /// <summary>
    /// The index of the row's last card wholly inside
    /// [<paramref name="visibleLeft"/>, <paramref name="visibleRight"/>], or
    /// -1 when none is. Down from See All focuses it.
    /// </summary>
    public static int LastCardOnScreen(IReadOnlyList<HomeCatalogCardSpan> cards, double visibleLeft, double visibleRight)
    {
        int last = -1;
        foreach (HomeCatalogCardSpan card in cards)
        {
            if (card.Index > last &&
                card.Left >= visibleLeft - Tolerance &&
                card.Right <= visibleRight + Tolerance)
            {
                last = card.Index;
            }
        }
        return last;
    }

    /// <summary>
    /// Whether Up from the card at <paramref name="current"/> goes to See All:
    /// no card after it is wholly on screen. That is the last card on screen
    /// (under See All once the row has scrolled to it), a short row's last
    /// card, and a card just moved to that the row has not scrolled in yet.
    /// Up from any other card keeps going to the row above.
    /// </summary>
    public static bool UpReachesSeeAll(IReadOnlyList<HomeCatalogCardSpan> cards, int current, double visibleLeft, double visibleRight) =>
        LastCardOnScreen(cards, visibleLeft, visibleRight) <= current;
}
