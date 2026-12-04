using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Stremio.Addons;
using Stremio.Catalog;
using Stremio.Lifecycle;
using Stremio.Playback;
using Stremio.Presentation;
using Stremio.Search;
using Windows.System;
using Windows.UI;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Automation;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Media;

namespace Stremio
{
    public sealed partial class MainPage
    {
        private readonly StremioLocalSearchFeed localSearchFeed =
            new(ShellHttpTransport, AppendRuntimeDiagnosticAsync);
        private StremioSearchHistory searchHistory = new();
        private int searchSuggestionGeneration;
        private bool suppressSearchMenu;
        // The Search route's query while another route shows an empty box.
        private string searchRouteQuery = string.Empty;
        // A route change set the box's text; its TextChanged must not open the menu.
        private bool searchTextSetByRoute;

        public ObservableCollection<StremioMediaCard> SearchResultItems { get; } = new();

        private async void SearchButton_Click(object sender, RoutedEventArgs e)
        {
            suppressSearchMenu = false;
            if (!string.IsNullOrWhiteSpace(SearchTextBox.Text))
            {
                SearchTextBox.Text = string.Empty;
                await RestoreHomeCatalogsAsync();
                SearchTextBox.Focus(FocusState.Programmatic);
                return;
            }

            SearchTextBox.Focus(FocusState.Programmatic);
            ShowSearchMenu();
        }

        private async void SearchTextBox_KeyDown(object sender, KeyRoutedEventArgs e)
        {
            if (e.Key == VirtualKey.Down &&
                SearchSuggestionsPanel.Visibility == Visibility.Visible)
            {
                Button? firstSuggestion = SearchSuggestionsItemsPanel.Children
                    .OfType<Button>()
                    .FirstOrDefault(button => button.Tag is string);
                if (firstSuggestion is not null)
                {
                    e.Handled = true;
                    TryFocusControl(firstSuggestion);
                    return;
                }
            }

            if (e.Key != VirtualKey.Enter)
            {
                suppressSearchMenu = false;
                return;
            }
            e.Handled = true;
            await RunSearchAsync();
        }

        private void SearchTextBox_GotFocus(object sender, RoutedEventArgs e)
        {
            SearchContainer.BorderBrush = new SolidColorBrush(Colors.White);
            ShowSearchMenu();
        }

        private async void SearchTextBox_LostFocus(object sender, RoutedEventArgs e)
        {
            SearchContainer.BorderBrush = CreateShellBrush(0x1F, 0xFF, 0xFF, 0xFF);
            await Task.Delay(TimeSpan.FromMilliseconds(120));
            CloseSearchMenuUnlessKept(
                FocusManager.GetFocusedElement(),
                routeChanged: false,
                "search box lost focus");
        }

        // Every focus change, not only the box's LostFocus: on 544, B from
        // the box went back to the Library and focused a card there, and the
        // menu stayed open over it (wave 28).
        private void SearchMenuFocus_GotFocus(object? sender, FocusManagerGotFocusEventArgs e) =>
            CloseSearchMenuUnlessKept(e.NewFocusedElement, routeChanged: false, "focus moved");

        // The menu belongs to the search box on the shown route (Core
        // StremioSearchMenu.StaysOpen): focus anywhere else, or another
        // route, closes it and drops a suggestion refresh still waiting.
        private void CloseSearchMenuUnlessKept(object? focused, bool routeChanged, string reason)
        {
            if (StremioSearchMenu.StaysOpen(SearchMenuFocus(focused), routeChanged))
                return;
            searchSuggestionGeneration++;
            if (SearchSuggestionsPanel.Visibility != Visibility.Visible)
                return;
            HideSearchMenu();
            TraceSearchMenu($"closed: {reason}, focus {focused?.GetType().Name ?? "none"}");
        }

        private StremioSearchMenuFocus SearchMenuFocus(object? focused) => focused switch
        {
            not DependencyObject => StremioSearchMenuFocus.None,
            DependencyObject element when IsDescendantOf(element, SearchTextBox) =>
                StremioSearchMenuFocus.SearchBox,
            DependencyObject element when IsDescendantOf(element, SearchSuggestionsPanel) =>
                StremioSearchMenuFocus.Menu,
            _ => StremioSearchMenuFocus.Elsewhere,
        };

        [System.Diagnostics.Conditional("STREMIO_QA_CHANNEL")]
        private static void TraceSearchMenu(string message)
        {
#if STREMIO_QA_CHANNEL
            QaDiagnostics.RecordTrace("Search menu: " + message);
#endif
        }

        private void SearchTextBox_PointerPressed(
            object sender,
            PointerRoutedEventArgs e)
        {
            if (!IsPointerInputActive())
                return;

            suppressSearchMenu = false;
            ShowSearchMenu();
        }

        private async void SearchTextBox_TextChanged(
            object sender,
            TextChangedEventArgs e)
        {
            string query = StremioSearchInput.Normalize(SearchTextBox.Text);
            bool hasQuery = query.Length > 0;
            if (hasQuery)
                EnsureLocalSearchIndexStarted();
            SearchActionGlyph.Visibility = hasQuery ? Visibility.Collapsed : Visibility.Visible;
            SearchClearGlyph.Visibility = hasQuery ? Visibility.Visible : Visibility.Collapsed;
            AutomationProperties.SetName(
                SearchActionButton,
                hasQuery
                    ? Localized("ClearSearch", "Clear search")
                    : Localized("Search", "Search"));
            if (searchTextSetByRoute)
            {
                searchTextSetByRoute = false;
                return;
            }
            // Direct media, magnet, and stremio:// inputs are commands rather
            // than autocomplete queries. Close the inline suggestion panel as
            // soon as a pasted command becomes complete so Enter starts it.
            if (IsDirectSearchRoute(query))
            {
                suppressSearchMenu = true;
                searchSuggestionGeneration++;
                HideSearchMenu();
                return;
            }

            int generation = ++searchSuggestionGeneration;
            await Task.Delay(TimeSpan.FromMilliseconds(250));
            if (generation != searchSuggestionGeneration ||
                suppressSearchMenu ||
                SearchTextBox.FocusState == FocusState.Unfocused)
            {
                return;
            }
            ShowSearchMenu();
        }

        // stremio-web shows the query in the search bar on its Search route only (MainNavBars
        // passes `query` there). The header box here outlives the route, so leaving Search parks
        // the query and empties the box (QA 567: "Dune" stayed over Board and Settings), and
        // Back to Search brings it back. A new search enters Search with its own text.
        private void SyncSearchBoxWithRoute(ShellView view)
        {
            if (currentShellView == ShellView.Search)
                searchRouteQuery = SearchTextBox.Text;
            string text = view != ShellView.Search ? string.Empty :
                SearchTextBox.Text.Length > 0 ? SearchTextBox.Text : searchRouteQuery;
            if (SearchTextBox.Text == text)
                return;
            searchTextSetByRoute = true;
            SearchTextBox.Text = text;
        }

        private static bool IsDirectSearchRoute(string input)
        {
#if STREMIO_QA_CHANNEL
            if (StremioDevelopmentPlaybackFixture.TryResolve(
                    input,
                    DesktopDevelopmentMode.IsEnabled,
                    out _))
            {
                return true;
            }
#endif

            return StremioSearchInput.IsDirectRoute(
                input,
                StremioProtocolChannel.AllowsQaProtocol);
        }

        private void EnsureLocalSearchIndexStarted()
        {
            if (shellCancellation is null)
                return;

            _ = localSearchFeed.EnsureStarted(shellCancellation.Token);
        }

        private void ShowSearchMenu(
            [System.Runtime.CompilerServices.CallerMemberName] string caller = "")
        {
            if (suppressSearchMenu)
                return;

            IReadOnlyList<StremioSearchMenuEntry> entries = StremioSearchMenu.Build(
                searchHistory,
                localSearchFeed.Index,
                StremioSearchInput.Normalize(SearchTextBox.Text),
                suggestionsFirst: shellLayout?.IsTelevision == true);
            if (entries.Count == 0)
            {
                HideSearchMenu();
                return;
            }

            SearchSuggestionsItemsPanel.Children.Clear();
            bool firstButton = true;
            foreach (StremioSearchMenuEntry entry in entries)
            {
                UIElement item = CreateSearchMenuItem(entry);
                if (firstButton && item is Button button)
                {
                    // XY focus otherwise skips the box for a header button.
                    button.XYFocusUp = SearchTextBox;
                    firstButton = false;
                }
                SearchSuggestionsItemsPanel.Children.Add(item);
            }

            SearchSuggestionsPanel.Visibility = Visibility.Visible;
            TraceSearchMenu($"shown by {caller}, {entries.Count} entries");
        }

        private UIElement CreateSearchMenuItem(StremioSearchMenuEntry entry) =>
            entry.Kind switch
            {
                StremioSearchMenuEntryKind.HistoryHeader => CreateSearchMenuHeader(
                    Localized("SearchHistoryTitle", "Search history")),
                StremioSearchMenuEntryKind.ClearHistory => CreateSearchMenuButton(
                    Localized("ClearHistory", "Clear history"),
                    isQuery: false),
                StremioSearchMenuEntryKind.Separator => new Border
                {
                    Height = 1,
                    Margin = new Thickness(8, 6, 8, 6),
                    Background = CreateShellBrush(0x1F, 0xFF, 0xFF, 0xFF),
                },
                StremioSearchMenuEntryKind.SuggestionsHeader => CreateSearchMenuHeader(
                    Localized("SearchSuggestions", "Search suggestions")),
                _ => CreateSearchMenuButton(entry.Query!, isQuery: true),
            };

        private static TextBlock CreateSearchMenuHeader(string text) => new()
        {
            Text = text,
            Margin = new Thickness(12, 6, 12, 4),
            FontSize = 13,
            Foreground = CreateShellBrush(0x99, 0xFF, 0xFF, 0xFF),
        };

        private Button CreateSearchMenuButton(string text, bool isQuery)
        {
            var button = new Button
            {
                Content = text,
                Tag = isQuery ? text : null,
                MinHeight = 40,
                Padding = new Thickness(12, 7, 12, 7),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Left,
                CornerRadius = new CornerRadius(8),
                Background = new SolidColorBrush(Colors.Transparent),
                BorderThickness = new Thickness(0),
                Foreground = CreateShellBrush(0xE6, 0xFF, 0xFF, 0xFF),
            };
            ApplyShellFocusRing(button);
            if (isQuery)
                button.Click += SearchMenuQueryButton_Click;
            else
                button.Click += ClearSearchHistoryButton_Click;
            AutomationProperties.SetName(button, text);
            return button;
        }

        private async void SearchMenuQueryButton_Click(
            object sender,
            RoutedEventArgs e)
        {
            if (sender is not Button { Tag: string query })
                return;

            suppressSearchMenu = true;
            SearchTextBox.Text = query;
            HideSearchMenu();
            await RunSearchAsync();
        }

        private void ClearSearchHistoryButton_Click(
            object sender,
            RoutedEventArgs e)
        {
            searchHistory.Clear();
            PersistSearchHistory();
            HideSearchMenu();
            SearchTextBox.Focus(FocusState.Programmatic);
        }

        private void HideSearchMenu()
        {
            SearchSuggestionsPanel.Visibility = Visibility.Collapsed;
            SearchSuggestionsItemsPanel.Children.Clear();
        }

        private async Task RunSearchAsync()
        {
            string query = StremioSearchInput.Normalize(SearchTextBox.Text);
            if (query.Length == 0)
                return;

            // A new search or link, Retry included, replaces the failed one.
            DismissErrorDetails();
            suppressSearchMenu = true;
            searchSuggestionGeneration++;
            HideSearchMenu();

            if (await TryHandlePlayUrlAsync(query))
                return;

            // The web shell searches a magnet it cannot parse as text. Say the
            // link is broken instead, and keep it out of the search history.
            if (StremioSearchInput.Classify(query, StremioProtocolChannel.AllowsQaProtocol) ==
                StremioSearchInputKind.MalformedMagnet)
            {
                ShowInvalidMagnetLink();
                return;
            }

            searchHistory.Record(query, DateTimeOffset.UtcNow);
            PersistSearchHistory();

            searchUsesHomeRows = false;
            NavigateToShellView(ShellView.Search);
            SearchResultsTitle.Text =
                Localized("SearchResultsLabel", "Search") + $" “{query}”";
            SearchResultsStatusText.Text = Localized(
                "SearchLoadingStatus",
                "Loading ...");
            SearchResultsStatusText.Visibility = Visibility.Visible;
            if (!searchCatalogService.RetryActive)
                SearchRetryButton.Visibility = Visibility.Collapsed;
            SearchResultItems.Clear();
            // Move focus off the query box before its deferred TextChanged
            // callback can reopen the suggestions flyout over the results.
            // An empty GridView is still a valid focus target on Xbox/desktop.
            TryFocusControl(SearchResultsGrid);
            LatestRequest request = BeginSearchRequest();
            CancellationToken token = request.CancellationToken;
            try
            {
                IReadOnlyList<AddonMetaPreview>? items = await searchCatalogService.SearchAsync(
                    request,
                    CreateCatalogCoordinator(),
                    query);
                if (items is null)
                    return;
                ReplaceCards(SearchResultItems, StremioSearchCatalogService.Shown(items));
                SynchronizeLibraryFlags(SearchResultItems);
                SearchResultsStatusText.Text = items.Count == 0
                    ? Localized("SearchNoResultsStatus", "No results were found")
                    : string.Empty;
                SearchResultsStatusText.Visibility = items.Count == 0
                    ? Visibility.Visible
                    : Visibility.Collapsed;
                if (SearchResultItems.Count > 0)
                {
                    StremioMediaCard firstCard = SearchResultItems[0];
                    // Let the search panel close before moving Xbox focus into
                    // the first materialized result card.
                    await Task.Delay(TimeSpan.FromMilliseconds(100));
                    token.ThrowIfCancellationRequested();
                    if (!searchCatalogService.IsCurrent(request))
                        return;
                    await Dispatcher.RunAsync(
                        Windows.UI.Core.CoreDispatcherPriority.Low,
                        () =>
                        {
                            if (!searchCatalogService.IsCurrent(request) ||
                                SearchResultItems.Count == 0 ||
                                !ReferenceEquals(SearchResultItems[0], firstCard))
                            {
                                return;
                            }

                            SearchResultsGrid.ScrollIntoView(firstCard);
                            SearchResultsGrid.UpdateLayout();
                            DependencyObject? firstContainer =
                                SearchResultsGrid.ContainerFromIndex(0);
                            Control? firstResult = firstContainer is null
                                ? null
                                : FindVisualDescendant<Button>(firstContainer) ??
                                    firstContainer as Control;
                            TryFocusControl(firstResult ?? SearchResultsGrid);
                            // A Retry kept visible during a retry is stale now.
                            SearchRetryButton.Visibility = Visibility.Collapsed;
                        });
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
            }
            catch (Exception exception)
            {
                if (!searchCatalogService.IsCurrent(request))
                    return;
                SearchResultsStatusText.Text = NetworkAwareFailureMessage(
                    "SearchFailedStatus",
                    "Search failed");
                SearchResultsStatusText.Visibility = Visibility.Visible;
                SearchRetryButton.Visibility = Visibility.Visible;
                SearchRetryButton.IsEnabled = true;
                await AppendRuntimeDiagnosticAsync("Search failed", exception);
            }
        }

        private void ShowInvalidMagnetLink()
        {
            // A search still loading must not replace this message.
            _ = BeginSearchRequest();
            searchUsesHomeRows = false;
            // Before NavigateToShellView picks the Search default focus.
            SearchRetryButton.Visibility = Visibility.Collapsed;
            NavigateToShellView(ShellView.Search);
            SearchResultItems.Clear();
            SearchResultsTitle.Text = Localized("MagnetLinkTitle", "Magnet link");
            SearchResultsStatusText.Text = Localized("InvalidLinkStatus", "Invalid link");
            SearchResultsStatusText.Visibility = Visibility.Visible;
        }

        private async void SearchRetryButton_Click(object sender, RoutedEventArgs e)
        {
            // Keep the focused button enabled and visible while retrying:
            // disabling or collapsing it hands Xbox focus to the rail or the
            // search box (on-screen keyboard). RetryActive blocks re-entry.
            if (!searchCatalogService.TryBeginRetry())
                return;

            try
            {
                await RunSearchAsync();
            }
            finally
            {
                searchCatalogService.EndRetry();
            }
        }

        private void RestoreSearchHistory()
        {
            searchHistory = localStateStore.RestoreSearchHistory();
        }

        private void PersistSearchHistory()
        {
            localStateStore.PersistSearchHistory(searchHistory);
        }
    }
}
