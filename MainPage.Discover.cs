using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Stremio.Addons;
using Stremio.Catalog;
using Stremio.Library;
using Stremio.Lifecycle;
using Stremio.Presentation;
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
        private CancellationTokenSource? discoverPreviewCancellation;
        private ScrollViewer? discoverScrollViewer;
        private bool discoverFiltersUpdating;
        private StremioMediaCard? discoverPreviewCard;
        private AddonMetaDetails? discoverPreviewDetails;
        private readonly Dictionary<string, Control> discoverExtraControls =
            new(StringComparer.OrdinalIgnoreCase);
        private StremioCatalogRoute? selectedDiscoverCatalogRoute;
        private int discoverExtraTextGeneration;

        public ObservableCollection<StremioMediaCard> DiscoverItems { get; } = new();

        public ObservableCollection<string> DiscoverPreviewGenreItems { get; } = new();

        public ObservableCollection<string> DiscoverPreviewCastItems { get; } = new();

        public ObservableCollection<string> DiscoverPreviewDirectorItems { get; } = new();

        private async void DiscoverTypeCombo_SelectionChanged(
            object sender,
            SelectionChangedEventArgs e)
        {
            if (discoverFiltersUpdating)
                return;

            discoverFiltersUpdating = true;
            try
            {
                PopulateDiscoverCatalogs(preferredRoute: null);
            }
            finally
            {
                discoverFiltersUpdating = false;
            }

            if (shellInitialized)
                await LoadDiscoverAsync();
        }

        private async void DiscoverCatalogCombo_SelectionChanged(
            object sender,
            SelectionChangedEventArgs e)
        {
            if (discoverFiltersUpdating)
                return;

            selectedDiscoverCatalogRoute =
                (DiscoverCatalogCombo.SelectedItem as ComboBoxItem)?.Tag as StremioCatalogRoute;
            PopulateDiscoverExtraFilters(selectedDiscoverCatalogRoute);
            if (shellInitialized)
                await LoadDiscoverAsync();
        }

        private async void DiscoverExtraCombo_SelectionChanged(
            object sender,
            SelectionChangedEventArgs e)
        {
            if (shellInitialized && !discoverFiltersUpdating)
                await LoadDiscoverAsync();
        }

        private async void DiscoverExtraTextBox_TextChanged(
            object sender,
            TextChangedEventArgs e)
        {
            if (!shellInitialized || discoverFiltersUpdating)
                return;

            int generation = ++discoverExtraTextGeneration;
            await Task.Delay(TimeSpan.FromMilliseconds(350));
            if (generation == discoverExtraTextGeneration)
                await LoadDiscoverAsync();
        }

        private void PopulateDiscoverFilters(StremioCatalogRoute? preferredRoute = null)
        {
            discoverFiltersUpdating = true;
            try
            {
                string? previousType = preferredRoute?.Type ??
                    (DiscoverTypeCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString();
                string[] types = StremioDiscoverCatalogRoutes.Types(
                    CreateCatalogCoordinator().GetCatalogs());

                DiscoverTypeCombo.Items.Clear();
                foreach (string type in types)
                {
                    DiscoverTypeCombo.Items.Add(new ComboBoxItem
                    {
                        Content = ShellText.ContentType(type),
                        Tag = type,
                    });
                }

                DiscoverTypeCombo.SelectedIndex =
                    StremioDiscoverCatalogRoutes.TypeIndex(types, previousType);
                PopulateDiscoverCatalogs(preferredRoute);
            }
            finally
            {
                discoverFiltersUpdating = false;
            }
        }

        private void PopulateDiscoverCatalogs(StremioCatalogRoute? preferredRoute)
        {
            string selectedType = GetComboTag(DiscoverTypeCombo, "");
            StremioCatalogRoute[] routes = StremioDiscoverCatalogRoutes.CatalogsOfType(
                CreateCatalogCoordinator().GetCatalogs(),
                selectedType);
            StremioCatalogRoute? previous = preferredRoute ?? selectedDiscoverCatalogRoute;
            DiscoverCatalogCombo.Items.Clear();
            foreach (StremioCatalogRoute route in routes)
            {
                DiscoverCatalogCombo.Items.Add(new ComboBoxItem
                {
                    Content = StremioDiscoverCatalogRoutes.Label(routes, route),
                    Tag = route,
                });
            }

            DiscoverCatalogCombo.SelectedIndex =
                StremioDiscoverCatalogRoutes.CatalogIndex(routes, previous);
            selectedDiscoverCatalogRoute =
                (DiscoverCatalogCombo.SelectedItem as ComboBoxItem)?.Tag as StremioCatalogRoute;
            PopulateDiscoverExtraFilters(selectedDiscoverCatalogRoute);
        }

        private void PopulateDiscoverExtraFilters(StremioCatalogRoute? route)
        {
            discoverExtraTextGeneration++;
            discoverExtraControls.Clear();
            DiscoverExtraFiltersPanel.Children.Clear();
            if (route is null)
                return;

            foreach (AddonCatalogExtra extra in route.Catalog.Extras)
            {
                if (!StremioDiscoverExtras.IsFilter(extra.Key))
                    continue;

                string label = FormatCatalogExtraLabel(extra.Key) +
                    (extra.IsRequired ? " *" : "");
                if (extra.Options.Count > 0)
                {
                    var combo = new ComboBox
                    {
                        Width = wideShellLayout ? 240 : 210,
                        Height = wideShellLayout ? 48 : 42,
                        Margin = new Thickness(0, 0, wideShellLayout ? 24 : 21, 0),
                        Tag = extra.Key,
                    };
                    ApplyDiscoverComboAppearance(combo);
                    if (!extra.IsRequired)
                    {
                        combo.Items.Add(new ComboBoxItem
                        {
                            Content = FormatCatalogExtraLabel(extra.Key),
                            Tag = "",
                        });
                    }
                    foreach (string option in extra.Options)
                        combo.Items.Add(new ComboBoxItem { Content = option, Tag = option });
                    combo.SelectedIndex = combo.Items.Count > 0 ? 0 : -1;
                    combo.SelectionChanged += DiscoverExtraCombo_SelectionChanged;
                    AutomationProperties.SetName(combo, label);
                    discoverExtraControls[extra.Key] = combo;
                    DiscoverExtraFiltersPanel.Children.Add(combo);
                    continue;
                }

                var textBox = new TextBox
                {
                    Width = wideShellLayout ? 240 : 210,
                    Height = wideShellLayout ? 48 : 42,
                    Margin = new Thickness(0, 0, wideShellLayout ? 24 : 21, 0),
                    PlaceholderText = FormatCatalogExtraLabel(extra.Key),
                    Tag = extra.Key,
                };
                textBox.TextChanged += DiscoverExtraTextBox_TextChanged;
                AutomationProperties.SetName(textBox, label);
                discoverExtraControls[extra.Key] = textBox;
                DiscoverExtraFiltersPanel.Children.Add(textBox);
            }
            UpdateDiscoverExtraControlLayout();
        }

        private void UpdateDiscoverExtraControlLayout()
        {
            if (shellLayout is not null)
            {
                ApplyCatalogLayout(shellLayout);
                ApplyResponsiveTypography(DiscoverExtraFiltersPanel, shellLayout);
            }
        }

        private static void ApplyDiscoverComboAppearance(ComboBox combo)
        {
            combo.MinHeight = 42;
            combo.Padding = new Thickness(18, 6, 18, 6);
            combo.FontSize = 15;
            combo.Foreground = CreateShellBrush(0xE6, 0xFF, 0xFF, 0xFF);
            combo.Background = CreateShellBrush(0x14, 0xFF, 0xFF, 0xFF);
            combo.BorderThickness = new Thickness(0);
            combo.CornerRadius = new CornerRadius(22);
            combo.UseSystemFocusVisuals = true;
            ApplyShellFocusRing(combo);
        }

        private static string FormatCatalogExtraLabel(string key) =>
            StremioDiscoverExtras.Label(key, CultureInfo.CurrentCulture);

        private bool TryGetDiscoverExtras(
            StremioCatalogRoute route,
            out IReadOnlyDictionary<string, string>? extras,
            out string? missingRequiredKey) =>
            StremioDiscoverExtras.TryCollect(
                route.Catalog,
                DiscoverExtraValue,
                out extras,
                out missingRequiredKey);

        // A picker gives its selected option, a text box its trimmed text.
        private string DiscoverExtraValue(string key) =>
            discoverExtraControls.TryGetValue(key, out Control? control)
                ? control switch
                {
                    ComboBox combo =>
                        (combo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "",
                    TextBox textBox => textBox.Text.Trim(),
                    _ => "",
                }
                : "";

        private void ShowMissingDiscoverExtra(string? missingRequiredKey)
        {
            DiscoverStatusText.Text = StremioDiscoverExtras.MissingRequiredStatus(
                Localized("SelectCatalogStatus", "Select catalog"),
                missingRequiredKey,
                CultureInfo.CurrentCulture);
            DiscoverStatusText.Visibility = Visibility.Visible;
            SetDiscoverLoadMoreAvailability(false);
            if (!string.IsNullOrWhiteSpace(missingRequiredKey) &&
                discoverExtraControls.TryGetValue(
                    missingRequiredKey,
                    out Control? missingControl))
            {
                missingControl.Focus(FocusState.Programmatic);
            }
        }

        private async Task LoadDiscoverAsync()
        {
            LatestRequest request = discoverCatalogService.BeginFirstPage(
                shellCancellation?.Token ?? CancellationToken.None);
            CancellationToken token = request.CancellationToken;
            DiscoverStatusText.Text = Localized(
                "CatalogLoadingStatus",
                "Catalog still loading...");
            DiscoverStatusText.Visibility = Visibility.Visible;
            SetDiscoverLoadMoreAvailability(false);
            ClearDiscoverPreview();
            StremioCatalogRoute? route = selectedDiscoverCatalogRoute;
            if (route is null)
            {
                DiscoverItems.Clear();
                ClearDiscoverPreview();
                DiscoverStatusText.Text = Localized(
                    "CatalogNoAddonsStatus",
                    "No addons were requested for catalogs!");
                return;
            }
            if (!TryGetDiscoverExtras(
                    route,
                    out IReadOnlyDictionary<string, string>? extras,
                    out string? missingRequiredKey))
            {
                DiscoverItems.Clear();
                ClearDiscoverPreview();
                ShowMissingDiscoverExtra(missingRequiredKey);
                return;
            }
            try
            {
                IReadOnlyList<AddonMetaPreview>? items = await discoverCatalogService.LoadPageAsync(
                    request,
                    CreateCatalogCoordinator(),
                    route,
                    extras,
                    skip: 0);
                if (items is null)
                    return;
                ReplaceCards(DiscoverItems, items);
                RestoreRouteEntryFocusAfterLoad(ShellView.Discover);
                discoverCatalogService.PageLoaded(skip: 0, items.Count);
                SynchronizeLibraryFlags(DiscoverItems);
                if (DiscoverItems.Count > 0)
                    await UpdateDiscoverPreviewAsync(DiscoverItems[0]);
                else
                    ClearDiscoverPreview();
                token.ThrowIfCancellationRequested();
                if (!discoverCatalogService.IsCurrent(request))
                    return;
                DiscoverStatusText.Text = items.Count == 0
                    ? Localized(
                        "CatalogEmptyStatus",
                        "This addon returned empty content.")
                    : string.Empty;
                DiscoverStatusText.Visibility = items.Count == 0
                    ? Visibility.Visible
                    : Visibility.Collapsed;
                SetDiscoverLoadMoreAvailability(
                    StremioCatalogPagination.ShouldOfferLoadMore(
                        route.Catalog.SupportsSkip,
                        items.Count,
                        items.Count));
                DiscoverGrid.UpdateLayout();
                AttachDiscoverScrollViewer();
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
            }
            catch (Exception exception)
            {
                if (!discoverCatalogService.IsCurrent(request))
                    return;
                DiscoverStatusText.Text = NetworkAwareFailureMessage(
                    "CatalogLoadFailedStatus",
                    "The content did not load, error occurred.");
                DiscoverStatusText.Visibility = Visibility.Visible;
                ShowDiscoverRetry(retryInitial: true);
                System.Diagnostics.Debug.WriteLine(exception);
            }
        }

        private async void DiscoverLoadMoreButton_Click(object sender, RoutedEventArgs e)
        {
            if (discoverCatalogService.RetryInitial)
                await LoadDiscoverAsync();
            else
                await LoadMoreDiscoverAsync();
        }

        private void DiscoverGrid_Loaded(object sender, RoutedEventArgs e)
        {
            AttachDiscoverScrollViewer();
        }

        private void AttachDiscoverScrollViewer()
        {
            DiscoverGrid.ApplyTemplate();
            ScrollViewer? scrollViewer = FindVisualDescendant<ScrollViewer>(DiscoverGrid);
            if (ReferenceEquals(discoverScrollViewer, scrollViewer))
                return;

            if (discoverScrollViewer is not null)
                discoverScrollViewer.ViewChanged -= DiscoverScrollViewer_ViewChanged;

            discoverScrollViewer = scrollViewer;
            if (discoverScrollViewer is not null)
                discoverScrollViewer.ViewChanged += DiscoverScrollViewer_ViewChanged;
        }

        private void DiscoverGrid_Unloaded(object sender, RoutedEventArgs e)
        {
            if (discoverScrollViewer is not null)
                discoverScrollViewer.ViewChanged -= DiscoverScrollViewer_ViewChanged;
            discoverScrollViewer = null;
        }

        private async void DiscoverScrollViewer_ViewChanged(
            object? sender,
            ScrollViewerViewChangedEventArgs e)
        {
            if (sender is not ScrollViewer scrollViewer ||
                e.IsIntermediate ||
                !StremioCatalogPagination.ShouldLoadNextPage(
                    discoverCatalogService.CanLoadMore,
                    discoverCatalogService.LoadingMore,
                    scrollViewer.VerticalOffset,
                    scrollViewer.ScrollableHeight))
            {
                return;
            }

            await LoadMoreDiscoverAsync();
        }

        private async Task LoadMoreDiscoverAsync()
        {
            if (!discoverCatalogService.TryBeginNextPage(
                    shellCancellation?.Token ?? CancellationToken.None,
                    out LatestRequest request,
                    out int skip))
            {
                return;
            }

            DiscoverLoadMoreButton.IsEnabled = false;
            StremioCatalogRoute? route = selectedDiscoverCatalogRoute;
            if (route is null)
            {
                DiscoverStatusText.Text = Localized(
                    "CatalogNotSelectedStatus",
                    "No catalog selected!");
                DiscoverStatusText.Visibility = Visibility.Visible;
                DiscoverLoadMoreButton.IsEnabled = true;
                discoverCatalogService.EndNextPage();
                return;
            }
            if (!route.Catalog.SupportsSkip)
            {
                SetDiscoverLoadMoreAvailability(false);
                DiscoverLoadMoreButton.IsEnabled = true;
                discoverCatalogService.EndNextPage();
                return;
            }
            if (!TryGetDiscoverExtras(
                    route,
                    out IReadOnlyDictionary<string, string>? extras,
                    out string? missingRequiredKey))
            {
                ShowMissingDiscoverExtra(missingRequiredKey);
                DiscoverLoadMoreButton.IsEnabled = true;
                discoverCatalogService.EndNextPage();
                return;
            }
            try
            {
                IReadOnlyList<AddonMetaPreview>? page = await discoverCatalogService.LoadPageAsync(
                    request,
                    CreateCatalogCoordinator(),
                    route,
                    extras,
                    skip);
                if (page is null)
                    return;
                IReadOnlyList<AddonMetaPreview> added = StremioCatalogTitles.NewTitles(
                    DiscoverItems.Select(item => item.Metadata),
                    page);
                foreach (AddonMetaPreview item in added)
                    DiscoverItems.Add(new StremioMediaCard(item));
                int addedCount = added.Count;
                SynchronizeLibraryFlags(DiscoverItems);
                discoverCatalogService.PageLoaded(skip, page.Count);
                DiscoverStatusText.Text = string.Empty;
                DiscoverStatusText.Visibility = Visibility.Collapsed;
                SetDiscoverLoadMoreAvailability(
                    StremioCatalogPagination.ShouldOfferLoadMore(
                        supportsSkip: true,
                        page.Count,
                        addedCount));
            }
            catch (Exception exception)
            {
                if (!discoverCatalogService.IsCurrent(request))
                    return;
                DiscoverStatusText.Text = NetworkAwareFailureMessage(
                    "CatalogLoadFailedStatus",
                    "The content did not load, error occurred.");
                DiscoverStatusText.Visibility = Visibility.Visible;
                ShowDiscoverRetry(retryInitial: false);
                System.Diagnostics.Debug.WriteLine(exception);
            }
            finally
            {
                if (discoverCatalogService.IsCurrent(request))
                {
                    DiscoverLoadMoreButton.IsEnabled = true;
                    discoverCatalogService.EndNextPage();
                }
            }
        }

        private void SetDiscoverLoadMoreAvailability(bool canLoadMore)
        {
            discoverCatalogService.SetLoadMoreAvailability(canLoadMore);
            // The official Windows shell advances catalog pages as the user
            // reaches the end of the grid; it does not render a Load more CTA.
            DiscoverLoadMoreButton.Visibility = Visibility.Collapsed;
            DiscoverLoadMoreButton.IsEnabled = canLoadMore;
        }

        private void ShowDiscoverRetry(bool retryInitial)
        {
            discoverCatalogService.ShowRetry(retryInitial);
            DiscoverLoadMoreButton.Content = Localized(
                "HomeCatalogRetryButton.Content",
                "Retry");
            DiscoverLoadMoreButton.Visibility = Visibility.Visible;
            DiscoverLoadMoreButton.IsEnabled = true;
        }

        private async void MediaCard_GotFocus(object sender, RoutedEventArgs e)
        {
            if (currentShellView == ShellView.Discover &&
                sender is Button { DataContext: StremioMediaCard card })
            {
                await UpdateDiscoverPreviewAsync(card);
            }
        }

        private async void MediaCard_PointerEntered(
            object sender,
            PointerRoutedEventArgs e)
        {
            if (!IsPointerInputActive())
                return;

            if (currentShellView == ShellView.Discover &&
                sender is Button { DataContext: StremioMediaCard card })
            {
                await UpdateDiscoverPreviewAsync(card);
            }
        }

        private async Task UpdateDiscoverPreviewAsync(StremioMediaCard card)
        {
            if (!IsDiscoverPreviewEnabled)
                return;
            if (ReferenceEquals(discoverPreviewCard, card) &&
                DiscoverPreviewPanel.Visibility == Visibility.Visible)
            {
                return;
            }

            discoverPreviewCancellation?.Cancel();
            discoverPreviewCancellation?.Dispose();
            discoverPreviewCancellation = shellCancellation is null
                ? new CancellationTokenSource()
                : CancellationTokenSource.CreateLinkedTokenSource(shellCancellation.Token);
            CancellationToken token = discoverPreviewCancellation.Token;
            discoverPreviewCard = card;
            discoverPreviewDetails = null;
            // A Discover card has no watch state of its own; the watched
            // button shows and changes the title's account record.
            TakeTitleRecord(card);
            PopulateDiscoverPreview(card, details: null);
            _ = LoadDiscoverPreviewImagesAsync(card, token);
            try
            {
                AddonMetaDetails details = await CreateCatalogCoordinator()
                    .LoadDetailsAsync(card.Metadata, token);
                token.ThrowIfCancellationRequested();
                if (!ReferenceEquals(discoverPreviewCard, card))
                    return;
                card.UpdateMetadata(details.Preview);
                PopulateDiscoverPreview(card, details);
                _ = LoadDiscoverPreviewImagesAsync(card, token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
            }
            catch (Exception exception)
            {
                System.Diagnostics.Debug.WriteLine(exception);
            }
        }

        private void PopulateDiscoverPreview(
            StremioMediaCard card,
            AddonMetaDetails? details)
        {
            DiscoverPreviewPanel.Visibility = IsDiscoverPreviewEnabled
                ? Visibility.Visible
                : Visibility.Collapsed;
            DiscoverPreviewBackgroundImage.Source = null;
            DiscoverPreviewLogoImage.Source = null;
            DiscoverPreviewLogoImage.Visibility = card.Metadata.LogoUri is null
                ? Visibility.Collapsed
                : Visibility.Visible;
            DiscoverPreviewTitleText.Text = card.Name;
            DiscoverPreviewTitleText.Visibility = card.Metadata.LogoUri is null
                ? Visibility.Visible
                : Visibility.Collapsed;
            DiscoverPreviewRuntimeText.Text = card.Runtime;
            DiscoverPreviewReleaseText.Text = card.ReleaseInfo;
            DiscoverPreviewRatingText.Text = card.RatingText;
            DiscoverPreviewDescriptionText.Text = card.Description;
            discoverPreviewDetails = details;
            ReplaceTextItems(DiscoverPreviewGenreItems, card.Metadata.Genres.Take(8));
            ReplaceTextItems(DiscoverPreviewCastItems, details?.Cast.Take(8));
            ReplaceTextItems(DiscoverPreviewDirectorItems, details?.Directors.Take(4));
            DiscoverPreviewGenresSection.Visibility = DiscoverPreviewGenreItems.Count > 0
                ? Visibility.Visible
                : Visibility.Collapsed;
            DiscoverPreviewCastSection.Visibility = DiscoverPreviewCastItems.Count > 0
                ? Visibility.Visible
                : Visibility.Collapsed;
            DiscoverPreviewDirectorsSection.Visibility = DiscoverPreviewDirectorItems.Count > 0
                ? Visibility.Visible
                : Visibility.Collapsed;
            UpdateDiscoverPreviewActions(card);
        }

        private async Task LoadDiscoverPreviewImagesAsync(
            StremioMediaCard card,
            CancellationToken cancellationToken)
        {
            try
            {
                Uri? backgroundUri = card.Metadata.BackgroundUri ?? card.Metadata.PosterUri;
                ImageSource? background = await TryLoadRemoteImageAsync(
                    backgroundUri,
                    820,
                    "Discover preview image load failed",
                    cancellationToken);
                ImageSource? logo = await TryLoadRemoteImageAsync(
                    card.Metadata.LogoUri,
                    440,
                    "Discover preview image load failed",
                    cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                if (!ReferenceEquals(discoverPreviewCard, card))
                    return;

                DiscoverPreviewBackgroundImage.Source = background;
                DiscoverPreviewLogoImage.Source = logo;
                DiscoverPreviewLogoImage.Visibility = logo is null
                    ? Visibility.Collapsed
                    : Visibility.Visible;
                DiscoverPreviewTitleText.Visibility = logo is null
                    ? Visibility.Visible
                    : Visibility.Collapsed;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
            }
            catch (Exception exception)
            {
                await AppendRuntimeDiagnosticAsync("Discover preview image load failed", exception);
            }
        }

        private void UpdateDiscoverPreviewActions(StremioMediaCard card)
        {
            DiscoverPreviewTrailerButton.IsEnabled =
                discoverPreviewDetails is { Trailers.Count: > 0 };
            AutomationProperties.SetName(
                DiscoverPreviewLibraryButton,
                card.LibraryActionText);
            bool watched = StremioWatchedState.IsTitleWatched(card);
            AutomationProperties.SetName(
                DiscoverPreviewWatchedButton,
                watched
                    ? Localized("MarkUnwatched", "Mark unwatched")
                    : Localized("MarkWatched", "Mark watched"));
            DiscoverPreviewWatchedButton.Opacity = watched ? 1 : 0.78;
        }

        private void ClearDiscoverPreview()
        {
            discoverPreviewCancellation?.Cancel();
            discoverPreviewCard = null;
            discoverPreviewDetails = null;
            DiscoverPreviewGenreItems.Clear();
            DiscoverPreviewCastItems.Clear();
            DiscoverPreviewDirectorItems.Clear();
            DiscoverPreviewPanel.Visibility = Visibility.Collapsed;
        }

        private async void DiscoverPreviewTrailerButton_Click(
            object sender,
            RoutedEventArgs e)
        {
            AddonTrailer? trailer = discoverPreviewDetails?.Trailers.FirstOrDefault();
            if (trailer is null)
                return;

            await TryLaunchExternalUriAsync(
                trailer.WatchUri,
                "Discover trailer URI launch failed");
        }

        private async void DiscoverPreviewShowButton_Click(
            object sender,
            RoutedEventArgs e)
        {
            if (discoverPreviewCard is not null)
                await OpenMediaDetailsAsync(discoverPreviewCard);
        }

        private async void DiscoverPreviewLibraryButton_Click(
            object sender,
            RoutedEventArgs e)
        {
            if (discoverPreviewCard is null)
                return;
            // A type, catalog or genre change clears the preview while the push
            // is in flight; the push still completes, and only the same preview
            // redraws its button.
            StremioMediaCard card = discoverPreviewCard;
            await ToggleLibraryAsync(card);
            if (!ReferenceEquals(discoverPreviewCard, card))
                return;
            AutomationProperties.SetName(
                DiscoverPreviewLibraryButton,
                card.LibraryActionText);
        }

        private async void DiscoverPreviewWatchedButton_Click(
            object sender,
            RoutedEventArgs e)
        {
            if (discoverPreviewCard is null)
                return;

            StremioMediaCard card = discoverPreviewCard;
            await ToggleMediaCardWatchedAsync(card);
            if (!ReferenceEquals(discoverPreviewCard, card))
                return;
            UpdateDiscoverPreviewActions(card);
        }
    }
}
