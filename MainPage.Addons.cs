using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Threading;
using System.Threading.Tasks;
using Stremio.Account;
using Stremio.Addons;
using Stremio.Lifecycle;
using Stremio.Presentation;
using Windows.UI.Core;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Controls.Primitives;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Media;

namespace Stremio
{
    public sealed partial class MainPage
    {
        // Installed or Community, the type filter, the community catalog and
        // its request scope.
        private readonly StremioAddonsView addonsView = new();
        private bool addonInstallActive;
        // The shared status line shows an install result the user is reading;
        // a community catalog load finishing late must not hide or replace it.
        private bool addonInstallStatusShown;

        public ObservableCollection<StremioAddonCard> InstalledAddonItems { get; } = new();

        public ObservableCollection<StremioAddonCard> AddonViewItems { get; } = new();

        private async void AddonLogoImage_Loaded(object sender, RoutedEventArgs e)
        {
            if (sender is not Image image)
                return;

            StremioAddonCard? card = image.Tag as StremioAddonCard ??
                image.DataContext as StremioAddonCard;
            if (card is null)
                return;
            image.Tag = card;
            await LoadAddonLogoAsync(image, card);
        }

        private async void AddonLogoImage_DataContextChanged(
            FrameworkElement sender,
            DataContextChangedEventArgs args)
        {
            if (sender is not Image image)
                return;

            image.Source = null;
            image.Tag = null;
            if (args.NewValue is not StremioAddonCard card)
                return;

            image.Tag = card;
            await LoadAddonLogoAsync(image, card);
        }

        private async Task LoadAddonLogoAsync(Image image, StremioAddonCard card)
        {
            if (!await cardImageLoader.LoadAddonLogoImageAsync(image, card) ||
                !ReferenceEquals(image.Tag, card) || image.Parent is not Grid host)
                return;
            // A logo that cannot load leaves the puzzle placeholder, its sibling in AddonCardTemplate.
            foreach (UIElement child in host.Children)
            {
                if (child is Border placeholder)
                    placeholder.Visibility = Visibility.Visible;
            }
        }

        private void ShowAddAddonButton_Click(object sender, RoutedEventArgs e)
        {
            bool show = AddonUrlPanel.Visibility != Visibility.Visible;
            AddonUrlPanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            addonInstallStatusShown = false;
            AddonCatalogStatusText.Visibility = Visibility.Collapsed;
            AddonCatalogRetryButton.Visibility = Visibility.Collapsed;
            if (show)
                TryFocusControl(AddonUrlTextBox);
        }

        private void InstalledAddonsButton_Click(object sender, RoutedEventArgs e)
        {
            MenuFlyout flyout = RentMenuFlyout(ShellFlyout.InstalledAddons);
            AddAddonCatalogMenuItem(
                flyout,
                Localized("InstalledAddons", "Installed"),
                community: false);
            AddAddonCatalogMenuItem(
                flyout,
                Localized("CommunityAddons", "Community"),
                community: true);
            flyout.ShowAt(InstalledAddonsButton);
        }

        private void AddAddonCatalogMenuItem(
            MenuFlyout flyout,
            string label,
            bool community)
        {
            var item = new ToggleMenuFlyoutItem
            {
                Text = label,
                IsChecked = addonsView.ShowingCommunity == community,
            };
            item.Click += async (_, _) => await SelectAddonCatalogAsync(
                community,
                label);
            flyout.Items.Add(item);
        }

        private async Task SelectAddonCatalogAsync(bool community, string label)
        {
            // Installed cancels a community load in flight.
            bool loadCommunity = addonsView.SelectCatalog(community);
            InstalledAddonsButton.Content = label;
            AllAddonsButton.Content = FormatAddonTypeLabel(addonsView.TypeFilter);
            addonInstallStatusShown = false;
            AddonCatalogStatusText.Visibility = Visibility.Collapsed;
            AddonCatalogRetryButton.Visibility = Visibility.Collapsed;
            AddonUrlPanel.Visibility = Visibility.Collapsed;

            if (loadCommunity)
                await LoadAddonCatalogAsync();
            else
                RefreshAddonViewItems();
        }

        private void AllAddonsButton_Click(object sender, RoutedEventArgs e)
        {
            IReadOnlyList<string> types = addonsView.TypeMenu(addonService.InstalledAddons);

            MenuFlyout flyout = RentMenuFlyout(ShellFlyout.AddonTypes);
            foreach (string type in types)
                AddAddonTypeMenuItem(flyout, type);
            flyout.ShowAt(AllAddonsButton);
        }

        private void AddAddonTypeMenuItem(MenuFlyout flyout, string type)
        {
            var item = new ToggleMenuFlyoutItem
            {
                Text = FormatAddonTypeLabel(type),
                IsChecked = addonsView.IsTypeSelected(type),
            };
            item.Click += (_, _) =>
            {
                addonsView.SelectType(type);
                AllAddonsButton.Content = FormatAddonTypeLabel(type);
                RefreshAddonViewItems();
            };
            flyout.Items.Add(item);
        }

        // Like official: TYPE_ALL for the entry that shows every type, the
        // same type label as Discover and the catalog titles for the rest.
        private static string FormatAddonTypeLabel(string type) =>
            type == StremioAddonsView.AllTypes
                ? Localized("AllAddonTypes", "All")
                : ShellText.ContentType(type);

        private void AddonSearchTextBox_TextChanged(
            object sender,
            TextChangedEventArgs e) => RefreshAddonViewItems();

        private async Task LoadAddonCatalogAsync()
        {
            // Cancels the load before it; linked to the shell.
            LatestRequest request = addonsView.BeginCommunityLoad(
                shellCancellation?.Token ?? CancellationToken.None);
            CancellationToken token = request.CancellationToken;
            addonInstallStatusShown = false;
            AddonCatalogStatusText.Text = Localized(
                "AddonsLoadingStatus",
                "Loading ...");
            AddonCatalogStatusText.Visibility = Visibility.Visible;
            AddonCatalogRetryButton.Visibility = Visibility.Collapsed;
            AddonViewItems.Clear();
            try
            {
                // False: a newer load began or Installed shows meanwhile.
                if (!await addonsView.LoadCommunityAsync(
                        request,
                        addonService.LoadCommunityAddonsAsync))
                {
                    return;
                }
                if (!addonInstallStatusShown)
                    AddonCatalogStatusText.Visibility = Visibility.Collapsed;
                RefreshAddonViewItems();
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
            }
            catch (Exception exception)
            {
                if (!addonsView.IsCurrent(request))
                    return;
                await AppendRuntimeDiagnosticAsync("Addon catalog load failed", exception);
                if (addonInstallStatusShown)
                    return;
                AddonCatalogStatusText.Text = NetworkAwareFailureMessage(
                    "CatalogLoadFailedStatus",
                    "The content did not load, error occurred.");
                AddonCatalogStatusText.Visibility = Visibility.Visible;
                AddonCatalogRetryButton.Visibility = Visibility.Visible;
                AddonCatalogRetryButton.IsEnabled = true;
            }
        }

        private async void AddonCatalogRetryButton_Click(
            object sender,
            RoutedEventArgs e)
        {
            if (!addonsView.ShowingCommunity)
                return;

            AddonCatalogRetryButton.IsEnabled = false;
            try
            {
                await LoadAddonCatalogAsync();
            }
            finally
            {
                AddonCatalogRetryButton.IsEnabled = true;
            }
        }

        private async void InstallAddonButton_Click(object sender, RoutedEventArgs e)
        {
            // Keep the focused button enabled while the manifest loads: disabling
            // it made the Xbox focus engine move focus to the first addon card.
            if (addonInstallActive)
                return;

            if (!StremioAddonService.TryNormalizeManifestUrl(
                    AddonUrlTextBox.Text,
                    out Uri? manifestUri,
                    out bool httpsRequired))
            {
                ShowAddonInstallStatus(httpsRequired
                    ? Localized(
                        "AddonHttpsRequiredStatus",
                        "Addon addresses must start with https://. Check the URL and try again.")
                    : Localized("InvalidLinkStatus", "Invalid link"));
                return;
            }

            addonInstallActive = true;
            string originalContent = InstallAddonButton.Content?.ToString() ??
                Localized("InstallAction", "Install");
            // The Install column grows with its label; keep that width while the
            // longer loading label shows, so the URL box does not move.
            InstallAddonButton.Width = InstallAddonButton.ActualWidth;
            InstallAddonButton.Content = Localized(
                "AddonManifestLoadingStatus",
                "Loading addon manifest");
            AddonCatalogStatusText.Visibility = Visibility.Collapsed;
            AddonCatalogRetryButton.Visibility = Visibility.Collapsed;
            try
            {
                CancellationToken token = shellCancellation?.Token ?? CancellationToken.None;
                bool installed = await InstallAddonFromUriAsync(manifestUri, confirm: null, token);
                // A sign-out or sign-in meanwhile dropped the install, and its
                // account reset already cleared the address.
                if (!installed)
                    return;
                // Collapsing the panel under the focused Install would hand Xbox
                // focus to the first addon card; keep it on "+ Add addon".
                if (IsDescendantOf(FocusManager.GetFocusedElement() as DependencyObject, AddonUrlPanel))
                    TryFocusControl(AddAddonButton);
                AddonUrlTextBox.Text = "";
                AddonUrlPanel.Visibility = Visibility.Collapsed;
                ShowAddonInstallStatus(Localized(
                    "AddonInstalledStatus",
                    "Addon installed!"));
            }
            catch (OperationCanceledException) when (shellCancellation?.IsCancellationRequested == true)
            {
            }
            catch (Exception exception)
            {
                ShowAddonInstallStatus(AddonInstallFailureMessage(exception));
                await AppendRuntimeDiagnosticAsync(
                    "Manual addon installation failed",
                    exception);
            }
            finally
            {
                InstallAddonButton.Content = originalContent;
                InstallAddonButton.Width = double.NaN;
                addonInstallActive = false;
            }
        }

        private void ShowAddonInstallStatus(string message)
        {
            addonInstallStatusShown = true;
            AddonCatalogStatusText.Text = message;
            AddonCatalogStatusText.Visibility = Visibility.Visible;
            // Retry on this row belongs to the community catalog load.
            AddonCatalogRetryButton.Visibility = Visibility.Collapsed;
        }

        // A sign-out or sign-in resets the installed list. An address typed
        // for the previous account, which can carry its debrid or Trakt
        // credentials, and that install's result go with it.
        private void ClearPendingAddonInput()
        {
            // Collapsing the panel under focus would hand Xbox focus to the
            // first addon card; keep it on "+ Add addon".
            if (IsDescendantOf(FocusManager.GetFocusedElement() as DependencyObject, AddonUrlPanel))
                TryFocusControl(AddAddonButton);
            AddonUrlTextBox.Text = "";
            AddonUrlPanel.Visibility = Visibility.Collapsed;
            if (addonInstallStatusShown)
            {
                addonInstallStatusShown = false;
                AddonCatalogStatusText.Visibility = Visibility.Collapsed;
            }
        }

        // Only manifest fetch/parse failures name the address; errors from the
        // install itself (e.g. replacing a built-in addon) keep the generic text.
        private static string AddonInstallFailureMessage(Exception exception) =>
            (exception as AddonManifestFetchException)?.Kind switch
            {
                AddonManifestFailureKind.Unreachable => NetworkAwareFailureMessage(
                    "AddonManifestUnreachableStatus",
                    "Couldn't reach the addon at this address. Check the URL and your connection, then try again."),
                AddonManifestFailureKind.InvalidManifest => Localized(
                    "AddonManifestInvalidStatus",
                    "This address didn't return a valid addon manifest. Check the URL and try again."),
                _ => NetworkAwareFailureMessage(
                    "AddonInstallFailedStatus",
                    "Error occurred while adding addon"),
            };

        private async Task InstallAddonFromProtocolUriAsync(Uri manifestUri)
        {
            NavigateToShellView(ShellView.Addons);
            AddonCatalogStatusText.Visibility = Visibility.Visible;

            try
            {
                CancellationToken token = shellCancellation?.Token ?? CancellationToken.None;
                AddonCatalogStatusText.Text = Localized(
                    "AddonManifestLoadingStatus",
                    "Loading addon manifest");
                // Any web page can open a stremio:// link. Install only after
                // the user reviews the addon, as the official details dialog does.
                bool installed = await InstallAddonFromUriAsync(
                    manifestUri,
                    manifest => ConfirmAddonInstallAsync(manifest, manifestUri),
                    token);
                if (!installed)
                {
                    AddonCatalogStatusText.Visibility = Visibility.Collapsed;
                    return;
                }

                ShowAddonInstallStatus(Localized(
                    "AddonInstalledStatus",
                    "Addon installed!"));
            }
            catch (OperationCanceledException) when (
                shellCancellation?.IsCancellationRequested == true)
            {
            }
            catch (Exception exception)
            {
                ShowAddonInstallStatus(AddonInstallFailureMessage(exception));
                await AppendRuntimeDiagnosticAsync(
                    "Stremio addon link installation failed",
                    exception);
            }
        }

        private async Task<bool> ConfirmAddonInstallAsync(
            AddonManifest manifest,
            Uri manifestUri)
        {
            string install = Localized("InstallAction", "Install");
            var dialog = new ContentDialog
            {
                Title = $"{install} {manifest.Name}?",
                Content = new TextBlock
                {
                    Text = StremioAddonsView.InstallConfirmationText(manifest, manifestUri),
                    TextWrapping = TextWrapping.Wrap,
                },
                PrimaryButtonText = install,
                CloseButtonText = Localized("Cancel", "Cancel"),
                DefaultButton = ContentDialogButton.Close,
                FlowDirection = App.InterfaceFlowDirection,
            };
            try
            {
                return await dialog.ShowAsync() == ContentDialogResult.Primary;
            }
            catch (Exception exception) when (IsDialogAlreadyOpen(exception))
            {
                await AppendRuntimeDiagnosticAsync(
                    "Addon install confirmation could not open",
                    exception);
                return false;
            }
        }

        // Installs for the account the list belongs to now, then pushes the
        // collection. False, with nothing installed or pushed, when the review
        // declined or a sign-out or sign-in made it another account's list
        // while the manifest loaded or the review was open.
        private async Task<bool> InstallAddonFromUriAsync(
            Uri manifestUri,
            Func<AddonManifest, Task<bool>>? confirm,
            CancellationToken cancellationToken)
        {
            AddonInstallOutcome outcome = await addonService.InstallFromManifestUriAsync(
                manifestUri,
                confirm,
                cancellationToken);
            if (outcome != AddonInstallOutcome.Installed)
                return false;
            RefreshInstalledAddonCards();
            await TryPushAddonCollectionAsync(cancellationToken);
            return true;
        }

        private void RefreshInstalledAddonCards()
        {
            InstalledAddonItems.Clear();
            foreach (AddonDescriptor addon in addonService.InstalledAddons)
                InstalledAddonItems.Add(new StremioAddonCard(addon));
            RefreshAddonViewItems();
            PopulateDiscoverFilters(selectedDiscoverCatalogRoute);
        }

        private void RefreshAddonViewItems()
        {
            AddonViewItems.Clear();
            foreach ((AddonDescriptor addon, bool isInstalled) in addonsView.Rows(
                addonService.InstalledAddons,
                AddonSearchTextBox.Text,
                addonService.IsInstalled))
            {
                AddonViewItems.Add(new StremioAddonCard(addon, isInstalled));
            }
        }

        private async void AddonActionButton_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button { DataContext: StremioAddonCard card })
            {
                return;
            }

            StremioAddonRowAction action = StremioAddonsView.ActionFor(
                card.Descriptor,
                card.IsInstalled);
            if (action == StremioAddonRowAction.None)
                return;
            if (action == StremioAddonRowAction.Uninstall)
            {
                // Removed from the account the list belongs to when asked; a
                // sign-out or sign-in while the dialog is open drops it.
                if (!await addonService.UninstallAsync(
                        card.Descriptor.TransportUrl,
                        () => ConfirmAddonRemovalAsync(card)))
                    return;
                // Core forgets the last played streams this addon served.
                if (streamsBucket.RemoveAddonStreams(card.Descriptor.TransportUrl))
                    PersistStreams();
            }
            else
            {
                if (action == StremioAddonRowAction.Configure)
                {
                    await LaunchAddonConfigurationAsync(card.Descriptor);
                    return;
                }
                addonService.Install(card.Descriptor);
            }
            int focusRow = AddonViewItems.IndexOf(card);
            RefreshInstalledAddonCards();
            if (focusRow >= 0)
            {
                // After the list has laid out the new rows.
                _ = Dispatcher.RunAsync(
                    CoreDispatcherPriority.Low,
                    () => RestoreAddonRowFocus(focusRow));
            }
            if (shellCancellation is not null)
                await TryPushAddonCollectionAsync(shellCancellation.Token);
        }

        // The refresh replaces every row, so the pressed button leaves the
        // tree and Xbox would park focus on an arbitrary control. Put it on the
        // same row (the next one after an uninstall) or "+ Add addon".
        private void RestoreAddonRowFocus(int index)
        {
            if (currentShellView != ShellView.Addons)
                return;
            bool restored = AddonViewItems.Count > 0 &&
                FocusAddonRow(
                    Math.Min(index, AddonViewItems.Count - 1),
                    lastStop: true,
                    FocusState.Programmatic);
            TraceAddonFocus($"restore row {index} of {AddonViewItems.Count}: {restored}");
            if (!restored)
                TryFocusControl(AddAddonButton);
        }

        private void InstalledAddonsList_ContainerContentChanging(
            ListViewBase sender,
            ContainerContentChangingEventArgs args)
        {
            // Rows are not focus stops, their buttons are. A protected addon
            // has no enabled button, so its row stays one for Up/Down.
            args.ItemContainer.IsTabStop = !args.InRecycleQueue &&
                args.Item is StremioAddonCard { HasFocusableButton: false };
        }

        // Rows stack Configure above Install/Uninstall. ListView class handling
        // steps item by item (skipping Uninstall under Configure), so Up/Down
        // step through each row's stops and then the next row here. Left goes
        // to the rail: XY Left from the right-edge buttons found "+ Add addon".
        // A right-to-left language mirrors the page, so there Right does.
        private bool TryMoveAddonRowFocus(
            DependencyObject? focused,
            FocusNavigationDirection direction)
        {
            if (!IsDescendantOf(focused, InstalledAddonsList))
                return TryEnterAddonRows(focused, direction);
            if (Unmirror(direction) == FocusNavigationDirection.Left)
            {
                bool railFocused = SelectedNavButton(currentShellView) is Control rail &&
                    rail.Focus(FocusState.Keyboard);
                TraceAddonFocus($"{direction} from {DescribeFocus(focused)}: rail {railFocused}");
                return true;
            }
            // Nothing sits on a row's far side.
            if (direction is not (FocusNavigationDirection.Up or FocusNavigationDirection.Down))
                return true;
            // Under NativeAOT the row container projects as SelectorItem, not
            // ListViewItem (QA 442 trace), so the addon code never tests for
            // ListViewItem.
            if (FindVisualAncestor<SelectorItem>(focused) is not SelectorItem row)
            {
                bool escaped = FocusManager.TryMoveFocus(direction);
                TraceAddonFocus($"{direction} from {DescribeFocus(focused)}: no row " +
                    $"(parents {DescribeAddonParents(focused)}), XY {escaped}");
                return true;
            }

            bool down = direction == FocusNavigationDirection.Down;
            List<Control> stops = AddonRowStops(row);
            int position = stops.FindIndex(control => IsDescendantOf(focused, control));
            int next = position + (down ? 1 : -1);
            if (position >= 0 && next >= 0 && next < stops.Count)
            {
                bool stepped = FocusAddonStop(stops[next], FocusState.Keyboard);
                TraceAddonFocus($"{direction} in row: stop {next + 1} of {stops.Count}: {stepped}");
                if (stepped)
                    return true;
            }

            int index = AddonRowIndex(row);
            if (down && index == AddonViewItems.Count - 1)
                return true; // Down on the last row stays.
            // Up from the top row is left to XY below, which reaches the header.
            bool moved = index >= 0 && (down || index > 0) &&
                FocusAddonRow(index + (down ? 1 : -1), lastStop: !down, FocusState.Keyboard);
            TraceAddonFocus($"{direction} from row {index} of {AddonViewItems.Count} " +
                $"(stop {position + 1} of {stops.Count}, {DescribeFocus(focused)}): {moved}");
            // Never leave focus stuck in the list (441): XY is the last resort.
            if (!moved)
            {
                bool escaped = FocusManager.TryMoveFocus(direction);
                TraceAddonFocus($"{direction} XY: {escaped} -> {DescribeFocus(FocusManager.GetFocusedElement())}");
            }
            return true;
        }

        // The header buttons sit left of the row buttons, outside the
        // projection XY focus searches first, so Down goes by distance (this
        // entered the list on 440 and 442). In the list it moves to the top
        // visible row, not the nearest full-width protected row.
        private bool TryEnterAddonRows(
            DependencyObject? focused,
            FocusNavigationDirection direction)
        {
            if (direction != FocusNavigationDirection.Down || !IsDescendantOf(focused, AddonsView))
                return false;
            bool entered = FocusManager.TryMoveFocus(direction, new FindNextElementOptions
            {
                SearchRoot = AddonsView,
                XYFocusNavigationStrategyOverride = XYFocusNavigationStrategyOverride.RectilinearDistance,
            });
            DependencyObject? target = FocusManager.GetFocusedElement() as DependencyObject;
            int first = -1;
            bool adjusted = false;
            if (entered && IsDescendantOf(target, InstalledAddonsList))
            {
                first = FirstVisibleAddonRow();
                adjusted = FindVisualAncestor<SelectorItem>(target) is SelectorItem row &&
                    AddonRowIndex(row) != first &&
                    FocusAddonRow(first, lastStop: false, FocusState.Keyboard);
                if (!adjusted)
                {
                    BringFocusIntoSafeViewport();
                    QueueSafeFocus();
                }
            }
            TraceAddonFocus($"Down from {DescribeFocus(focused)}: {entered} -> " +
                $"{DescribeFocus(FocusManager.GetFocusedElement())} (top row {first}, moved {adjusted})");
            return entered;
        }

        // The row's index in AddonViewItems, as the list maps its containers.
        private int AddonRowIndex(SelectorItem row)
        {
            int index = InstalledAddonsList.IndexFromContainer(row);
            if (index < 0 && (InstalledAddonsList.ItemFromContainer(row) ?? row.DataContext) is StremioAddonCard card)
                index = AddonViewItems.IndexOf(card);
            return index;
        }

        [System.Diagnostics.Conditional("STREMIO_QA_CHANNEL")]
        private static void TraceAddonFocus(string message)
        {
#if STREMIO_QA_CHANNEL
            QaDiagnostics.RecordTrace("Addon focus: " + message);
#endif
        }

        private static string DescribeFocus(object? element) => element switch
        {
            null => "none",
            FrameworkElement { Name.Length: > 0 } named => $"{named.GetType().Name} {named.Name}",
            Button { Content: string label } => $"Button '{label}'",
            _ => element.GetType().Name,
        };

        // A row's focus stops in visual order: Configure, then Install or
        // Uninstall. A protected addon has no enabled button, so its row is
        // the stop.
        private static List<Control> AddonRowStops(SelectorItem row)
        {
            var stops = new List<Control>();
            CollectAddonRowButtons(row, stops);
            if (stops.Count == 0)
                stops.Add(row);
            return stops;
        }

        private static void CollectAddonRowButtons(DependencyObject parent, List<Control> buttons)
        {
            int count = VisualTreeHelper.GetChildrenCount(parent);
            for (int i = 0; i < count; i++)
            {
                DependencyObject child = VisualTreeHelper.GetChild(parent, i);
                if (child is UIElement { Visibility: not Visibility.Visible })
                    continue;
                if (child is Button { IsEnabled: true } button)
                    buttons.Add(button);
                else
                    CollectAddonRowButtons(child, buttons);
            }
        }

        // The panel's cache keeps the neighbour rows realized even when they are
        // scrolled out of view, where XY focus skips them (440/442: Up left for
        // the header). They are focused directly; ScrollIntoView only realizes
        // a row that is not.
        private bool FocusAddonRow(int index, bool lastStop, FocusState state)
        {
            if (index < 0 || index >= AddonViewItems.Count)
                return false;
            bool realizedBefore = InstalledAddonsList.ContainerFromIndex(index) is SelectorItem;
            if (InstalledAddonsList.ContainerFromIndex(index) is not SelectorItem row)
            {
                InstalledAddonsList.ScrollIntoView(AddonViewItems[index]);
                InstalledAddonsList.UpdateLayout();
                if (InstalledAddonsList.ContainerFromIndex(index) is not SelectorItem realized)
                {
                    TraceAddonFocus($"row {index}: no SelectorItem after ScrollIntoView " +
                        $"(container {DescribeFocus(InstalledAddonsList.ContainerFromIndex(index))})");
                    return false;
                }
                row = realized;
            }
            List<Control> stops = AddonRowStops(row);
            Control stop = lastStop ? stops[^1] : stops[0];
            bool focused = FocusAddonStop(stop, state);
            TraceAddonFocus($"row {index} (realized {realizedBefore}, {stops.Count} stops, " +
                $"{DescribeFocus(stop)}, offset {AddonListOffset()}): {focused}");
            return focused;
        }

        private bool FocusAddonStop(Control stop, FocusState state)
        {
            // ContainerContentChanging may not have run yet for a new row.
            if (stop is SelectorItem row)
                row.IsTabStop = true;
            if (!stop.Focus(state))
                return false;
            ObserveShellContentFocus(stop);
            // Scroll the whole row in now, not only at the shell's Low-priority
            // GotFocus pass, so the next press measures the scrolled list.
            BringFocusIntoSafeViewport();
            QueueSafeFocus();
            return true;
        }

        private string AddonListOffset() =>
            FindVisualDescendant<ScrollViewer>(InstalledAddonsList) is ScrollViewer viewer
                ? $"{viewer.VerticalOffset:0}/{viewer.ScrollableHeight:0}"
                : "none";

        // Focus on the Addons toolbar shows the list from its first card: a list left
        // scrolled kept that card half under the toolbar (QA 567).
        private void AddonHeaderGrid_GotFocus(object sender, RoutedEventArgs e)
        {
            if (FindVisualDescendant<ScrollViewer>(InstalledAddonsList) is ScrollViewer { VerticalOffset: > 0 } viewer)
                viewer.ChangeView(null, 0, null, true);
        }

        // The top row whose card is at least half inside the list viewport.
        // -1 when none is found, so entry keeps the row XY chose.
        private int FirstVisibleAddonRow()
        {
            if (FindVisualDescendant<ScrollViewer>(InstalledAddonsList) is not ScrollViewer viewer)
                return -1;
            for (int index = 0; index < AddonViewItems.Count; index++)
            {
                if (InstalledAddonsList.ContainerFromIndex(index) is SelectorItem row &&
                    row.TransformToVisual(viewer).TransformPoint(
                        new Windows.Foundation.Point(0, row.ActualHeight / 2)).Y >= 0)
                {
                    return index;
                }
            }
            return -1;
        }

        // QA trace only: runtime types from an element up to the addon list.
        private string DescribeAddonParents(DependencyObject? element)
        {
            var types = new List<string>();
            for (DependencyObject? current = element is null ? null : VisualTreeHelper.GetParent(element);
                 current is not null && current != InstalledAddonsList && types.Count < 12;
                 current = VisualTreeHelper.GetParent(current))
            {
                types.Add(current.GetType().Name);
            }
            return string.Join(" < ", types);
        }

        private async Task<bool> ConfirmAddonRemovalAsync(StremioAddonCard card)
        {
            string remove = Localized("LibraryRemove", "Remove");
            var dialog = new ContentDialog
            {
                Title = $"{remove} {card.Name}?",
                Content = Localized(
                    "AddonRemoveConfirmationBody",
                    "Uninstall this addon"),
                PrimaryButtonText = remove,
                CloseButtonText = Localized("Cancel", "Cancel"),
                DefaultButton = ContentDialogButton.Close,
                FlowDirection = App.InterfaceFlowDirection,
            };
            try
            {
                return await dialog.ShowAsync() == ContentDialogResult.Primary;
            }
            catch (Exception exception) when (IsDialogAlreadyOpen(exception))
            {
                await AppendRuntimeDiagnosticAsync(
                    "Addon removal confirmation could not open",
                    exception);
                return false;
            }
        }

        private async void AddonConfigureButton_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button { DataContext: StremioAddonCard card })
                await LaunchAddonConfigurationAsync(card.Descriptor);
        }

        private async Task LaunchAddonConfigurationAsync(AddonDescriptor descriptor)
        {
            Uri configurationUri = AddonRequestBuilder.BuildConfigurationUri(
                descriptor.TransportUrl);
            bool launched = await TryLaunchExternalUriAsync(
                configurationUri,
                "Addon configuration URI launch failed");
            if (!launched)
            {
                AddonCatalogStatusText.Text = Localized(
                    "ExternalLinkFailedStatus",
                    "Failed opening external link");
                AddonCatalogStatusText.Visibility = Visibility.Visible;
            }
        }

        private async Task TryPushAddonCollectionAsync(CancellationToken cancellationToken)
        {
            string? authKey = accountService.TryLoadAuthKey();
            if (string.IsNullOrWhiteSpace(authKey))
                return;

            try
            {
                await addonService.PushAddonCollectionAsync(
                    authKey,
                    cancellationToken);
                if (accountService.SignedInUser is not null)
                    UpdateAccountUi(Localized(
                        "AddonChangesSynchronizedStatus",
                        "Addon changes synchronized."));
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
            }
            catch (Exception exception)
            {
                if (accountService.SignedInUser is not null)
                    UpdateAccountUi(Localized(
                        "AddonChangesSyncFailedStatus",
                        "The local addon changed, but account sync failed."));
                await AppendRuntimeDiagnosticAsync("Addon collection push failed", exception);
            }
        }

        private async Task RestoreInstalledAddonsAsync(CancellationToken cancellationToken)
        {
            // Configured addon URLs can carry the removed account's debrid or
            // Trakt credentials: while its removal has not finished, the saved
            // list stays unread and nothing is fetched from it.
            if (accountService.Presence == StremioAccountPresence.RemovalPending)
                return;
            if (await addonService.RestoreInstalledAddonsAsync(cancellationToken))
                RefreshInstalledAddonCards();
        }
    }
}
