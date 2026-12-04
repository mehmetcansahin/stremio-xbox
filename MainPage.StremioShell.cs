using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Stremio.Account;
using Stremio.Addons;
using Stremio.Calendar;
using Stremio.Catalog;
using Stremio.Navigation;
using Stremio.Networking;
using Stremio.Presentation;
using Stremio.Storage;
using Windows.Devices.Input;
using Windows.ApplicationModel.Resources;
using Windows.Networking.Connectivity;
using Windows.System;
using Windows.System.Profile;
using Windows.UI;
using Windows.UI.Core;
using Windows.UI.ViewManagement;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Media;

namespace Stremio
{
    public sealed partial class MainPage : IStremioAccountLocalState
    {
        private static readonly WindowsStremioHttpTransport ShellHttpTransport =
            new(ReportShellHttpStage);

        private static void ReportShellHttpStage(string message)
        {
            System.Diagnostics.Debug.WriteLine(message);
#if DEBUG
            DebugNetworkTrace.TryAppend(message);
#endif
#if STREMIO_QA_CHANNEL
            QaDiagnostics.RecordTrace(message);
#elif DEBUG
            App.AppendEarlyDiagnostic(message);
#endif
        }

        private static string Localized(string key, string fallback)
        {
            try
            {
                string value = ResourceLoader.GetForCurrentView().GetString(key);
                return string.IsNullOrWhiteSpace(value) ? fallback : value;
            }
            catch (Exception)
            {
                return fallback;
            }
        }

        private static string NetworkAwareFailureMessage(
            string genericResourceKey,
            string genericFallback)
        {
            try
            {
                NetworkConnectivityLevel connectivity = NetworkInformation
                    .GetInternetConnectionProfile()
                    ?.GetNetworkConnectivityLevel() ?? NetworkConnectivityLevel.None;
                if (connectivity != NetworkConnectivityLevel.InternetAccess)
                {
                    return Localized(
                        "NetworkUnavailableStatus",
                        "You are currently offline");
                }
            }
            catch (Exception)
            {
                // If Windows cannot report connectivity, preserve the concrete
                // operation failure instead of incorrectly declaring offline.
            }

            return Localized(genericResourceKey, genericFallback);
        }

        private readonly IAddonProtocolClient addonProtocolClient =
            new AddonProtocolClient(ShellHttpTransport, ReportShellHttpStage);
        private readonly IStremioAccountApiClient accountApiClient =
            new StremioAccountApiClient(ShellHttpTransport);
        private readonly StremioAddonService addonService;
        private readonly StremioAccountService accountService;
        private CancellationTokenSource? shellCancellation;
        private CancellationTokenSource? shellStartupCancellation;
        private bool shellInitialized;
        private bool wideShellLayout;
        private readonly StremioLocalStateStore localStateStore =
            new(new WindowsLocalStateStorage(), AppendRuntimeDiagnosticAsync);
        private readonly RemoteImagePipeline remoteImagePipeline =
            new(AppendRuntimeDiagnosticAsync);
        private readonly CardImageLoader cardImageLoader;
        private TaskCompletionSource<bool>? initialPosterLoadCompletion;
        private ShellView currentShellView = ShellView.Home;
        private bool searchUsesHomeRows;
        private readonly ShellNavigationHistory shellNavigationHistory =
            new(ShellNavigationDestination.Board);
        private readonly ShellFocusMemory shellFocusMemory = new();
        // The exact card behind a media key: one view can show the same title
        // twice (e.g. Continue Watching and a catalog row on the Board).
        private readonly Dictionary<string, WeakReference<Control>> mediaFocusControls =
            new(StringComparer.Ordinal);

        public ObservableCollection<StremioHomeCatalogRowViewModel> HomeCatalogRows { get; } = new();

        private void InitializeShellController()
        {
            KeyDown += MainPage_KeyDown;
            FocusManager.GettingFocus += ShellHistoryFocus_GettingFocus;
            FocusManager.GotFocus += ShellHistoryFocus_GotFocus;
            FocusManager.GotFocus += SearchMenuFocus_GotFocus;
            CoreWindow coreWindow = Window.Current.CoreWindow;
            coreWindow.Activated += ShellCoreWindow_Activated;
#if DEBUG
            Window.Current.CoreWindow.KeyDown += ShellCoreWindow_KeyDownDiagnostic;
            Window.Current.CoreWindow.PointerPressed += ShellCoreWindow_PointerPressedDiagnostic;
            Window.Current.CoreWindow.PointerReleased += ShellCoreWindow_PointerReleasedDiagnostic;
#endif
            playerControlsAutoHideTimer = new DispatcherTimer
            {
                Interval = PlayerControlsAutoHideDelay,
            };
            playerControlsAutoHideTimer.Tick += PlayerControlsAutoHideTimer_Tick;
            if (string.Equals(
                    AnalyticsInfo.VersionInfo.DeviceFamily,
                    "Windows.Xbox",
                    StringComparison.Ordinal))
            {
                shellControllerPointerSwitchingEnabled = true;
                FocusManager.GotFocus += ShellAnalogFocus_GotFocus;
                shellMouseDevice = MouseDevice.GetForCurrentView();
                shellMouseDevice.MouseMoved += ShellMouseDevice_MouseMoved;
                UseControllerInputMode();
                shellGamepadNavigationTimer = new DispatcherTimer
                {
                    Interval = TimeSpan.FromMilliseconds(20),
                };
                shellGamepadNavigationTimer.Tick += ShellGamepadNavigationTimer_Tick;
                shellGamepadNavigationTimer.Start();
            }
            // An account removal that an earlier run could not finish
            // finishes before anything reads the local data, and before the
            // views and the network start; while it cannot, the account data
            // stays unread and the account panel offers the removal again.
            bool accountDataReadable = FinishInterruptedAccountRemoval();
            RestoreUserSettings();
            if (accountDataReadable)
            {
                RestoreLibrary();
                RestoreLibraryTombstones();
                RestoreContinueWatching();
                CountLegacyWatchedTitles();
                RestoreStreams();
                RestoreSearchHistory();
            }
            BuildCalendar();
            RefreshInstalledAddonCards();
        }

        private void InitializeShell()
        {
            if (shellInitialized)
                return;

            App.AppendEarlyDiagnostic("InitializeShell state setup started");
            shellInitialized = true;
            shellCancellation = new CancellationTokenSource();
            UpdateVersionInformation();
            App.AppendEarlyDiagnostic("InitializeShell ShowShellView started");
            ShowShellView(ShellView.Home);
            App.AppendEarlyDiagnostic("InitializeShell ShowShellView completed");
            UpdateAccountUi();
            App.AppendEarlyDiagnostic("InitializeShell account UI updated");
            _ = AppendRuntimeDiagnosticAsync("Shell initialized", exception: null);
            shellPlaybackProgressTimer?.Stop();
            shellPlaybackProgressTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromSeconds(2),
            };
            shellPlaybackProgressTimer.Tick += ShellPlaybackProgressTimer_Tick;
            shellPlaybackProgressTimer.Start();
            App.AppendEarlyDiagnostic("InitializeShell playback timer started");
            App.AppendEarlyDiagnostic("InitializeShell catalog startup started");
            StartShellCatalogStartup();
            App.AppendEarlyDiagnostic("InitializeShell catalog startup queued");
            UpdateContinueWatchingVisibility();
        }

        private void ShellCoreWindow_Activated(
            Windows.UI.Core.CoreWindow sender,
            Windows.UI.Core.WindowActivatedEventArgs e)
        {
            shellWindowActive =
                e.WindowActivationState !=
                Windows.UI.Core.CoreWindowActivationState.Deactivated;
            if (!shellWindowActive)
                ResetPolledGamepadDirection();
            else
                HideXboxPointer(sender);
#if DEBUG
            DebugNetworkTrace.TryAppend(
                $"CoreWindow activation: {e.WindowActivationState}");
#endif
            // The guide overlay deactivates the window. The stored Play in
            // background value (its toggle is hidden) still decides whether
            // that pauses; leaving the screen always stops playback.
            if (e.WindowActivationState == Windows.UI.Core.CoreWindowActivationState.Deactivated &&
                playbackService.HasActivePlayback &&
                (userSettings.PauseWhenMinimized || !userSettings.PlayInBackground))
            {
                playbackService.TryPause();
            }

            if (e.WindowActivationState != Windows.UI.Core.CoreWindowActivationState.Deactivated &&
                traktAuthPending)
            {
                _ = RefreshTraktAfterActivationAsync();
            }
        }

        private void ShutdownShellController()
        {
            ClosePlaybackStatisticsMenu();
            KeyDown -= MainPage_KeyDown;
            FocusManager.GettingFocus -= ShellHistoryFocus_GettingFocus;
            FocusManager.GotFocus -= ShellHistoryFocus_GotFocus;
            FocusManager.GotFocus -= SearchMenuFocus_GotFocus;
            CoreWindow coreWindow = Window.Current.CoreWindow;
            coreWindow.Activated -= ShellCoreWindow_Activated;
            if (shellControllerPointerSwitchingEnabled)
            {
                FocusManager.GotFocus -= ShellAnalogFocus_GotFocus;
                SetAnalogFocusTarget(null);
                if (shellMouseDevice is not null)
                    shellMouseDevice.MouseMoved -= ShellMouseDevice_MouseMoved;
                HideXboxPointer(coreWindow);
            }
            shellMouseDevice = null;
            shellControllerPointerSwitchingEnabled = false;
            shellUsesPointerInput = false;
            shellLastControllerInputAt = DateTimeOffset.MinValue;
#if DEBUG
            Window.Current.CoreWindow.KeyDown -= ShellCoreWindow_KeyDownDiagnostic;
            Window.Current.CoreWindow.PointerPressed -= ShellCoreWindow_PointerPressedDiagnostic;
            Window.Current.CoreWindow.PointerReleased -= ShellCoreWindow_PointerReleasedDiagnostic;
#endif
            if (shellPlaybackProgressTimer is not null)
            {
                shellPlaybackProgressTimer.Stop();
                shellPlaybackProgressTimer.Tick -= ShellPlaybackProgressTimer_Tick;
            }
            shellPlaybackProgressTimer = null;
            if (playerControlsAutoHideTimer is not null)
            {
                playerControlsAutoHideTimer.Stop();
                playerControlsAutoHideTimer.Tick -= PlayerControlsAutoHideTimer_Tick;
            }
            playerControlsAutoHideTimer = null;
            ShutdownPlayerTrackStatus();
            if (shellGamepadNavigationTimer is not null)
            {
                shellGamepadNavigationTimer.Stop();
                shellGamepadNavigationTimer.Tick -= ShellGamepadNavigationTimer_Tick;
            }
            shellGamepadNavigationTimer = null;
            ResetPolledGamepadDirection();
            openPlayerMenuCount = 0;
            PersistContinueWatching();
            shellCancellation?.Cancel();
            shellStartupCancellation?.Cancel();
            CancelCatalogRequests();
            discoverPreviewCancellation?.Cancel();
            detailsRequests.Cancel();
            accountLinkCancellation?.Cancel();
            calendarCancellation?.Cancel();
            libraryNotifications.Cancel();
            localSearchFeed.Cancel();
            addonsView.CancelCommunityLoad();
            shellCancellation?.Dispose();
            shellStartupCancellation?.Dispose();
            discoverPreviewCancellation?.Dispose();
            accountLinkCancellation?.Dispose();
            calendarCancellation?.Dispose();
            shellCancellation = null;
            shellStartupCancellation = null;
            accountLinkCancellation = null;
            calendarCancellation = null;
            HideSearchMenu();
            searchSuggestionGeneration++;
            shellInitialized = false;
        }

        // Matches RuntimeDiagnosticSink, including the caller information.
        internal static Task AppendRuntimeDiagnosticAsync(
            string context,
            Exception? exception,
            [System.Runtime.CompilerServices.CallerMemberName] string caller = "",
            [System.Runtime.CompilerServices.CallerLineNumber] int callerLine = 0)
        {
#if STREMIO_QA_CHANNEL
            QaDiagnostics.RecordRuntime(context, exception, caller, callerLine);
#elif DEBUG
            App.AppendEarlyDiagnostic(exception is null
                ? context
                : $"{context}: {exception}");
#endif
            return Task.CompletedTask;
        }

        // "Only a single ContentDialog can be open at any time" arrives from
        // CsWinRT as a COMException with E_ASYNC_OPERATION_NOT_STARTED.
        private static bool IsDialogAlreadyOpen(Exception error) =>
            error is InvalidOperationException ||
            error.HResult == unchecked((int)0x80000019);

        // ShowAsync throws while another ContentDialog is open, e.g. when a
        // controller opens a second one. Treat that as a dismissed dialog.
        private static async Task<ContentDialogResult> ShowDialogAsync(
            ContentDialog dialog,
            string context)
        {
            try
            {
                return await dialog.ShowAsync();
            }
            catch (Exception exception) when (IsDialogAlreadyOpen(exception))
            {
                await AppendRuntimeDiagnosticAsync(context, exception);
                return ContentDialogResult.None;
            }
        }

        private static async Task<bool> TryLaunchExternalUriAsync(
            Uri uri,
            string context)
        {
            try
            {
                return await Launcher.LaunchUriAsync(uri);
            }
            catch (Exception exception)
            {
                await AppendRuntimeDiagnosticAsync(context, exception);
                return false;
            }
        }

        private async void HomeNavButton_Click(object sender, RoutedEventArgs e)
        {
            App.AppendEarlyDiagnostic("HomeNavButton_Click entered");
#if DEBUG
            DebugNetworkTrace.TryAppend("HomeNavButton_Click entered");
#endif
            await RestoreHomeCatalogsAsync();
            RestoreRouteEntryFocusAfterLoad(ShellView.Home);
        }

        private async void DiscoverNavButton_Click(object sender, RoutedEventArgs e)
        {
            App.AppendEarlyDiagnostic("DiscoverNavButton_Click entered");
#if DEBUG
            DebugNetworkTrace.TryAppend("DiscoverNavButton_Click entered");
#endif
            NavigateToShellView(ShellView.Discover);
            await LoadDiscoverAsync();
        }

        private void LibraryNavButton_Click(object sender, RoutedEventArgs e)
        {
            App.AppendEarlyDiagnostic("LibraryNavButton_Click entered");
            ApplyLibraryFilter();
            NavigateToShellView(ShellView.Library);
        }

        private void AddonsNavButton_Click(object sender, RoutedEventArgs e) =>
            NavigateToShellView(ShellView.Addons);

        private void SettingsNavButton_Click(object sender, RoutedEventArgs e)
        {
            NavigateToShellView(ShellView.Settings);
            UpdateSettingsSectionVisuals(nameof(GeneralSettingsSection));
            ScrollSettingsSectionToTop(GeneralSettingsSection);
        }

        private void ShowShellView(ShellView view)
        {
            // Error details stays on the route where playback failed.
            if (view != currentShellView)
                DismissErrorDetails();
            if (view != currentShellView)
                SyncSearchBoxWithRoute(view);
            // So does the search menu (Core StremioSearchMenu.StaysOpen):
            // Back, LT/RT and the rail close it even while the box has focus.
            CloseSearchMenuUnlessKept(
                FocusManager.GetFocusedElement(),
                routeChanged: view != currentShellView,
                $"route {view}");
            currentShellView = view;
            bool showHomeRows = view == ShellView.Home ||
                (view == ShellView.Search && searchUsesHomeRows);
            HomeView.Visibility = showHomeRows ? Visibility.Visible : Visibility.Collapsed;
            DiscoverView.Visibility = view == ShellView.Discover ? Visibility.Visible : Visibility.Collapsed;
            SearchResultsView.Visibility = view == ShellView.Search && !searchUsesHomeRows
                ? Visibility.Visible
                : Visibility.Collapsed;
            LibraryView.Visibility = view == ShellView.Library ? Visibility.Visible : Visibility.Collapsed;
            CalendarView.Visibility = view == ShellView.Calendar ? Visibility.Visible : Visibility.Collapsed;
            AddonsView.Visibility = view == ShellView.Addons ? Visibility.Visible : Visibility.Collapsed;
            SettingsView.Visibility = view == ShellView.Settings ? Visibility.Visible : Visibility.Collapsed;
            SearchContainer.Visibility = view == ShellView.Addons
                ? Visibility.Collapsed
                : Visibility.Visible;
            if (view == ShellView.Addons)
                SearchSuggestionsPanel.Visibility = Visibility.Collapsed;

            HomeNavSelectionIndicator.Visibility = view == ShellView.Home ? Visibility.Visible : Visibility.Collapsed;
            DiscoverNavSelectionIndicator.Visibility = view == ShellView.Discover ? Visibility.Visible : Visibility.Collapsed;
            LibraryNavSelectionIndicator.Visibility = view == ShellView.Library ? Visibility.Visible : Visibility.Collapsed;
            CalendarNavSelectionIndicator.Visibility = view == ShellView.Calendar ? Visibility.Visible : Visibility.Collapsed;
            AddonsNavSelectionIndicator.Visibility = view == ShellView.Addons ? Visibility.Visible : Visibility.Collapsed;
            SettingsNavSelectionIndicator.Visibility = view == ShellView.Settings ? Visibility.Visible : Visibility.Collapsed;

            SetNavigationIconState(HomeNavOutlineIcon, HomeNavSelectedIcon, HomeNavSelectedLabel, view == ShellView.Home);
            SetNavigationIconState(DiscoverNavOutlineIcon, DiscoverNavSelectedIcon, DiscoverNavSelectedLabel, view == ShellView.Discover);
            SetNavigationIconState(LibraryNavOutlineIcon, LibraryNavSelectedIcon, LibraryNavSelectedLabel, view == ShellView.Library);
            SetNavigationIconState(CalendarNavOutlineIcon, CalendarNavSelectedIcon, CalendarNavSelectedLabel, view == ShellView.Calendar);
            SetNavigationIconState(AddonsNavOutlineIcon, AddonsNavSelectedIcon, AddonsNavSelectedLabel, view == ShellView.Addons);
            SetNavigationIconState(SettingsNavOutlineIcon, SettingsNavSelectedIcon, SettingsNavSelectedLabel, view == ShellView.Settings);
        }

        private static void SetNavigationIconState(
            Image outlineIcon,
            Image selectedIcon,
            TextBlock routeLabel,
            bool selected)
        {
            outlineIcon.Visibility = selected ? Visibility.Collapsed : Visibility.Visible;
            selectedIcon.Visibility = selected ? Visibility.Visible : Visibility.Collapsed;
            // Literal colours: a resource cast does not survive Release NativeAOT. Accent / muted text.
            routeLabel.Foreground = selected
                ? CreateShellBrush(0xFF, 0x7B, 0x5B, 0xF5)
                : CreateShellBrush(0x99, 0xFF, 0xFF, 0xFF);
        }

        // stremio-web's NavTabButton keeps its label hidden until hovered (accent on the selected
        // route); D-pad focus is the hover here. Shown for the selected route at all times, the
        // label crowded the next icon and made the rail's spacing uneven.
        private void NavigationRailButton_FocusChanged(object sender, RoutedEventArgs e)
        {
            TextBlock? label =
                ReferenceEquals(sender, HomeNavButton) ? HomeNavSelectedLabel :
                ReferenceEquals(sender, DiscoverNavButton) ? DiscoverNavSelectedLabel :
                ReferenceEquals(sender, LibraryNavButton) ? LibraryNavSelectedLabel :
                ReferenceEquals(sender, CalendarNavButton) ? CalendarNavSelectedLabel :
                ReferenceEquals(sender, AddonsNavButton) ? AddonsNavSelectedLabel :
                ReferenceEquals(sender, SettingsNavButton) ? SettingsNavSelectedLabel :
                null;
            if (label is not null && sender is Button button)
                label.Visibility = button.FocusState == FocusState.Unfocused ? Visibility.Collapsed : Visibility.Visible;
        }

        private void NavigateToShellView(
            ShellView view,
            ShellNavigationMode mode = ShellNavigationMode.Push)
        {
            // Rail/profile/shortcut navigation can be invoked while an overlay
            // still owns the top history entry. Dismiss it first so the newly
            // selected route cannot be hidden by a stale overlay or leave an
            // unpoppable overlay entry behind in browser-like Back history.
            if (ErrorDetailsOverlay.Visibility == Visibility.Visible)
                CloseErrorDetailsOverlay(restoreFocus: false);
            if (MediaDetailsOverlay.Visibility == Visibility.Visible)
                CloseMediaDetailsOverlay(restoreFocus: false);

            ShellNavigationDestination destination = ToNavigationDestination(view);
            if (shellNavigationHistory.Current.Destination == destination)
            {
                pendingRouteEntryFocus = null;
                ShowShellView(view);
                return;
            }

            shellNavigationHistory.CaptureFocus(
                GetShellHistoryFocusKey(openerStaysVisible: false));
            shellNavigationHistory.Navigate(destination, mode);
            ShowShellView(view);
            // Card routes reopen on the card the user last moved to there.
            pendingRouteEntryFocus = ShellFocusMemory.ReturnsToLastContent(destination) ? view : null;
            RestoreShellFocus(shellFocusMemory.KeyForRouteEntry(destination));
        }

        // Board and Discover reload their cards after the route is shown, so
        // the entry focus can find no card yet (Discover's first visit lands
        // on the rail) or lose its card when the Board rows are rebuilt. Once
        // the cards are in, and unless the user has moved since, focus the
        // remembered card or the route's first card.
        private void RestoreRouteEntryFocusAfterLoad(ShellView view)
        {
            if (pendingRouteEntryFocus != view || currentShellView != view)
                return;
            pendingRouteEntryFocus = null;
            FrameworkElement root = ShellViewRoot(view);
            if (FocusManager.GetFocusedElement() is Control { DataContext: StremioMediaCard } focused &&
                IsDescendantOf(focused, root))
            {
                return;
            }
            // Realize the new containers so the remembered card can be found.
            root.UpdateLayout();
            RestoreShellFocus(shellFocusMemory.KeyForRouteEntry(ToNavigationDestination(view)));
        }

        private string? GetCurrentShellFocusKey() =>
            ShellFocusKey(FocusManager.GetFocusedElement());

        private static string? ShellFocusKey(object? element)
        {
            if (element is not FrameworkElement focused)
                return null;
            if (focused.DataContext is StremioMediaCard card)
            {
                // An addon's id or type can make a key history refuses; then
                // the card is not remembered.
                string key = MediaFocusKey(card);
                return ShellNavigationHistory.IsValidFocusRestoreKey(key) ? key : null;
            }
            return string.IsNullOrWhiteSpace(focused.Name) ? null : focused.Name;
        }

        private static string MediaFocusKey(StremioMediaCard card) =>
            $"media:{card.Type}:{card.Id}";

        private FrameworkElement ShellViewRoot(ShellView view) => view switch
        {
            ShellView.Home => HomeView,
            ShellView.Discover => DiscoverView,
            ShellView.Search => searchUsesHomeRows ? HomeView : SearchResultsView,
            ShellView.Library => LibraryView,
            ShellView.Calendar => CalendarView,
            ShellView.Addons => AddonsView,
            ShellView.Settings => SettingsView,
            _ => HomeView,
        };

        // A text box is never restored (it reopens the Xbox on-screen
        // keyboard); the rail and header are chrome, not the route's content.
        private ShellFocusTargetKind ClassifyShellFocus(object? element) =>
            element is TextBox or PasswordBox
                ? ShellFocusTargetKind.TextInput
                : IsDescendantOf(element as DependencyObject, ShellViewRoot(currentShellView))
                    ? ShellFocusTargetKind.Content
                    : ShellFocusTargetKind.Chrome;

        // Only directional moves (D-pad, arrow keys, Tab) count as the user's
        // position. Startup, shortcuts and restore code focus cards
        // programmatically; at cold start Xbox even holds an invisible focus on
        // a Board card, which must not become the place Back returns to.
        private bool shellFocusMoveIsDirectional;

        // The card route still waiting for its cards to load before the entry
        // focus runs again; any directional move by the user cancels it.
        private ShellView? pendingRouteEntryFocus;

        private void ShellHistoryFocus_GettingFocus(object? sender, GettingFocusEventArgs e)
        {
            shellFocusMoveIsDirectional = e.Direction != FocusNavigationDirection.None;
            if (shellFocusMoveIsDirectional)
            {
                pendingRouteEntryFocus = null;
                pendingProfileMenuRouteFocus = null;
            }
            // Leaving a card for the rail keeps that card as the route's
            // position, and so does leaving it for the search box with `0`:
            // the card may have been reached by arrow keys inside its row.
            ShellFocusTargetKind enteredKind = ClassifyShellFocus(e.NewFocusedElement);
            if (ShellFocusMemory.RecordsLeftContent(shellFocusMoveIsDirectional, enteredKind))
                ObserveShellContentFocus(e.OldFocusedElement);
        }

        private void ShellHistoryFocus_GotFocus(object? sender, FocusManagerGotFocusEventArgs e)
        {
            if (shellFocusMoveIsDirectional)
                ObserveShellContentFocus(e.NewFocusedElement);
            shellFocusMoveIsDirectional = false;
        }

        private void ObserveShellContentFocus(object? element)
        {
            if (ClassifyShellFocus(element) != ShellFocusTargetKind.Content)
                return;
            string? key = ShellFocusKey(element);
            shellFocusMemory.Observe(
                ToNavigationDestination(currentShellView),
                ShellFocusTargetKind.Content,
                key);
            RememberMediaControl(key, element);
        }

        private void RememberMediaControl(string? key, object? element)
        {
            if (key is null || element is not Control { DataContext: StremioMediaCard } control)
                return;
            if (mediaFocusControls.Count >= MaxRememberedMediaControls)
                PruneMediaFocusControls();
            mediaFocusControls[key] = new WeakReference<Control>(control);
        }

        private const int MaxRememberedMediaControls = 256;

        // Bounded: lookups fall back to FindMediaControl when an entry is gone.
        private void PruneMediaFocusControls()
        {
            foreach (string key in mediaFocusControls
                .Where(entry => !entry.Value.TryGetTarget(out _))
                .Select(entry => entry.Key)
                .ToArray())
            {
                mediaFocusControls.Remove(key);
            }
            if (mediaFocusControls.Count >= MaxRememberedMediaControls)
                mediaFocusControls.Clear();
        }

        // The key Back restores for the route being left. Leaving through the
        // rail or the search box returns to the last card the user was on;
        // an overlay opened from a header button keeps that button.
        private string? GetShellHistoryFocusKey(bool openerStaysVisible)
        {
            // Inside a card menu, its card (MainPage.HomeNavigation.cs).
            object? focused = FocusBehindMediaCardMenu(FocusManager.GetFocusedElement());
            ShellFocusTargetKind kind = ClassifyShellFocus(focused);
            string? key = ShellFocusKey(focused);
            // The card being opened or left right now is the exact copy to return to.
            if (kind == ShellFocusTargetKind.Content)
            {
                RememberMediaControl(key, focused);
                // Arrow keys inside a list or grid move focus without a
                // direction, so the card focused when leaving is also the
                // route's position for the next LT/RT or rail visit.
                shellFocusMemory.Observe(ToNavigationDestination(currentShellView), kind, key);
            }
            return shellFocusMemory.KeyForHistory(
                ToNavigationDestination(currentShellView),
                kind,
                key,
                openerStaysVisible);
        }

        private Control? RememberedMediaControl(string key)
        {
            if (!mediaFocusControls.TryGetValue(key, out WeakReference<Control>? reference) ||
                !reference.TryGetTarget(out Control? control))
            {
                return null;
            }
            // A recycled container may now show another card.
            return control.DataContext is StremioMediaCard card &&
                string.Equals(MediaFocusKey(card), key, StringComparison.Ordinal) &&
                IsEffectivelyVisibleWithin(control, this)
                    ? control
                    : null;
        }

        private void RestoreShellFocus(string? key)
        {
            _ = Dispatcher.RunAsync(Windows.UI.Core.CoreDispatcherPriority.Normal, () =>
            {
                Control? target = null;
                if (!string.IsNullOrWhiteSpace(key) && key.StartsWith("media:", StringComparison.Ordinal))
                {
                    string[] parts = key.Split(':', 3);
                    if (parts.Length == 3)
                    {
                        target = RememberedMediaControl(key) ??
                            FindMediaControl(ApplicationShell, parts[1], parts[2]);
                    }
                }
                else if (!string.IsNullOrWhiteSpace(key))
                {
                    target = FindName(key) as Control;
                }

                // A card that left the tree or a control that refuses focus
                // must not leave the focus engine to pick a random control.
                // MainPage_GettingFocus keeps this inside an open overlay; the
                // route's own rail item is the last resort.
                if ((target is null || !TryFocusControl(target)) &&
                    !TryFocusControl(DefaultFocusControl(currentShellView)) &&
                    SelectedNavButton(currentShellView) is { } selected)
                {
                    TryFocusControl(selected);
                }
            });
        }

        // Only searches visible subtrees: a Board row can hold the same title
        // as Discover or Search, and the collapsed Home copy cannot take focus.
        private static Control? FindMediaControl(
            DependencyObject root,
            string type,
            string id)
        {
            int count = VisualTreeHelper.GetChildrenCount(root);
            for (int index = 0; index < count; index++)
            {
                DependencyObject child = VisualTreeHelper.GetChild(root, index);
                if (child is UIElement { Visibility: not Visibility.Visible })
                    continue;
                if (child is Control { DataContext: StremioMediaCard card } control &&
                    string.Equals(card.Type, type, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(card.Id, id, StringComparison.Ordinal))
                {
                    return control;
                }

                Control? nested = FindMediaControl(child, type, id);
                if (nested is not null)
                    return nested;
            }
            return null;
        }

        private Control DefaultFocusControl(ShellView view) => view switch
        {
            ShellView.Home => FirstHomeContentFocusControl() ?? HomeNavButton,
            ShellView.Discover => FirstFocusableItemControl(DiscoverGrid) ?? DiscoverGrid,
            ShellView.Search => FirstFocusableItemControl(SearchResultsGrid) ??
                (SearchRetryButton.Visibility == Visibility.Visible
                    ? SearchRetryButton
                    : SearchResultsGrid),
            ShellView.Library => FirstFocusableItemControl(LibraryGrid) ?? LibraryGrid,
            // The item focused last, else the first control in the content,
            // as official useContentGamepadNavigation focuses elements[0]
            // (Selector's Previous) when nothing has focus. Always on screen.
            ShellView.Calendar => FocusedCalendarItem() ??
                CalendarMonthButton(StremioCalendarMonthButton.Previous),
            ShellView.Addons => AddonsNavButton,
            // Never an account action: A on Sign out signs out with no prompt.
            ShellView.Settings => GeneralSettingsNavButton,
            _ => HomeNavButton,
        };

        private Control? SelectedNavButton(ShellView view) => view switch
        {
            ShellView.Home => HomeNavButton,
            ShellView.Discover => DiscoverNavButton,
            ShellView.Library => LibraryNavButton,
            ShellView.Calendar => CalendarNavButton,
            ShellView.Addons => AddonsNavButton,
            ShellView.Settings => SettingsNavButton,
            _ => null,
        };

        private Control? FirstHomeContentFocusControl()
        {
            if (ContinueWatchingSection.Visibility == Visibility.Visible)
            {
                Control? continueWatching = FirstFocusableItemControl(ContinueWatchingList);
                if (continueWatching is not null)
                    return continueWatching;
            }

            ListView? firstCatalogList = FindVisualDescendant<ListView>(HomeCatalogRowsControl);
            return firstCatalogList is null
                ? FindVisualDescendant<Button>(HomeCatalogRowsControl)
                : FirstFocusableItemControl(firstCatalogList) ??
                    FindVisualDescendant<Button>(HomeCatalogRowsControl);
        }

        private static Control? FirstFocusableItemControl(ListViewBase list) =>
            FocusableItemControl(list, 0);

        private static Control? FocusableItemControl(ListViewBase list, int index)
        {
            if (list.Visibility != Visibility.Visible || index < 0 || index >= list.Items.Count)
                return null;

            list.ScrollIntoView(list.Items[index]);
            list.UpdateLayout();
            DependencyObject? container = list.ContainerFromIndex(index);
            return container is null
                ? FindVisualDescendant<Button>(list)
                : FindVisualDescendant<Button>(container);
        }

        private string DefaultFocusKey(ShellView view) =>
            DefaultFocusControl(view).Name;

        private static ShellNavigationDestination ToNavigationDestination(ShellView view) =>
            view switch
            {
                ShellView.Home => ShellNavigationDestination.Board,
                ShellView.Discover => ShellNavigationDestination.Discover,
                ShellView.Search => ShellNavigationDestination.Search,
                ShellView.Library => ShellNavigationDestination.Library,
                ShellView.Calendar => ShellNavigationDestination.Calendar,
                ShellView.Addons => ShellNavigationDestination.Addons,
                ShellView.Settings => ShellNavigationDestination.Settings,
                _ => ShellNavigationDestination.Board,
            };

        private static bool TryMapNavigationDestination(
            ShellNavigationDestination destination,
            out ShellView view)
        {
            view = destination switch
            {
                ShellNavigationDestination.Board => ShellView.Home,
                ShellNavigationDestination.Discover => ShellView.Discover,
                ShellNavigationDestination.Search => ShellView.Search,
                ShellNavigationDestination.Library => ShellView.Library,
                ShellNavigationDestination.Calendar => ShellView.Calendar,
                ShellNavigationDestination.Addons => ShellView.Addons,
                ShellNavigationDestination.Settings => ShellView.Settings,
                _ => ShellView.Home,
            };
            return !ShellNavigationHistory.IsOverlay(destination);
        }

        private void PushShellOverlay(ShellNavigationDestination destination)
        {
            if (!ShellNavigationHistory.IsOverlay(destination) ||
                shellNavigationHistory.Current.Destination == destination)
            {
                return;
            }

            shellNavigationHistory.CaptureFocus(
                GetShellHistoryFocusKey(openerStaysVisible: true));
            shellNavigationHistory.Navigate(destination);
        }

        private string? PopShellOverlay(ShellNavigationDestination destination)
        {
            if (shellNavigationHistory.Current.Destination != destination)
                return null;

            ShellNavigationTransition transition = shellNavigationHistory.GoBack();
            if (transition.Current is not null &&
                TryMapNavigationDestination(transition.Current.Destination, out ShellView view))
            {
                ShowShellView(view);
            }
            return transition.FocusRestoreKey;
        }

        private static SolidColorBrush CreateShellBrush(
            byte alpha,
            byte red,
            byte green,
            byte blue) =>
            new(Color.FromArgb(alpha, red, green, blue));

        // The shared focus ring of App.xaml's Stremio*Style setters (StremioFocusRingBrush), for
        // controls built in code; a resource cast does not survive Release NativeAOT.
        private static void ApplyShellFocusRing(Control control)
        {
            control.FocusVisualPrimaryBrush = new SolidColorBrush(Colors.White);
            control.FocusVisualSecondaryBrush = new SolidColorBrush(Colors.Transparent);
            control.FocusVisualPrimaryThickness = new Thickness(2);
            control.FocusVisualSecondaryThickness = new Thickness(1);
        }

        // The system ToggleSwitch template rings its SwitchAreaGrid (Control.IsTemplateFocusTarget),
        // which has no corner radius, so its focus ring was the only square one in Settings.
        private void ToggleSwitchFocusRing_Loaded(object sender, RoutedEventArgs e)
        {
            if (sender is DependencyObject toggle && FindSwitchAreaGrid(toggle) is Grid area)
                area.CornerRadius = new CornerRadius(8);
        }

        private static Grid? FindSwitchAreaGrid(DependencyObject root)
        {
            int count = VisualTreeHelper.GetChildrenCount(root);
            for (int index = 0; index < count; index++)
            {
                DependencyObject child = VisualTreeHelper.GetChild(root, index);
                if (child is Grid { Name: "SwitchAreaGrid" } area)
                    return area;
                if (FindSwitchAreaGrid(child) is Grid nested)
                    return nested;
            }
            return null;
        }

        private static string GetComboTag(ComboBox comboBox, string fallback)
        {
            if (comboBox.SelectedItem is not ComboBoxItem selected)
                return fallback;
            return selected.Tag?.ToString() ?? selected.Content?.ToString() ?? fallback;
        }

        private static void SelectComboTag(ComboBox comboBox, string tag)
        {
            foreach (object item in comboBox.Items)
            {
                if (item is ComboBoxItem option &&
                    string.Equals(
                        option.Tag?.ToString(),
                        tag,
                        StringComparison.OrdinalIgnoreCase))
                {
                    comboBox.SelectedItem = option;
                    return;
                }
            }
        }

        private async void PosterImage_Loaded(object sender, RoutedEventArgs e)
        {
            if (sender is not Image image)
                return;

            StremioMediaCard? card = image.Tag as StremioMediaCard ??
                image.DataContext as StremioMediaCard;
            if (card is null)
                return;
            image.Tag = card;
            CardImageLoader.InitializePosterRetryState(image, card);
            await cardImageLoader.LoadPosterImageAsync(image, card);
        }

        private async void PosterImage_DataContextChanged(
            FrameworkElement sender,
            DataContextChangedEventArgs args)
        {
            if (sender is not Image image)
                return;

            image.Source = null;
            image.Tag = null;
            if (args.NewValue is not StremioMediaCard card)
                return;

            image.Tag = card;
            CardImageLoader.InitializePosterRetryState(image, card);
            await cardImageLoader.LoadPosterImageAsync(image, card);
        }

        private async void PosterImage_ImageOpened(object sender, RoutedEventArgs e)
        {
            if (sender is not Image image ||
                image.Tag is not StremioMediaCard card)
            {
                return;
            }

            CardImageLoader.ResetPosterRetryCount(image);
            initialPosterLoadCompletion?.TrySetResult(true);
            await AppendRuntimeDiagnosticAsync(
                $"Poster image opened: {card.Id}",
                exception: null);
        }

        private async void PosterImage_ImageFailed(
            object sender,
            ExceptionRoutedEventArgs e)
        {
            if (sender is not Image image ||
                image.Tag is not StremioMediaCard card)
            {
                return;
            }

            await AppendRuntimeDiagnosticAsync(
                $"Poster image control failed: {card.Id}: {e.ErrorMessage}",
                exception: null);
            await cardImageLoader.RetryPosterImageAsync(image, card);
        }

        private static T? FindVisualDescendant<T>(DependencyObject root)
            where T : DependencyObject
        {
            int count = VisualTreeHelper.GetChildrenCount(root);
            for (int index = 0; index < count; index++)
            {
                DependencyObject child = VisualTreeHelper.GetChild(root, index);
                if (child is T match)
                    return match;
                T? nested = FindVisualDescendant<T>(child);
                if (nested is not null)
                    return nested;
            }
            return null;
        }

        private static T? FindVisualAncestor<T>(DependencyObject? element)
            where T : DependencyObject
        {
            for (DependencyObject? current = element;
                 current is not null;
                 current = VisualTreeHelper.GetParent(current))
            {
                if (current is T match)
                    return match;
            }

            return null;
        }

        public async Task HandleProtocolUriAsync(Uri uri)
        {
            ArgumentNullException.ThrowIfNull(uri);
            InitializeShell();
            if (!StremioProtocolScheme.IsSupported(
                    uri.Scheme,
                    StremioProtocolChannel.AllowsQaProtocol))
            {
                NavigateToShellView(ShellView.Home);
                HomeCatalogStatusText.Text = Localized(
                    "InvalidLinkStatus",
                    "Invalid link");
                HomeCatalogStatusPanel.Visibility = Visibility.Visible;
                return;
            }

            Uri normalizedUri = NormalizeQaProtocolUri(uri);
            if (AddonRequestBuilder.TryConvertAddonDeepLink(
                    normalizedUri,
                    out Uri? manifestUri) &&
                manifestUri is not null)
            {
                await InstallAddonFromProtocolUriAsync(manifestUri);
                return;
            }

            if (StremioDeepLinkParser.TryParseSearchUri(
                    normalizedUri,
                    out StremioSearchLink? searchLink) &&
                searchLink is not null)
            {
                SearchTextBox.Text = searchLink.Query;
                await RunSearchAsync();
                return;
            }

            if (StremioDeepLinkParser.TryParseDetailUri(
                    normalizedUri,
                    out StremioDetailLink? detailLink) &&
                detailLink is not null)
            {
                var preview = new AddonMetaPreview(
                    detailLink.MetaId,
                    detailLink.Type,
                    detailLink.MetaId,
                    null,
                    null,
                    null,
                    string.Empty,
                    string.Empty,
                    string.Empty,
                    null,
                    []);
                var card = new StremioMediaCard(preview)
                {
                    ResumeVideoId = detailLink.VideoId ?? string.Empty,
                };
                // Official /detail/:type/:id/:videoId shows the streams page
                // of that video, and its back button opens the list on the
                // video's own season. A link without a video, a movie and a
                // video that is no episode of a season open as before.
                await OpenMediaDetailsAsync(card, detailLink.VideoId);
                return;
            }

            NavigateToShellView(ShellView.Home);
            HomeCatalogStatusText.Text = Localized(
                "InvalidLinkStatus",
                "Invalid link");
            HomeCatalogStatusPanel.Visibility = Visibility.Visible;
        }

        private static Uri NormalizeQaProtocolUri(Uri uri)
            => StremioProtocolScheme.Normalize(
                uri,
                StremioProtocolChannel.AllowsQaProtocol);

        private void FullScreenShellButton_Click(object sender, RoutedEventArgs e)
        {
            ApplicationView view = ApplicationView.GetForCurrentView();
            if (view.IsFullScreenMode)
                view.ExitFullScreenMode();
            else
                view.TryEnterFullScreenMode();
        }

        private enum ShellView
        {
            Home,
            Discover,
            Search,
            Library,
            Calendar,
            Addons,
            Settings,
        }
    }
}
