using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using Stremio.Navigation;
using Stremio.Presentation;
using Windows.Foundation;
using Windows.System.Profile;
using Windows.UI.Core;
using Windows.UI.ViewManagement;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Media;

namespace Stremio;

public sealed partial class MainPage
{
    private ShellLayoutMetrics? shellLayout;
    private ShellLayoutContext? loggedLayoutContext;
    private XamlRoot? layoutRoot;
    private ApplicationView? layoutView;
    private UISettings? layoutUiSettings;
    private bool layoutListening;
    private bool layoutUpdateQueued;
    private bool safeFocusQueued;
    private long layoutGeneration;
    private readonly HashSet<FrameworkElement> adaptiveCards = new();
    private readonly HashSet<ListView> homeCatalogLists = new();
    private readonly ConditionalWeakTable<FrameworkElement, TextLayoutBaseline> textLayoutBaselines = new();
    private readonly ConditionalWeakTable<Button, PosterLayoutBaseline> posterBaselines = new();
    private readonly Dictionary<Grid, double> adaptiveSettingsRows = new();
    private readonly Dictionary<FrameworkElement, double> settingsWidthBaselines = new();
    private (ShellLayoutMetrics Layout, double FontSize, double Width)? addonActionWordWidth;

    private sealed record TextLayoutBaseline(double Height, double MinHeight, double FontSize,
        double MinWidth, TextWrapping Wrapping, int MaxLines);
    private sealed record PosterLayoutBaseline(double Height, double TitleHeight);

    private void InitializeResponsiveLayout()
    {
        if (layoutListening)
            return;
        layoutListening = true;
        layoutRoot = XamlRoot;
        layoutView = ApplicationView.GetForCurrentView();
        layoutUiSettings = new UISettings();
        if (layoutRoot is not null)
            layoutRoot.Changed += LayoutRoot_Changed;
        layoutView.VisibleBoundsChanged += LayoutVisibleBounds_Changed;
        layoutUiSettings.TextScaleFactorChanged += LayoutTextScale_Changed;
        ApplicationShell.GotFocus += ResponsiveShell_GotFocus;
        PlaybackRecoveryActions.LayoutUpdated += PlaybackRecoveryActions_LayoutUpdated;
        ApplyResponsiveLayout();
    }

    private void ShutdownResponsiveLayout()
    {
        layoutListening = false;
        layoutGeneration++;
        ApplicationShell.GotFocus -= ResponsiveShell_GotFocus;
        PlaybackRecoveryActions.LayoutUpdated -= PlaybackRecoveryActions_LayoutUpdated;
        if (layoutRoot is not null)
            layoutRoot.Changed -= LayoutRoot_Changed;
        if (layoutView is not null)
            layoutView.VisibleBoundsChanged -= LayoutVisibleBounds_Changed;
        if (layoutUiSettings is not null)
            layoutUiSettings.TextScaleFactorChanged -= LayoutTextScale_Changed;
        layoutRoot = null;
        layoutView = null;
        layoutUiSettings = null;
        adaptiveCards.Clear();
        homeCatalogLists.Clear();
        shellLayout = null;
        loggedLayoutContext = null;
    }

    private void ApplicationShell_SizeChanged(object sender, SizeChangedEventArgs e) => QueueResponsiveLayout();
    private void LayoutRoot_Changed(XamlRoot sender, XamlRootChangedEventArgs args) => QueueResponsiveLayout();
    private void LayoutVisibleBounds_Changed(ApplicationView sender, object args) => QueueResponsiveLayout();
    private void LayoutTextScale_Changed(UISettings sender, object args)
        => _ = Dispatcher.RunAsync(CoreDispatcherPriority.Normal, QueueResponsiveLayout);

    private void QueueResponsiveLayout()
    {
        if (!layoutListening || layoutUpdateQueued)
            return;
        layoutUpdateQueued = true;
        _ = Dispatcher.RunAsync(CoreDispatcherPriority.Normal, () =>
        {
            layoutUpdateQueued = false;
            if (layoutListening)
                ApplyResponsiveLayout();
        });
    }

    private void ApplyResponsiveLayout()
    {
        double width = ApplicationShell.ActualWidth;
        double height = ApplicationShell.ActualHeight;
        Rect window = Window.Current.Bounds;
        Rect visible = layoutView?.VisibleBounds ?? window;
        // Both rectangles use view pixels in the same CoreWindow coordinate space.
        var insets = new ShellInsets(
            Math.Max(0, visible.Left - window.Left), Math.Max(0, visible.Top - window.Top),
            Math.Max(0, window.Right - visible.Right), Math.Max(0, window.Bottom - visible.Bottom));
        var context = new ShellLayoutContext(width, height,
            AnalyticsInfo.VersionInfo.DeviceFamily == "Windows.Xbox",
            layoutUiSettings?.TextScaleFactor ?? 1, insets, layoutRoot?.RasterizationScale ?? 1);
        if (!ShellLayoutPolicy.TryResolve(context, out ShellLayoutMetrics? resolved) || resolved is null)
            return;
        if (loggedLayoutContext != context)
        {
            loggedLayoutContext = context;
            string diagnostic = $"Shell layout: device={(resolved.IsTelevision ? "TV" : "Desktop")}; " +
                $"root={width:F1}x{height:F1}; usable={resolved.Width:F1}x{resolved.Height:F1}; " +
                $"raster={context.RasterizationScale:F2}; text={resolved.TextScaleFactor:F2}; " +
                $"safe={resolved.SafeInsets}; playerSafe={resolved.PlayerSafeInsets}; state={resolved.GridState}";
            App.AppendEarlyDiagnostic(diagnostic);
            DebugNetworkTrace.TryAppend(diagnostic);
        }
        if (resolved == shellLayout)
            return;

        string? focusKey = GetCurrentShellFocusKey();
        FrameworkElement? focused = FocusManager.GetFocusedElement() as FrameworkElement;
        bool templatesChanged = shellLayout is not null && shellLayout.GridState != resolved.GridState;
        var scrollPositions = CaptureLayoutScrollPositions();
        shellLayout = resolved;
        long generation = ++layoutGeneration;
        wideShellLayout = resolved.Wide;

        ApplyResponsiveTypography(ApplicationShell, resolved);
        Thickness safe = ToThickness(resolved.SafeInsets);
        // TV surfaces reach the edges. Insets belong to essential content and focus,
        // rather than clipping the entire shell to a smaller rectangle.
        ShellSafeContent.Margin = resolved.IsTelevision ? new Thickness(0) : safe;
        ShellViewsGrid.Margin = resolved.IsTelevision ? new Thickness(0, 0, safe.Right, 0) : new Thickness(0);
        Thickness playerSafe = ToThickness(resolved.PlayerSafeInsets);
        playbackService?.UpdateSubtitleLayout(new ShellInsets(
            playerSafe.Left / width, playerSafe.Top / height, playerSafe.Right / width, playerSafe.Bottom / height), resolved.TextScaleFactor);
        MediaDetailsContent.Margin = safe;
        MediaDetailsHeaderActions.Margin = AddInsets(safe, new Thickness(0, resolved.HeaderButtonTop, resolved.HeaderPadding, 0));
        ApplyPlaybackRecoveryActionsLayout();
        ErrorDetailsContent.Margin = resolved.IsTelevision ? playerSafe : AddInsets(safe, new Thickness(resolved.Compact ? 16 : 72));
        ErrorDetailsContent.Padding = new Thickness(resolved.Compact ? 16 : 32);

        ApplyNavigationLayout(resolved);
        ApplyCatalogLayout(resolved);
        ApplySettingsLayout(resolved);
        ApplyDetailsLayout(resolved);
        ApplyPlayerLayout(resolved);
        QueueSubtitleOverlayLayout();
        ApplyAddonLayout(resolved);
        ShellLayoutTrigger.Publish(resolved);
        foreach (FrameworkElement card in adaptiveCards.ToArray())
            ApplyAdaptiveCard(card, resolved);
        foreach (ListView list in homeCatalogLists.ToArray())
            ApplyHomeCatalogListLayout(list, resolved);
        ResizeCalendarCells();

        _ = Dispatcher.RunAsync(CoreDispatcherPriority.Low, () =>
        {
            if (!layoutListening || generation != layoutGeneration)
                return;
            if (templatesChanged)
                foreach (var position in scrollPositions)
                    position.View.ChangeView(position.Horizontal, position.Vertical, null, true);
            RestoreResponsiveFocus(focused, focusKey);
            QueueSafeFocus();
        });
    }

    private static Thickness ToThickness(ShellInsets insets) => new(insets.Left, insets.Top, insets.Right, insets.Bottom);
    private static Thickness AddInsets(Thickness a, Thickness b) => new(a.Left + b.Left, a.Top + b.Top, a.Right + b.Right, a.Bottom + b.Bottom);

    private void ApplyNavigationLayout(ShellLayoutMetrics m)
    {
        bool wide = m.Wide;
        bool tv = m.IsTelevision;
        NavigationRailColumn.Width = new GridLength(m.NavigationWidth + (tv ? m.SafeInsets.Left : 0));
        // On TV the rail ScrollViewer spans the whole rail width: the focused
        // route's label is wider than its button, and the viewport clips it.
        // It starts NavigationSafeOverlap inside the safe inset, which puts the
        // icons on the TV-safe line and gives the content that width.
        NavigationRailGrid.Padding = tv ? new Thickness(m.SafeInsets.Left - m.NavigationSafeOverlap, m.SafeInsets.Top + 8, 0, 0) : wide ? new Thickness(10, 16, 10, 16) : new Thickness(8, 14, 8, 14);
        NavigationRailScrollViewer.Padding = tv ? new Thickness(0, 0, 0, m.SafeInsets.Bottom + 8) : new Thickness(0);
        NavigationRailScrollViewer.BringIntoViewOnFocusChange = !tv;
        NavigationLogoRow.Height = new GridLength(tv ? m.HeaderButtonTop + m.NavigationStep - 8 : wide ? 78 : 68);
        StremioLogoImage.Width = StremioLogoImage.Height = tv ? 32 : wide ? 40 : 36;
        // TV: the logo sits on the header line (the rail starts SafeInsets.Top + 8 down) and the first
        // icon one NavigationStep below it, so logo and icons keep one rhythm.
        StremioLogoImage.Margin = new Thickness(0, tv ? m.HeaderButtonTop - 4 : wide ? 9 : 8, 0, 0);
        Grid[] items = { HomeNavItem, DiscoverNavItem, LibraryNavItem, CalendarNavItem, AddonsNavItem, SettingsNavItem };
        Border[] indicators = { HomeNavSelectionIndicator, DiscoverNavSelectionIndicator, LibraryNavSelectionIndicator, CalendarNavSelectionIndicator, AddonsNavSelectionIndicator, SettingsNavSelectionIndicator };
        Button[] buttons = { HomeNavButton, DiscoverNavButton, LibraryNavButton, CalendarNavButton, AddonsNavButton, SettingsNavButton };
        TextBlock[] labels = { HomeNavSelectedLabel, DiscoverNavSelectedLabel, LibraryNavSelectedLabel, CalendarNavSelectedLabel, AddonsNavSelectedLabel, SettingsNavSelectedLabel };
        Viewbox[] labelFits = { HomeNavSelectedLabelFit, DiscoverNavSelectedLabelFit, LibraryNavSelectedLabelFit, CalendarNavSelectedLabelFit, AddonsNavSelectedLabelFit, SettingsNavSelectedLabelFit };
        // A TV label may use the full rail width, centered under its button.
        double labelOverhang = (m.NavigationRailWidth - m.NavigationButtonSize) / 2;
        for (int i = 0; i < items.Length; i++)
        {
            items[i].Width = indicators[i].Width = indicators[i].Height = buttons[i].Width = buttons[i].Height = m.NavigationButtonSize;
            items[i].Height = m.NavigationStep;
            indicators[i].VerticalAlignment = buttons[i].VerticalAlignment = tv ? VerticalAlignment.Top : VerticalAlignment.Stretch;
            labelFits[i].Margin = tv ? new Thickness(-labelOverhang, m.NavigationButtonSize, -labelOverhang, 0) : new Thickness(2, wide ? 55 : 48, 2, 0);
            labels[i].FontSize = tv ? 14 : wide ? 12 : 11;
            labels[i].TextWrapping = TextWrapping.NoWrap;
            // TV labels sit below the button, so the icon is centred in it, its indicator and focus ring;
            // desktop keeps the bottom 10 px for the selected label inside the button.
            if (buttons[i].Content is Grid icon)
            {
                icon.Width = icon.Height = tv ? 24 : 31;
                icon.Margin = new Thickness(0, 0, 0, tv ? 0 : 10);
            }
        }
        ShellHeaderRow.Height = new GridLength(m.HeaderHeight + (tv ? m.SafeInsets.Top : 0));
        ShellHeaderGrid.Padding = new Thickness(m.HeaderPadding, tv ? m.SafeInsets.Top : 0,
            m.HeaderPadding + (tv ? m.SafeInsets.Right : 0), 0);
        SearchColumn.Width = new GridLength(m.SearchWidth);
        SearchContainer.Height = m.SearchHeight;
        SearchContainer.CornerRadius = new CornerRadius(m.SearchHeight / 2);
        SearchLeadingColumn.Width = new GridLength(m.SearchLeadingWidth);
        SearchSuggestionsPanel.Width = m.SearchWidth;
        SearchSuggestionsPanel.MaxHeight = m.SuggestionsMaxHeight;
        SearchSuggestionsPanel.Margin = new Thickness(m.HeaderPadding + m.SearchLeadingWidth,
            m.SuggestionsTop + (tv ? m.SafeInsets.Top : 0), 0, 0);
        // Always full screen on the console (see ApplyPlayerLayout).
        ShellFullScreenButton.Visibility = MediaDetailsFullScreenButton.Visibility =
            tv ? Visibility.Collapsed : Visibility.Visible;
    }

    private void ApplyCatalogLayout(ShellLayoutMetrics m)
    {
        bool wide = m.Wide;
        HomeView.Padding = m.IsTelevision ? new Thickness(16, 0, 0, 0) : wide ? new Thickness(16, 0, 24, 24) : new Thickness(14, 0, 21, 21);
        HomeView.Margin = m.IsTelevision ? new Thickness(0, 0, -m.SafeInsets.Right, 0) : new Thickness(0);
        HomeScrollContent.Margin = m.IsTelevision ? new Thickness(0, 0, 0, m.SafeInsets.Bottom + 16) : new Thickness(0);
        HomeScrollViewer.BringIntoViewOnFocusChange = !m.IsTelevision;
        HomeCatalogStatusPanel.Margin = m.IsTelevision ? new Thickness(0, 0, m.SafeInsets.Right + 16, 22) : new Thickness(0, 0, 0, 22);
        ContinueWatchingHeadingGrid.Margin = m.IsTelevision ? new Thickness(8, 0, m.SafeInsets.Right + 16, 6) : new Thickness(14, 0, 14, 14);
        ContinueWatchingHeadingText.FontSize = m.IsTelevision ? 22 : 27;
        HomeCatalogRowsControl.MaxWidth = double.PositiveInfinity;
        HomeCatalogRowsControl.HorizontalAlignment = HorizontalAlignment.Stretch;
        DiscoverFilterRow.Height = m.FlexibleText ? GridLength.Auto : new GridLength(wide ? 96 : 84);
        DiscoverFilterRow.MinHeight = m.IsTelevision ? 72 : wide ? 96 : 84;
        DiscoverFilterBar.Margin = new Thickness(m.ContentPadding, m.ContentPadding, 0, m.FlexibleText ? 12 : 0);
        DiscoverFilterScroll.HorizontalScrollMode = m.FlexibleText ? ScrollMode.Disabled : ScrollMode.Enabled;
        DiscoverFilterScroll.HorizontalScrollBarVisibility = m.FlexibleText ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Hidden;
        DiscoverFilterScroll.MaxHeight = m.FlexibleText ? Math.Max(80, m.Height * .4) : double.PositiveInfinity;
        DiscoverFilterScroll.VerticalScrollMode = m.FlexibleText ? ScrollMode.Enabled : ScrollMode.Disabled;
        // TV: the grid's last trailing gap reaches past the padding, so the last poster ends on it.
        DiscoverGrid.Margin = new Thickness(m.ContentPadding, 0,
            m.IsTelevision ? m.ContentPadding - m.TelevisionCatalogGap : 0, m.IsTelevision ? 0 : m.ContentPadding);
        SearchResultsGrid.Margin = LibraryGrid.Margin =
            new Thickness(0, 0, m.IsTelevision ? -m.TelevisionCatalogGap : 0, 0);
        DiscoverPreviewColumn.Width = new GridLength(m.PreviewWidth);
        DiscoverPreviewPanel.Width = wide ? 464 : 406;
        DiscoverPreviewPanel.Margin = new Thickness(wide ? 24 : 21, 0, 0, 0);
        DiscoverPreviewPanel.Visibility = m.PreviewVisible && discoverPreviewCard is not null ? Visibility.Visible : Visibility.Collapsed;
        // A narrow window has no preview pane: nothing loads for it. Widening
        // shows the focused card's preview.
        if (!m.PreviewVisible)
            ClearDiscoverPreview();
        else if (discoverPreviewCard is null && currentShellView == ShellView.Discover &&
            FocusManager.GetFocusedElement() is FrameworkElement { DataContext: StremioMediaCard focusedCard })
            _ = UpdateDiscoverPreviewAsync(focusedCard);
        foreach (Control control in new Control[] { DiscoverTypeCombo, DiscoverCatalogCombo }.Concat(discoverExtraControls.Values))
        {
            control.Width = wide ? 240 : 210;
            control.Height = m.FlexibleText ? double.NaN : wide ? 48 : 42;
            control.MinHeight = m.IsTelevision ? 40 : 42;
            control.Margin = new Thickness(0, 0, wide ? 24 : 21, 0);
        }
        DiscoverGrid.MaxWidth = SearchResultsGrid.MaxWidth = LibraryGrid.MaxWidth = m.IsTelevision ? m.TelevisionCatalogMaxWidth : double.PositiveInfinity;
        DiscoverGrid.HorizontalAlignment = SearchResultsGrid.HorizontalAlignment = LibraryGrid.HorizontalAlignment = m.IsTelevision ? HorizontalAlignment.Left : HorizontalAlignment.Stretch;
        SearchResultsView.Padding = LibraryView.Padding = new Thickness(m.ContentPadding, m.ContentPadding, m.ContentPadding, m.IsTelevision ? 0 : m.ContentPadding);
        foreach (var grid in new[] { DiscoverGrid, SearchResultsGrid, LibraryGrid, CalendarGrid })
        {
            grid.Padding = m.IsTelevision ? new Thickness(0, 6, 0, m.SafeInsets.Bottom + 16) : new Thickness(0);
            ScrollViewer.SetBringIntoViewOnFocusChange(grid, !m.IsTelevision);
        }
        SearchResultsTitle.FontSize = m.IsTelevision ? 22 : 27;
        LibraryTypeCombo.Height = m.FlexibleText ? double.NaN : wide ? 44 : 42;
        // TV: the six sort chips fit one row beside a narrower type picker. With 16 px type the
        // English labels measure 450 px and the row has 650 px inside the right safe inset; the
        // chips take 642 at 12 px side padding, 8 px apart, with no minimum width.
        LibraryTypeCombo.Width = m.IsTelevision ? 132 : 164;
        LibraryTypeColumn.Width = new GridLength(LibraryTypeCombo.Width + 1);
        LibrarySortScroller.Margin = new Thickness(m.IsTelevision ? 9 : 17, -4, 0, 0);
        Button[] sortChips = { LastWatchedSortButton, AscendingSortButton, DescendingSortButton, MostWatchedSortButton, WatchedSortButton, NotWatchedSortButton };
        for (int i = 0; i < sortChips.Length; i++)
        {
            sortChips[i].Padding = m.IsTelevision ? new Thickness(12, 7, 12, 7) : new Thickness(20, 7, 20, 7);
            sortChips[i].Margin = new Thickness(i == 0 ? 0 : m.IsTelevision ? 8 : 10, 0, 0, 0);
        }
        LastWatchedSortButton.MinWidth = m.IsTelevision ? 0 : 140;
        CalendarView.Padding = m.IsTelevision ? new Thickness(16, 0, 16, 0) : wide ? new Thickness(24, 0, 18, 24) : new Thickness(21, 0, 16, 22);
        CalendarListColumn.Width = new GridLength(m.CalendarListWidth);
        CalendarReleaseList.Visibility = m.CalendarListVisible ? Visibility.Visible : Visibility.Collapsed;
        CalendarMainGrid.RowDefinitions[0].Height = m.FlexibleText ? GridLength.Auto : new GridLength(59);
        CalendarMainGrid.RowDefinitions[1].Height = m.FlexibleText ? GridLength.Auto : new GridLength(36);
        CalendarMainGrid.RowDefinitions[0].MinHeight = 59;
        CalendarMainGrid.RowDefinitions[1].MinHeight = 36;
        CalendarMonthSelector.Width = m.FlexibleText ? Math.Min(600, m.Width - m.NavigationWidth - 2 * m.ContentPadding) : 320;
        CalendarMonthSelector.ColumnDefinitions[1].Width = m.FlexibleText ? new GridLength(1, GridUnitType.Star) : new GridLength(128);
        CalendarMonthSelector.ColumnDefinitions[0].Width = CalendarMonthSelector.ColumnDefinitions[2].Width =
            m.FlexibleText ? GridLength.Auto : new GridLength(1, GridUnitType.Star);
        foreach (Button monthButton in CalendarMonthSelector.Children.OfType<Button>())
            monthButton.Width = m.FlexibleText ? Math.Max(96, 64 + 42 * m.TextScaleFactor) : 96;
        LibraryFilterRow.Height = GridLength.Auto;
        LibraryFilterRow.MinHeight = 64;
        double continueHeight = m.IsTelevision ? m.PosterRowHeight : 300 + Math.Ceiling(48 * (m.TextScaleFactor - 1));
        ContinueWatchingHost.Height = ContinueWatchingList.Height = continueHeight;
        ContinueWatchingList.MaxWidth = double.PositiveInfinity;
        ContinueWatchingList.Padding = m.IsTelevision ? new Thickness(6, 4, m.SafeInsets.Right + 16, 4) : new Thickness(0);
        ScrollViewer.SetBringIntoViewOnFocusChange(ContinueWatchingList, !m.IsTelevision);
    }

    private bool IsDiscoverPreviewEnabled => shellLayout?.PreviewVisible ?? false;

    private void ApplySettingsLayout(ShellLayoutMetrics m)
    {
        SettingsView.Padding = m.IsTelevision ? new Thickness(16, 0, 16, 0) : new Thickness(21, 0, 26, 26);
        SettingsScrollViewer.Padding = SettingsNavigationScrollViewer.Padding =
            m.IsTelevision ? new Thickness(0, 0, 0, m.SafeInsets.Bottom + 16) : new Thickness(0);
        SettingsScrollViewer.BringIntoViewOnFocusChange = SettingsNavigationScrollViewer.BringIntoViewOnFocusChange = !m.IsTelevision;
        // TV: the measured desktop gaps between sections (54 px, a separator 100 px under Interface)
        // left near screen-high blank bands at TV scale; the order and dividers stay, closer together.
        bool tv = m.IsTelevision;
        GeneralSettingsSection.Margin = new Thickness(0, 16, 0, tv ? 32 : 54);
        GeneralSettingsDivider.Margin = new Thickness(0, tv ? 24 : 42, 0, 0);
        GeneralSettingsLinks.Margin = new Thickness(0, tv ? 24 : 43, 0, 0);
        InterfaceSettingsSection.Margin = new Thickness(0, 0, 0, tv ? 32 : 43);
        InterfaceSettingsSeparator.Margin = new Thickness(0, tv ? 32 : 100, 0, 0);
        PlayerSettingsSection.Margin = StreamingSettingsSection.Margin = new Thickness(0, 0, 0, tv ? 32 : 54);
        SubtitlesSettingsHeading.Margin = new Thickness(0, tv ? 30 : 54, 0, 0);
        // Always full screen on the console: the fullscreen option and shortcut change nothing there.
        EscapeFullscreenRow.Visibility = ToggleFullscreenShortcutRow.Visibility =
            tv ? Visibility.Collapsed : Visibility.Visible;
        Button[] sectionButtons = { GeneralSettingsNavButton, InterfaceSettingsNavButton, PlayerSettingsNavButton, StreamingSettingsNavButton, ShortcutsSettingsNavButton };
        SettingsSectionNavigationLayout sectionNavigation = m.SettingsSectionNavigation(WidestSettingsSectionWord(sectionButtons));
        SettingsNavigationColumn.Width = new GridLength(sectionNavigation.ColumnWidth);
        // The viewport below the header, less the scroller's TV bottom gap (safe inset + 16, of which
        // m.Height already excludes the inset) or the desktop view's 26 px padding; any taller and
        // the version lines at the bottom were cut off.
        SettingsNavigationLayout.MinHeight = Math.Max(0, m.Height - m.HeaderHeight - (m.IsTelevision ? 16 : 26));
        SettingsContentPanel.Width = m.SettingsFormWidth;
        foreach (Button nav in sectionButtons)
        {
            nav.Width = sectionNavigation.ButtonWidth;
            nav.Padding = new Thickness(sectionNavigation.HorizontalPadding, 8, sectionNavigation.HorizontalPadding, 8);
            nav.FontSize = sectionNavigation.FontSize;
        }
        foreach (FrameworkElement element in LogicalElements(SettingsContentPanel))
        {
            if (element is Grid grid && grid.ColumnDefinitions.Count == 2 &&
                (adaptiveSettingsRows.ContainsKey(grid) ||
                 grid.ColumnDefinitions[0].Width == new GridLength(260) && grid.ColumnDefinitions[1].Width.IsAbsolute))
            {
                if (!adaptiveSettingsRows.TryGetValue(grid, out double controlWidth))
                    adaptiveSettingsRows[grid] = controlWidth = grid.ColumnDefinitions[1].Width.Value;
                double factor = m.SettingsFormWidth >= 490 ? 1 : m.SettingsFormWidth / (260 + controlWidth);
                grid.ColumnDefinitions[0].Width = new GridLength(260 * factor);
                grid.ColumnDefinitions[1].Width = new GridLength(controlWidth * factor);
            }
            if (element.Width >= 232 && element.Width <= 350 || settingsWidthBaselines.ContainsKey(element))
            {
                if (!settingsWidthBaselines.TryGetValue(element, out double originalWidth))
                    settingsWidthBaselines[element] = originalWidth = element.Width;
                element.Width = originalWidth * (m.SettingsFormWidth >= 490 ? 1 : m.SettingsFormWidth / 492);
                if (originalWidth == 350)
                    element.Width = Math.Min(350, Math.Max(0, m.SettingsFormWidth - 140));
            }
            if (element is ComboBox combo)
                combo.MinWidth = m.SettingsFormWidth * 230 / 490;
            if (element is Border separator && separator.Width == 490)
                separator.Width = double.NaN;
        }
    }

    // Labels wrap only between words, so the list must fit the widest single word of any section
    // label (German "Tastenkombinationen" broke mid-word on TV).
    private static double WidestSettingsSectionWord(Button[] sectionButtons)
    {
        var probe = new TextBlock
        {
            FontFamily = (FontFamily)Application.Current.Resources["StremioFontFamily"],
            FontWeight = sectionButtons[0].FontWeight,
            FontSize = ShellLayoutMetrics.SettingsSectionLabelFontSize,
        };
        double widest = 0;
        foreach (Button button in sectionButtons)
        {
            foreach (string word in (button.Content as string ?? string.Empty).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            {
                probe.Text = word;
                probe.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                widest = Math.Max(widest, probe.DesiredSize.Width);
            }
        }
        return widest;
    }

    // The closed season picker shows one label at a time, so its column must fit the longest season label of
    // the open series (tr-TR "Özel bölümler" lost its last letter in the 160 px TV column). The probe copies the
    // picker's font: ContentControlThemeFontFamily (Plus Jakarta Sans), at 16 px on TV.
    private void ApplyDetailSeasonColumnWidth(ShellLayoutMetrics? m)
    {
        if (m is null)
            return;
        var probe = new TextBlock
        {
            FontFamily = DetailSeasonCombo.FontFamily,
            FontWeight = DetailSeasonCombo.FontWeight,
            FontSize = DetailSeasonCombo.FontSize,
        };
        double widest = 0;
        foreach (StremioSeasonOption season in DetailSeasonItems)
        {
            probe.Text = season.Label;
            probe.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            widest = Math.Max(widest, probe.DesiredSize.Width);
        }
        EpisodeSeasonsColumn.Width = new GridLength(m.DetailsSeasonColumnWidth(widest));
    }

    private void ApplyDetailsLayout(ShellLayoutMetrics m)
    {
        DetailsStreamColumn.Width = new GridLength(m.DetailsStreamWidth);
        MediaDetailsContent.Padding = m.Compact ? new Thickness(16, 56, 0, 16) : new Thickness(42, 42, 0, 36);
        DetailsStreamsBorder.Padding = m.Compact ? new Thickness(16, 16, 8, 16) : new Thickness(36, 20, 10, 20);
        DetailsStreamsBorder.Margin = m.Compact ? new Thickness(0) : new Thickness(0, 38, 0, -36);
        MediaDetailsBackButton.Width = MediaDetailsBackButton.Height = m.IsTelevision ? ShellLayoutMetrics.HeaderButtonSize : 68;
        if (m.IsTelevision)
        {
            // TV: the back button takes the rail logo's place, on the rail icon column and the header line
            // shared with the full screen and profile buttons. Top-aligned: the empty Auto row it
            // overhangs would otherwise centre it lower.
            Thickness content = MediaDetailsContent.Padding;
            MediaDetailsBackButton.VerticalAlignment = VerticalAlignment.Top;
            MediaDetailsBackButton.Margin = new Thickness(
                (m.NavigationRailWidth - ShellLayoutMetrics.HeaderButtonSize) / 2 - m.NavigationSafeOverlap - content.Left,
                m.HeaderButtonTop - content.Top, 0, 0);
        }
        else
        {
            MediaDetailsBackButton.VerticalAlignment = VerticalAlignment.Center;
            MediaDetailsBackButton.Margin = m.Compact ? new Thickness(0, -48, 0, 0) : new Thickness(-26, -36, 0, 0);
        }
        MediaDetailsTitleText.FontSize = m.Compact ? 28 : 48;
        MediaDetailsTitleText.TextWrapping = TextWrapping.Wrap;
        MediaDetailsLogoImage.MaxWidth = Math.Max(64, Math.Min(440, m.Width - m.DetailsStreamWidth - 80));
        MediaDetailsDescriptionText.MaxLines = m.FlexibleText ? 0 : 4;
        ApplyDetailSeasonColumnWidth(m);
        TrailerButton.Width = m.FlexibleText ? double.NaN : 138;
        TrailerButton.MinWidth = m.FlexibleText ? 100 : 0;
        if (!m.IsTelevision)
            return;

        MediaDetailsBackIcon.FontSize = 20;
        MediaDetailsLogoImage.MaxHeight = 88;
        MediaDetailsInfoPanel.Margin = new Thickness(8, 0, 24, 0);
        MediaDetailsMetadataPanel.Margin = new Thickness(0, 16, 0, 0);
        MediaDetailsRuntimeText.FontSize = MediaDetailsReleaseText.FontSize = MediaDetailsRatingText.FontSize = 16;
        MediaDetailsReleaseText.Margin = MediaDetailsRatingText.Margin = new Thickness(16, 0, 0, 0);
        foreach (var section in new[] { MediaDetailsGenresSection, MediaDetailsCastSection, MediaDetailsDirectorsSection })
        {
            section.Margin = new Thickness(0, 18, 0, 0);
            foreach (ItemsControl tags in section.Children.OfType<ItemsControl>())
                tags.Margin = new Thickness(0, 8, 0, 0);
        }
        MediaDetailsSummaryHeading.Margin = new Thickness(0, 18, 0, 0);
        MediaDetailsDescriptionText.Margin = new Thickness(0, 8, 0, 0);
        MediaDetailsDescriptionText.FontSize = 16;
        // A fixed line pitch (scaled with the text) lets FitMediaDetailsSummary count the lines that fit.
        MediaDetailsDescriptionText.LineHeight = Math.Ceiling(22 * m.TextScaleFactor);
        MediaDetailsDescriptionText.LineStackingStrategy = LineStackingStrategy.BlockLineHeight;
        FitMediaDetailsSummary();
        MediaDetailsActions.Margin = new Thickness(8, 12, 24, 0);
        foreach (Button action in MediaDetailsActions.Children.OfType<Button>())
        {
            action.Height = double.NaN;
            action.MinHeight = 40;
            action.CornerRadius = new CornerRadius(20);
            action.FontSize = 16;
            action.Margin = new Thickness(action == TrailerButton ? 0 : 8, 0, 0, 0);
            action.Padding = action == TrailerButton ? new Thickness(14, 6, 14, 6) : new Thickness(0);
            if (action != TrailerButton)
                action.Width = 40;
            foreach (Image icon in LogicalElements(action).OfType<Image>())
                icon.Width = icon.Height = 20;
        }
        EpisodeListHeading.FontSize = 22;
        EpisodeDetailsTitleText.FontSize = 18;
        // Keep the episode identity beside the back control, freeing height for source choices.
        Grid.SetColumnSpan(EpisodeDetailsBackButton, 1);
        EpisodeDetailsBackButton.Width = 40;
        EpisodeDetailsBackButton.Height = double.NaN;
        EpisodeDetailsBackButton.MinHeight = 40;
        EpisodeDetailsBackButton.Padding = new Thickness(0);
        EpisodeDetailsBackButton.VerticalAlignment = VerticalAlignment.Top;
        EpisodeDetailsBackLabel.Visibility = Visibility.Collapsed;
        Grid.SetRow(EpisodeSelectedCardGrid, 0);
        Grid.SetColumn(EpisodeSelectedCardGrid, 1);
        Grid.SetColumnSpan(EpisodeSelectedCardGrid, 1);
        EpisodeSelectedCardGrid.Margin = new Thickness(8, 0, 0, 8);
        EpisodeSelectedCardGrid.ColumnDefinitions[0].Width = new GridLength(72);
        EpisodeDetailsThumbnailBorder.Width = 72;
        EpisodeDetailsThumbnailBorder.Height = 40;
        StreamsHeadingText.FontSize = 20;
        StreamsHeadingText.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumnSpan(StreamsHeadingText, m.InlineStreamFilter ? 1 : 2);
        Grid.SetRow(StreamProviderCombo, m.InlineStreamFilter ? 0 : 1);
        Grid.SetColumn(StreamProviderCombo, m.InlineStreamFilter ? 1 : 0);
        Grid.SetColumnSpan(StreamProviderCombo, m.InlineStreamFilter ? 1 : 2);
        StreamProviderCombo.Margin = m.InlineStreamFilter ? new Thickness(12, 0, 0, 0) : new Thickness(0, 8, 0, 0);
        StreamProviderCombo.MinHeight = 40;
        OfficialStreamsList.Margin = new Thickness(0, 8, 0, 0);
        OfficialStreamsList.Padding = new Thickness(4, 4, 4, 4);
        StreamsStatusText.FontSize = 14;
        StreamsStatusText.Margin = new Thickness(0, 8, 0, 0);
    }

    private void DetailsTag_Loaded(object sender, RoutedEventArgs e)
    {
        if (shellLayout?.IsTelevision == true && sender is Border tag)
        {
            tag.Padding = new Thickness(12, 5, 12, 5);
            tag.CornerRadius = new CornerRadius(14);
            if (tag.Child is TextBlock label)
                label.TextWrapping = TextWrapping.Wrap;
        }
    }

    private void ApplyPlayerLayout(ShellLayoutMetrics m)
    {
        Thickness safe = ToThickness(m.PlayerSafeInsets);
        // Keep the gradient full bleed; apply the inset once, to its controls.
        PlayerControlsOverlay.Margin = m.IsTelevision ? new Thickness(0) : safe;
        PlayerBottomControls.Padding = m.IsTelevision ? new Thickness(safe.Left, 70, safe.Right, safe.Bottom) : new Thickness(24, 70, 24, 22);
        PlayerBackButton.Margin = m.IsTelevision ? new Thickness(safe.Left, safe.Top, 0, 0) : new Thickness(18, 18, 0, 0);
        PlayerFullscreenButton.Margin = m.IsTelevision ? new Thickness(0, safe.Top, safe.Right, 0) : new Thickness(0, 18, 18, 0);
        // The console app is always full screen, so the button did nothing there (QA 567); like
        // stremio-web's useFullscreen `supported`, it shows only where full screen can change.
        PlayerFullscreenButton.Visibility = m.IsTelevision ? Visibility.Collapsed : Visibility.Visible;
        // The track status sits outside the overlay, in line with and between those buttons.
        PlayerTrackStatus.Margin = m.IsTelevision ? new Thickness(safe.Left + 72, safe.Top, safe.Right + 72, 0) : new Thickness(safe.Left + 90, safe.Top + 18, safe.Right + 90, 0);
        Grid.SetRow(PlayerSecondaryControls, m.WrapPlayerControls ? 1 : 0);
        Grid.SetColumn(PlayerSecondaryControls, m.WrapPlayerControls ? 0 : 4);
        Grid.SetColumnSpan(PlayerSecondaryControls, m.WrapPlayerControls ? 5 : 1);
        PlayerSecondaryControls.Margin = new Thickness(0, m.WrapPlayerControls ? 12 : 0, 0, 0);
        PlayerMuteButton.Visibility = m.IsTelevision ? Visibility.Collapsed : Visibility.Visible;
        PlayerVolumeSlider.Visibility = m.IsTelevision ? Visibility.Collapsed : Visibility.Visible;
        PlayerTransportGrid.ColumnDefinitions[2].Width = new GridLength(m.IsTelevision ? 0 : m.Compact ? 120 : 170);
        PlayerSpeedButton.Width = m.FlexibleText ? double.NaN : 76;
        PlayerSpeedButton.MinWidth = 76;
    }

    private void ApplyAddonLayout(ShellLayoutMetrics m)
    {
        // Desktop controls rise into the header space the hidden search leaves.
        // The TV header adds the top safe inset, which moves full screen and
        // profile down into that space, on top of the addon search field.
        AddonsView.Margin = m.IsTelevision ? new Thickness(0) : new Thickness(0, -38, 0, 0);
        AddonsView.Padding = m.IsTelevision ? new Thickness(16, 8, 16, 0) : m.Wide ? new Thickness(24, 16, 36, 24) : new Thickness(21, 8, 32, 21);
        InstalledAddonsList.Padding = m.IsTelevision ? new Thickness(0, 6, 0, m.SafeInsets.Bottom + 16) : new Thickness(0);
        ScrollViewer.SetBringIntoViewOnFocusChange(InstalledAddonsList, !m.IsTelevision);
        bool wrap = m.Width - m.NavigationWidth - 2 * m.ContentPadding < 650 * m.TextScaleFactor;
        AddonHeaderRow.Height = m.FlexibleText || wrap ? GridLength.Auto : new GridLength(63);
        AddonHeaderRow.MinHeight = 63;
        Grid.SetRow(AddonSearchTextBox, wrap ? 1 : 0);
        Grid.SetColumn(AddonSearchTextBox, wrap ? 0 : 6);
        Grid.SetColumnSpan(AddonSearchTextBox, wrap ? 7 : 1);
        AddonSearchTextBox.Margin = new Thickness(0, wrap ? 8 : 0, 0, wrap ? 8 : 0);
        AddonHeaderGrid.ColumnDefinitions[6].Width = new GridLength(wrap ? 0 : 200);
        AddonHeaderGrid.ColumnDefinitions[5].Width = new GridLength(wrap ? 0 : 14);
        AddonUrlPanel.ColumnDefinitions[1].MinWidth = m.Compact ? 140 : 220;
    }

    // Card actions wrap between words, and a word wider than the button breaks mid-word (de-DE "Deinstallieren"
    // showed as "Deinstalliere / n" on TV in Plus Jakarta Sans, QA 1.0.4.476). The probe copies the action
    // button's font after ApplyResponsiveTypography. ConfigureAddonButton shows the ConfigureAction text.
    private double WidestAddonActionWord(Button action, ShellLayoutMetrics m)
    {
        if (addonActionWordWidth is { } cached && cached.Layout == m && cached.FontSize == action.FontSize)
            return cached.Width;
        var probe = new TextBlock
        {
            FontFamily = action.FontFamily,
            FontWeight = action.FontWeight,
            FontSize = action.FontSize,
        };
        double widest = 0;
        foreach (string label in new[]
        {
            Localized("UninstallAction", "Uninstall"),
            Localized("ConfigureAction", "Configure"),
            Localized("InstallAction", "Install"),
        })
        {
            foreach (string word in label.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            {
                probe.Text = word;
                probe.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                widest = Math.Max(widest, probe.DesiredSize.Width);
            }
        }
        addonActionWordWidth = (m, action.FontSize, widest);
        return widest;
    }

    private static IEnumerable<FrameworkElement> LogicalElements(DependencyObject root)
    {
        if (root is FrameworkElement element)
            yield return element;
        IEnumerable<DependencyObject> children = root switch
        {
            Panel panel => panel.Children.Cast<DependencyObject>(),
            Border { Child: not null } border => new[] { border.Child },
            ContentControl { Content: DependencyObject content } => new[] { content },
            _ => Array.Empty<DependencyObject>(),
        };
        foreach (DependencyObject child in children)
            foreach (FrameworkElement descendant in LogicalElements(child))
                yield return descendant;
    }

    private void ApplyResponsiveTypography(DependencyObject root, ShellLayoutMetrics m)
    {
        foreach (FrameworkElement element in LogicalElements(root))
        {
            // Subtitle typography is viewport-relative and already applies the
            // accessibility factor; shell typography must not scale it again.
            if (IsDescendantOf(element, SubtitleOverlayLayer))
                continue;
            if (element is TextBlock glyph && glyph.FontFamily.Source.Contains("MDL2", StringComparison.OrdinalIgnoreCase))
                glyph.IsTextScaleFactorEnabled = false;
            else if (element is FontIcon icon)
                icon.IsTextScaleFactorEnabled = false;
            else if (element is TextBlock text)
            {
                if (!textLayoutBaselines.TryGetValue(text, out TextLayoutBaseline? baseline))
                    textLayoutBaselines.Add(text, baseline = new(text.Height, text.MinHeight, text.FontSize, 0, text.TextWrapping, text.MaxLines));
                text.FontSize = m.IsTelevision ? Math.Max(baseline.FontSize, baseline.FontSize >= 15 ? 16 : 14) : baseline.FontSize;
                text.Height = m.FlexibleText ? double.NaN : baseline.Height;
                text.TextWrapping = m.FlexibleText ? TextWrapping.Wrap : baseline.Wrapping;
            }
            // ButtonBase: a HyperlinkButton link takes the same TV size and row height as the Button
            // links beside it in Settings.
            else if (element is Control control && (control is ComboBox || control is TextBox ||
                control is Windows.UI.Xaml.Controls.Primitives.ButtonBase button && !adaptiveCards.Contains(button) &&
                !control.FontFamily.Source.Contains("MDL2", StringComparison.OrdinalIgnoreCase) &&
                (button.Content is string || LogicalElements(button).OfType<TextBlock>().Any(t => !t.FontFamily.Source.Contains("MDL2", StringComparison.OrdinalIgnoreCase)))))
            {
                if (!textLayoutBaselines.TryGetValue(control, out TextLayoutBaseline? baseline))
                    textLayoutBaselines.Add(control, baseline = new(control.Height, control.MinHeight, control.FontSize, control.MinWidth, TextWrapping.NoWrap, 0));
                control.FontSize = m.IsTelevision ? Math.Max(16, baseline.FontSize) : baseline.FontSize;
                control.Height = m.FlexibleText ? double.NaN : baseline.Height;
                control.MinHeight = m.FlexibleText ? Math.Max(m.IsTelevision ? 40 : baseline.MinHeight,
                    double.IsFinite(baseline.Height) ? baseline.Height : baseline.MinHeight) : baseline.MinHeight;
                control.MinWidth = m.Compact ? 0 : baseline.MinWidth;
            }
            else if (element is Button iconButton && !adaptiveCards.Contains(iconButton))
            {
                if (!textLayoutBaselines.TryGetValue(iconButton, out TextLayoutBaseline? baseline))
                    textLayoutBaselines.Add(iconButton, baseline = new(iconButton.Height, iconButton.MinHeight, iconButton.FontSize, iconButton.MinWidth, TextWrapping.NoWrap, 0));
                iconButton.MinHeight = m.IsTelevision ? Math.Max(40, baseline.MinHeight) : baseline.MinHeight;
                iconButton.Height = m.IsTelevision && double.IsFinite(baseline.Height) ? Math.Max(40, baseline.Height) : baseline.Height;
            }
        }
    }

    private void AdaptiveCard_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement card)
            return;
        adaptiveCards.Add(card);
        // Loaded runs again for a recycled card; removing first keeps one subscription.
        if (card is Button poster && poster.FindName("PosterFocusRing") is UIElement ring)
        {
            poster.GotFocus -= PosterFocusRing_FocusChanged;
            poster.GotFocus += PosterFocusRing_FocusChanged;
            poster.LostFocus -= PosterFocusRing_FocusChanged;
            poster.LostFocus += PosterFocusRing_FocusChanged;
            ring.Opacity = poster.FocusState == FocusState.Unfocused ? 0 : 1;
        }
        if (shellLayout is not null)
            ApplyAdaptiveCard(card, shellLayout);
    }

    // StremioPosterButtonStyle turns the system ring off; a focused card rings its poster only.
    private static void PosterFocusRing_FocusChanged(object sender, RoutedEventArgs e)
    {
        if (sender is Button card && card.FindName("PosterFocusRing") is UIElement ring)
            ring.Opacity = card.FocusState == FocusState.Unfocused ? 0 : 1;
    }

    private void AdaptiveCard_Unloaded(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement card)
            return;
        adaptiveCards.Remove(card);
        // Retain original dimensions while XAML recycles this visual. Weak keys
        // release the baseline when the visual is collected, without compounding scale.
    }

    private void ApplyAdaptiveCard(FrameworkElement card, ShellLayoutMetrics m)
    {
        ApplyResponsiveTypography(card, m);
        if (card is Border { Child: Grid calendar } && calendar.RowDefinitions.Count == 2 &&
            calendar.Children.FirstOrDefault() is Border { Child: TextBlock } date)
        {
            date.Width = date.Height = 24 * m.TextScaleFactor;
            calendar.RowDefinitions[0].Height = new GridLength(32 * m.TextScaleFactor);
        }
        if (card is Border { Child: Grid addon } && addon.ColumnDefinitions.Count == 3)
        {
            Button[] actions = LogicalElements(addon).OfType<Button>().ToArray();
            double actionWidth = m.AddonCardActionWidth(actions.Length > 0 ? WidestAddonActionWord(actions[0], m) : 0);
            addon.ColumnDefinitions[0].Width = new GridLength(m.Compact ? 64 : 76);
            addon.ColumnDefinitions[2].Width = new GridLength(m.AddonCardActionColumnWidth(actionWidth));
            foreach (Button action in actions)
                action.Width = actionWidth;
        }
        bool televisionStream = m.IsTelevision && card is Grid &&
            LogicalElements(card).OfType<Button>().Any(b => b.DataContext is StremioStreamCard);
        if (card is Grid)
            foreach (TextBlock text in LogicalElements(card).OfType<TextBlock>())
                if (textLayoutBaselines.TryGetValue(text, out TextLayoutBaseline? textBaseline))
                {
                    text.MaxLines = m.FlexibleText && !televisionStream ? 0 : textBaseline.MaxLines;
                    if (televisionStream)
                        text.TextWrapping = textBaseline.Wrapping;
                }
        if (televisionStream)
            foreach (Button stream in LogicalElements(card).OfType<Button>().Where(b => b.DataContext is StremioStreamCard))
            {
                stream.Height = double.NaN;
                stream.MinHeight = m.TelevisionStreamRowHeight;
            }
        if (m.IsTelevision && card is Grid)
            foreach (Button episode in LogicalElements(card).OfType<Button>().Where(b => b.DataContext is StremioEpisodeCard))
                if (episode.Content is Grid episodeContent && episodeContent.ColumnDefinitions.Count == 2)
                {
                    episode.MinHeight = 64;
                    episode.Padding = new Thickness(6);
                    episodeContent.ColumnDefinitions[0].Width = new GridLength(96);
                    if (episodeContent.Children.OfType<Border>().FirstOrDefault() is Border thumbnail)
                    {
                        thumbnail.Height = 54;
                        thumbnail.Clip = new RectangleGeometry { Rect = new Rect(0, 0, 96, 54) };
                    }
                }
        if (card is not Button { Content: Grid grid } button || grid.RowDefinitions.Count != 2)
            return;
        if (m.IsTelevision)
        {
            button.Width = m.TelevisionPosterWidth;
            button.Height = double.NaN;
            button.MinHeight = m.TelevisionPosterHeight + m.TelevisionTitleHeight;
            // Poster grids spread their columns over the catalog area; rows keep the 16 px gap.
            bool inGrid = IsDescendantOf(button, DiscoverGrid) || IsDescendantOf(button, SearchResultsGrid) ||
                IsDescendantOf(button, LibraryGrid);
            button.Margin = new Thickness(0, 0, inGrid ? m.TelevisionCatalogGap : m.TelevisionPosterGap, 0);
            grid.RowDefinitions[0].Height = new GridLength(m.TelevisionPosterHeight);
            grid.RowDefinitions[1].Height = GridLength.Auto;
            grid.RowDefinitions[1].MinHeight = m.TelevisionTitleHeight;
            if (grid.Children.OfType<Border>().FirstOrDefault() is Border poster)
            {
                poster.Height = m.TelevisionPosterHeight;
                // A natural 2:3 image must not overflow into the title row.
                poster.Clip = new RectangleGeometry { Rect = new Rect(0, 0, m.TelevisionPosterWidth, m.TelevisionPosterHeight) };
                foreach (Image image in LogicalElements(poster).OfType<Image>().Where(i => i.Tag is StremioMediaCard))
                {
                    image.Width = m.TelevisionPosterWidth;
                    image.Height = m.TelevisionPosterHeight;
                }
            }
            return;
        }
        if (!posterBaselines.TryGetValue(button, out var baseline))
        {
            double titleHeight = grid.RowDefinitions[1].Height.IsAbsolute ? grid.RowDefinitions[1].Height.Value : 56;
            posterBaselines.Add(button, baseline = new(double.IsFinite(button.Height) ? button.Height : 244, titleHeight));
        }
        button.Height = baseline.Height + Math.Ceiling(baseline.TitleHeight * (m.TextScaleFactor - 1));
        grid.RowDefinitions[1].Height = new GridLength(baseline.TitleHeight * m.TextScaleFactor);
    }

    private void HomeCatalogList_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is not ListView list)
            return;
        homeCatalogLists.Add(list);
        if (shellLayout is not null)
            ApplyHomeCatalogListLayout(list, shellLayout);
    }

    private void HomeCatalogList_Unloaded(object sender, RoutedEventArgs e)
    {
        if (sender is ListView list)
            homeCatalogLists.Remove(list);
    }

    private static void ApplyHomeCatalogListLayout(ListView list, ShellLayoutMetrics m)
    {
        list.Height = m.PosterRowHeight;
        list.MaxWidth = double.PositiveInfinity;
        // TV rows: 4 px list padding (ShellLayoutMetrics.PosterRowHeight) and a 12 px gap above the
        // heading, 6 px below it; at 20/8 and 6 px padding the Board read as loose separate blocks.
        list.Padding = m.IsTelevision ? new Thickness(6, 4, m.SafeInsets.Right + 16, 4) : new Thickness(0);
        ScrollViewer.SetBringIntoViewOnFocusChange(list, !m.IsTelevision);
        if (m.IsTelevision && list.Parent is StackPanel row && row.Children.OfType<Grid>().FirstOrDefault() is Grid heading)
            heading.Margin = new Thickness(8, 12, m.SafeInsets.Right + 16, 6);
    }

    private void ResponsiveShell_GotFocus(object sender, RoutedEventArgs e) => QueueSafeFocus();

    private void QueueSafeFocus()
    {
        if (!layoutListening || shellLayout?.IsTelevision != true || safeFocusQueued)
            return;
        safeFocusQueued = true;
        _ = Dispatcher.RunAsync(CoreDispatcherPriority.Low, () =>
        {
            safeFocusQueued = false;
            if (layoutListening && shellLayout?.IsTelevision == true)
                BringFocusIntoSafeViewport();
        });
    }

    private void BringFocusIntoSafeViewport()
    {
        if (shellLayout is not { IsTelevision: true } m ||
            FocusManager.GetFocusedElement() is not FrameworkElement target ||
            !IsDescendantOf(target, ShellSafeContent) || !IsLayoutTargetVisible(target))
            return;
        // Include the selected navigation label as well as its button.
        if (IsDescendantOf(target, NavigationRailGrid) && target.Parent is Grid navItem)
            target = navItem;
        // An addon's buttons sit mid-row; keep its whole card in view.
        else if (IsDescendantOf(target, InstalledAddonsList) &&
            FindVisualAncestor<Windows.UI.Xaml.Controls.Primitives.SelectorItem>(target) is { } addonRow)
            target = addonRow;
        const double focusOutline = 6;
        for (DependencyObject? ancestor = VisualTreeHelper.GetParent(target);
            ancestor is not null && ancestor != ShellSafeContent; ancestor = VisualTreeHelper.GetParent(ancestor))
        {
            if (ancestor is not ScrollViewer viewer || viewer.ViewportWidth <= 0 || viewer.ViewportHeight <= 0)
                continue;
            Rect bounds = target.TransformToVisual(ApplicationShell).TransformBounds(new Rect(0, 0, target.ActualWidth, target.ActualHeight));
            Rect viewport = viewer.TransformToVisual(ApplicationShell).TransformBounds(new Rect(0, 0, viewer.ViewportWidth, viewer.ViewportHeight));
            double x = ShellLayoutPolicy.FocusScrollOffset(viewer.HorizontalOffset, viewer.ScrollableWidth,
                bounds.Left - focusOutline, bounds.Right + focusOutline,
                Math.Max(viewport.Left, m.SafeInsets.Left), Math.Min(viewport.Right, ApplicationShell.ActualWidth - m.SafeInsets.Right));
            // Poster grids start the viewport at the focused row. Their ring is drawn inside the
            // poster, so 2 px clears it; the 6 px outline left the foot of the row above's titles in view.
            UIElement? posterGrid = IsDescendantOf(viewer, DiscoverGrid) || IsDescendantOf(viewer, SearchResultsGrid) ||
                IsDescendantOf(viewer, LibraryGrid) ? viewer.Content as UIElement : null;
            double y = posterGrid is not null
                ? ShellLayoutPolicy.RowScrollOffset(target.TransformToVisual(posterGrid).TransformPoint(default).Y,
                    viewer.ScrollableHeight, 2 + Math.Max(0, m.SafeInsets.Top - viewport.Top))
                : ShellLayoutPolicy.FocusScrollOffset(viewer.VerticalOffset, viewer.ScrollableHeight,
                    bounds.Top - focusOutline, bounds.Bottom + focusOutline,
                    Math.Max(viewport.Top, m.SafeInsets.Top), Math.Min(viewport.Bottom, ApplicationShell.ActualHeight - m.SafeInsets.Bottom));
            if (Math.Abs(x - viewer.HorizontalOffset) > .5 || Math.Abs(y - viewer.VerticalOffset) > .5)
                viewer.ChangeView(x, y, null, true);
        }
    }

    // Up/Down in a TV poster grid (Core PosterGridNavigation): the shell focuses the card a row
    // up or down before the GridView's key handling, which scrolled on top of the row alignment
    // above. Focus from code has no direction, so the card is recorded as the route's position.
    private bool TryMovePosterGridRowFocus(DependencyObject? source, FocusNavigationDirection direction)
    {
        if (shellLayout?.IsTelevision != true ||
            direction is not (FocusNavigationDirection.Up or FocusNavigationDirection.Down) ||
            FindVisualAncestor<Windows.UI.Xaml.Controls.Primitives.SelectorItem>(source) is not { } container)
            return false;
        ListViewBase? grid = IsDescendantOf(container, DiscoverGrid) ? DiscoverGrid :
            IsDescendantOf(container, SearchResultsGrid) ? SearchResultsGrid :
            IsDescendantOf(container, LibraryGrid) ? LibraryGrid : null;
        if (grid?.ItemsPanelRoot is not Panel panel)
            return false;
        int target = PosterGridNavigation.RowTarget(grid.IndexFromContainer(container), grid.Items.Count,
            PosterGridNavigation.Columns(panel.ActualWidth, container.ActualWidth),
            down: direction == FocusNavigationDirection.Down);
        if (target < 0 || grid.ContainerFromIndex(target) is not DependencyObject next ||
            FindVisualDescendant<Button>(next) is not Button card || !card.Focus(FocusState.Keyboard))
            return false;
        ObserveShellContentFocus(card);
        pendingRouteEntryFocus = null;
        return true;
    }

    private List<(ScrollViewer View, double Horizontal, double Vertical)> CaptureLayoutScrollPositions()
    {
        var positions = new List<(ScrollViewer, double, double)>();
        foreach (FrameworkElement root in new FrameworkElement[] { HomeScrollViewer, SettingsScrollViewer, DiscoverGrid, LibraryGrid, SearchResultsGrid, CalendarGrid })
        {
            ScrollViewer? viewer = root as ScrollViewer ?? FindVisualDescendant<ScrollViewer>(root);
            if (viewer is not null)
                positions.Add((viewer, viewer.HorizontalOffset, viewer.VerticalOffset));
        }
        return positions;
    }

    private void RestoreResponsiveFocus(FrameworkElement? previous, string? key)
    {
        if (previous is null)
            return;
        FrameworkElement scope = ErrorDetailsOverlay.Visibility == Visibility.Visible ? ErrorDetailsOverlay :
            PlayerSurface.Visibility == Visibility.Visible ? PlayerSurface :
            MediaDetailsOverlay.Visibility == Visibility.Visible ? MediaDetailsOverlay : ShellSafeContent;
        // Keep live episode/player focus, but never retain a background control
        // beneath an active overlay after a viewport transition.
        if (IsDescendantOf(previous, scope) && IsLayoutTargetVisible(previous) &&
            previous is not Control { IsEnabled: false })
            return;
        Control? target = null;
        if (key?.StartsWith("media:", StringComparison.Ordinal) == true)
        {
            string[] parts = key.Split(':', 3);
            if (parts.Length == 3)
                target = FindMediaControl(scope, parts[1], parts[2]);
        }
        else if (key is not null)
            target = FindName(key) as Control;
        if (target is not null && IsDescendantOf(target, scope) && IsLayoutTargetVisible(target) && TryFocusControl(target))
            return;
        TryFocusControl(scope == ErrorDetailsOverlay ? CloseErrorDetailsButton :
            scope == PlayerSurface ? PlayerPlayPauseButton :
            scope == MediaDetailsOverlay ? MediaDetailsBackButton : DefaultFocusControl(currentShellView));
    }

    // The page enters the tree collapsed, so the first viewport pass at cold
    // start runs before the focused rail button has raised Loaded. A control
    // that holds focus is live; treating it as gone sent Xbox focus to a card.
    private static bool IsLayoutTargetVisible(DependencyObject element)
    {
        for (DependencyObject? current = element; current is not null; current = VisualTreeHelper.GetParent(current))
            if (current is FrameworkElement { Visibility: Visibility.Collapsed })
                return false;
        return element is FrameworkElement { IsLoaded: true } ||
            ReferenceEquals(element, FocusManager.GetFocusedElement());
    }
}
