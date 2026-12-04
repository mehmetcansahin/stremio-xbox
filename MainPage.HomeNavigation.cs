using System;
using System.Collections.Generic;
using System.Linq;
using Stremio.Navigation;
using Stremio.Presentation;
using Windows.Foundation;
using Windows.UI.Core;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Controls.Primitives;
using Windows.UI.Xaml.Input;

namespace Stremio;

public sealed partial class MainPage
{
    // A Board row's See All sits above the row's right end. Projection XY
    // focus went from the card under it to the row above whenever that row
    // had a card there, so See All was only reachable under a shorter row
    // (QA 484). Up from the row's last card on screen goes to See All, as on
    // the official web Board, and Down from See All goes back to that card.
    // Up from every other card, Left/Right and Up from See All stay native.
    private bool TryMoveHomeCatalogRowFocus(DependencyObject? source, FocusNavigationDirection direction)
    {
        if (direction is not (FocusNavigationDirection.Up or FocusNavigationDirection.Down) ||
            !IsDescendantOf(source, HomeCatalogRowsControl))
            return false;
        return direction == FocusNavigationDirection.Up
            ? TryFocusHomeCatalogSeeAll(source)
            : TryLeaveHomeCatalogSeeAll(source);
    }

    private bool TryFocusHomeCatalogSeeAll(DependencyObject? source)
    {
        // Under NativeAOT the card container projects as SelectorItem, not
        // ListViewItem.
        if (FindVisualAncestor<SelectorItem>(source) is not SelectorItem container ||
            FindVisualAncestor<Button>(source) is not Button { DataContext: StremioMediaCard } card ||
            FindVisualAncestor<ListView>(container) is not ListView list ||
            HomeCatalogSeeAllButton(list) is not Button seeAll)
            return false;
        int current = list.IndexFromContainer(container);
        (double left, double right) = HomeCatalogRowVisibleSpan(list);
        List<HomeCatalogCardSpan> cards = HomeCatalogCardSpans(list);
        if (current < 0 || !HomeCatalogSeeAllFocusPolicy.UpReachesSeeAll(cards, current, left, right))
            return false;
        bool focused = seeAll.Focus(FocusState.Keyboard);
        TraceHomeCatalogFocus($"Up from card {current + 1} of {list.Items.Count} " +
            $"(last on screen {HomeCatalogSeeAllFocusPolicy.LastCardOnScreen(cards, left, right) + 1}): See All {focused}");
        if (!focused)
            return false;
        // What a directional move does: the card left is the Board position
        // Back returns to from the Discover page See All opens, and a pending
        // route entry focus no longer takes focus back to a card.
        ObserveShellContentFocus(card);
        pendingRouteEntryFocus = null;
        return true;
    }

    private bool TryLeaveHomeCatalogSeeAll(DependencyObject? source)
    {
        if (FindVisualAncestor<Button>(source) is not Button { Parent: Grid { Parent: StackPanel row } } seeAll ||
            row.Children.OfType<ListView>().FirstOrDefault() is not ListView list ||
            !ReferenceEquals(HomeCatalogSeeAllButton(list), seeAll))
            return false;
        (double left, double right) = HomeCatalogRowVisibleSpan(list);
        int target = HomeCatalogSeeAllFocusPolicy.LastCardOnScreen(HomeCatalogCardSpans(list), left, right);
        Button? card = target >= 0 && list.ContainerFromIndex(target) is DependencyObject container
            ? FindVisualDescendant<Button>(container)
            : null;
        bool focused = card?.Focus(FocusState.Keyboard) == true;
        TraceHomeCatalogFocus($"Down from See All: card {target + 1} of {list.Items.Count} {focused}");
        if (!focused)
            return false;
        ObserveShellContentFocus(card);
        pendingRouteEntryFocus = null;
        return true;
    }

    // The Continue Watching card a card menu action was chosen on, and its
    // index in the row then.
    private (StremioMediaCard Card, int Index)? pendingContinueWatchingMenuFocus;

    private void ArmContinueWatchingMenuFocus(StremioMediaCard card)
    {
        int index = ContinueWatchingItems.IndexOf(card);
        pendingContinueWatchingMenuFocus = index >= 0 ? (card, index) : null;
    }

    // Once per retained card menu (MainPage.Flyouts.cs). Dismiss and Remove
    // take the focused card out of Continue Watching while its menu closes,
    // and Mark watched/unwatched moves it first (the record changed last),
    // so the Popup hands focus back to a card that has left the tree. XAML
    // then moved focus to the next tab stop after the row's ListView, the
    // first catalog row's See All (QA 496). Remove and Mark watched refill
    // the Library page the same way (MainPage.Library.cs).
    // Closed is raised after that hand-back, so focus is placed from there,
    // as for the profile menu. The menu item's Click arms it; the check runs
    // on the dispatcher so it never depends on whether Click or Closed came
    // first.
    private void AttachMediaCardMenuLifetime(MenuFlyout flyout) =>
        flyout.Closed += (_, _) =>
            _ = Dispatcher.RunAsync(CoreDispatcherPriority.Low, KeepFocusAfterMediaCardMenu);

    // The card menu shown last and the card it was opened on. Each opening
    // sets it before the menu shows; only that menu's items can have focus.
    private (MenuFlyout Menu, Control Card)? mediaCardMenuOpener;

    // A menu item's Click runs before its menu hides, so Play and Details
    // open the details while an item of the card menu has focus. The card
    // the menu was opened on stands for that focus: the key Back keeps and
    // the copy it returns to. A key read from the item names the title at
    // best, and the copy last remembered for it can be in another row: the
    // catalog row the details were opened from earlier, not the Continue
    // Watching card reached with arrow keys inside its row, which carry no
    // direction (QA 531).
    private object? FocusBehindMediaCardMenu(object? focused) =>
        focused is MenuFlyoutItem item &&
        mediaCardMenuOpener is (MenuFlyout menu, Control card) &&
        menu.Items.Contains(item)
            ? card
            : focused;

    private void KeepFocusAfterMediaCardMenu()
    {
        KeepFocusInContinueWatchingRow();
        KeepFocusInLibraryGrid();
    }

    private void KeepFocusInContinueWatchingRow()
    {
        if (pendingContinueWatchingMenuFocus is not (StremioMediaCard card, int index))
            return;
        pendingContinueWatchingMenuFocus = null;
        // Play and Details open the details over the Board and focus them.
        if (currentShellView != ShellView.Home || mediaDetailsOverlayOpen)
            return;
        StremioMediaCard? shown = ContinueWatchingItems.FirstOrDefault(
            item => SameMedia(item, card));
        int newIndex = shown is null ? -1 : ContinueWatchingItems.IndexOf(shown);
        // A card still in its place keeps the focus the Popup handed back.
        if (newIndex == index)
            return;
        int target = CardMenuFocusPolicy.CardAfterChange(index, newIndex, ContinueWatchingItems.Count);
        // An emptied row is hidden, so the Board's first card is the next
        // row's first card.
        Control? next = target >= 0
            ? FocusableItemControl(ContinueWatchingList, target)
            : DefaultFocusControl(ShellView.Home);
        bool focused = next?.Focus(FocusState.Keyboard) == true;
        string placed = target >= 0
            ? $"card {target + 1} of {ContinueWatchingItems.Count}"
            : "the next row's first card";
        string change = newIndex >= 0 ? "moved" : "left";
        TraceHomeCatalogFocus($"Continue Watching card {index + 1} {change}: {placed} {focused}");
        if (!focused)
            return;
        // Focus from code has no direction: the card is the Board position
        // LT/RT and Back return to, not the card that left or See All.
        ObserveShellContentFocus(next);
        pendingRouteEntryFocus = null;
    }

    // Both row templates put See All in the heading Grid above the ListView.
    private static Button? HomeCatalogSeeAllButton(ListView list) =>
        list.Parent is StackPanel row &&
        row.Children.OfType<Grid>().FirstOrDefault() is Grid heading
            ? heading.Children.OfType<Button>().FirstOrDefault()
            : null;

    // Where the row's cards can be seen: its viewport, inside the TV safe
    // area that BringFocusIntoSafeViewport scrolls a focused card into.
    private (double Left, double Right) HomeCatalogRowVisibleSpan(ListView list)
    {
        Rect bounds = list.TransformToVisual(ApplicationShell)
            .TransformBounds(new Rect(0, 0, list.ActualWidth, list.ActualHeight));
        ShellInsets safe = shellLayout is { IsTelevision: true } m ? m.SafeInsets : default;
        return (Math.Max(bounds.Left, safe.Left),
            Math.Min(bounds.Right, ApplicationShell.ActualWidth - safe.Right));
    }

    // Only realized cards: the list does not realize cards far off screen.
    private List<HomeCatalogCardSpan> HomeCatalogCardSpans(ListView list)
    {
        var cards = new List<HomeCatalogCardSpan>();
        for (int index = 0; index < list.Items.Count; index++)
        {
            if (list.ContainerFromIndex(index) is not DependencyObject container ||
                FindVisualDescendant<Button>(container) is not Button { ActualWidth: > 0 } card)
                continue;
            Rect bounds = card.TransformToVisual(ApplicationShell)
                .TransformBounds(new Rect(0, 0, card.ActualWidth, card.ActualHeight));
            cards.Add(new HomeCatalogCardSpan(index, bounds.Left, bounds.Right));
        }
        return cards;
    }

    [System.Diagnostics.Conditional("STREMIO_QA_CHANNEL")]
    private static void TraceHomeCatalogFocus(string message)
    {
#if STREMIO_QA_CHANNEL
        QaDiagnostics.RecordTrace("Board focus: " + message);
#endif
    }
}
