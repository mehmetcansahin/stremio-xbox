using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Stremio.Addons;
using Stremio.Calendar;
using Stremio.Navigation;
using Stremio.Presentation;
using Stremio.Settings;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Automation;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Input;
using WinRT;

namespace Stremio
{
    public sealed partial class MainPage
    {
        private CancellationTokenSource? calendarCancellation;
        private DateTime calendarMonth = StremioCalendarMonth.FirstDayOf(DateTime.Today);
        private readonly List<(DateTime Date, StremioMediaCard Card, string VideoId)> calendarEpisodeReleases = [];

        // The day cell or release list item that had focus last (a
        // StremioCalendarDay or a StremioCalendarReleaseCard).
        private object? focusedCalendarItem;

        // The month CalendarDays holds; null before the first build.
        private DateTime? calendarGridMonth;

        public ObservableCollection<StremioCalendarDay> CalendarDays { get; } = new();

        public ObservableCollection<StremioCalendarReleaseCard> CalendarReleaseItems { get; } = new();

        // The rail, LT/RT and the shortcut enter the route here. It opens on
        // the current month, as official's Calendar tab (/calendar, no month)
        // does; Back to the Calendar keeps the month it showed.
        private async void CalendarNavButton_Click(object sender, RoutedEventArgs e)
        {
            calendarMonth = StremioCalendarNavigation.EntryMonth(DateTime.Today);
            BuildCalendar();
            NavigateToShellView(ShellView.Calendar);
            await Dispatcher.RunAsync(
                Windows.UI.Core.CoreDispatcherPriority.Low,
                () =>
                {
                    CalendarGrid.UpdateLayout();
                    ResizeCalendarCells();
                });
            await LoadCalendarEpisodeReleasesAsync();
        }

        private async void PreviousMonthButton_Click(object sender, RoutedEventArgs e)
        {
            calendarMonth = calendarMonth.AddMonths(-1);
            BuildCalendar();
            await LoadCalendarEpisodeReleasesAsync();
        }

        private async void NextMonthButton_Click(object sender, RoutedEventArgs e)
        {
            calendarMonth = calendarMonth.AddMonths(1);
            BuildCalendar();
            await LoadCalendarEpisodeReleasesAsync();
        }

        private void BuildCalendar()
        {
            if (CalendarMonthText is null)
                return;
            CultureInfo interfaceCulture =
                StremioInterfaceLanguageCatalog.GetCulture(
                    userSettings.InterfaceLanguage);
            StremioCalendarHeading heading =
                StremioCalendarMonth.Heading(calendarMonth, interfaceCulture);
            CalendarMonthText.Text = heading.MonthName;
            CalendarYearText.Text = heading.Year;
            CalendarPreviousMonthText.Text = heading.PreviousMonthName;
            CalendarNextMonthText.Text = heading.NextMonthName;
            // An icon and a label: Narrator found no name. Official's buttons
            // read their label; these take focus on entry and from Up.
            AutomationProperties.SetName(
                CalendarMonthButton(StremioCalendarMonthButton.Previous),
                heading.PreviousMonthName);
            AutomationProperties.SetName(
                CalendarMonthButton(StremioCalendarMonthButton.Next),
                heading.NextMonthName);
            CalendarMondayText.Text = heading.WeekdayNames[0];
            CalendarTuesdayText.Text = heading.WeekdayNames[1];
            CalendarWednesdayText.Text = heading.WeekdayNames[2];
            CalendarThursdayText.Text = heading.WeekdayNames[3];
            CalendarFridayText.Text = heading.WeekdayNames[4];
            CalendarSaturdayText.Text = heading.WeekdayNames[5];
            CalendarSundayText.Text = heading.WeekdayNames[6];
            // A rebuild of the shown month replaces every day, which took the
            // focused cell away (its releases load after the route opens).
            // The same index is the same day, so it keeps focus and stays the
            // cell Back returns to (Core CellAfterRebuild).
            bool calendarShown = currentShellView == ShellView.Calendar;
            DependencyObject? focused = FocusManager.GetFocusedElement() as DependencyObject;
            int focusedIndex = focused is not null && IsDescendantOf(focused, CalendarGrid)
                ? CalendarGrid.IndexFromContainer(focused)
                : -1;
            int? keptCell = StremioCalendarNavigation.CellAfterRebuild(
                calendarShown, calendarGridMonth, calendarMonth, focusedIndex);
            int? rememberedCell = StremioCalendarNavigation.CellAfterRebuild(
                calendarShown,
                calendarGridMonth,
                calendarMonth,
                focusedCalendarItem is StremioCalendarDay remembered ? CalendarDays.IndexOf(remembered) : -1);
            FocusState cellFocusState = (focused as Control)?.FocusState ?? FocusState.Unfocused;
            if (cellFocusState == FocusState.Unfocused)
                cellFocusState = FocusState.Programmatic;
            // Hold focus on a button the rebuild keeps meanwhile, so the
            // focus engine picks nothing else (the search box opens its
            // menu). A cell of another month (the `4` shortcut on the route)
            // has no day to go back to and stays there, the entry focus.
            if (focusedIndex >= 0)
                CalendarMonthButton(StremioCalendarMonthButton.Previous).Focus(cellFocusState);
            CalendarDays.Clear();
            CalendarReleaseItems.Clear();
            IReadOnlyList<StremioCalendarGridDay<StremioMediaCard>> days =
                StremioCalendarMonth.BuildGrid(
                    calendarMonth,
                    DateTime.Today,
                    LibraryItems,
                    card => card.ReleaseInfo,
                    calendarEpisodeReleases.Select(release => (release.Date, release.Card)));
            string noNewEpisodes = Localized("CalendarNoNewEpisodes", "No new episodes for this day");
            foreach (StremioCalendarGridDay<StremioMediaCard> day in days)
            {
                CalendarDays.Add(new StremioCalendarDay(
                    day.Date.Day,
                    day.IsCurrentMonth,
                    day.IsToday,
                    day.Releases,
                    StremioCalendarCell.AutomationName(
                        day.Date,
                        interfaceCulture,
                        day.Releases.Select(release => release.Name).ToArray(),
                        day.IsCurrentMonth,
                        noNewEpisodes)));
                if (!day.IsCurrentMonth)
                    continue;
                foreach (StremioMediaCard release in day.Releases)
                {
                    CalendarReleaseItems.Add(new StremioCalendarReleaseCard(
                        day.Date,
                        release,
                        StremioCalendarCell.AutomationName(
                            day.Date,
                            interfaceCulture,
                            [release.Name],
                            day.IsCurrentMonth,
                            noNewEpisodes)));
                }
            }
            calendarGridMonth = calendarMonth;
            if (rememberedCell is int rememberedIndex)
                focusedCalendarItem = CalendarDays[rememberedIndex];
            if (keptCell is int keptIndex)
                RestoreCalendarCellFocus(keptIndex, cellFocusState);
            else if (focusedIndex >= 0)
                TraceCalendarFocus($"rebuilt another month from cell {focusedIndex}: focus stays on Previous");
        }

        // The rebuilt cell at the focused cell's index: the same day. Its
        // container exists once the grid has laid the new days out.
        private void RestoreCalendarCellFocus(int index, FocusState focusState)
        {
            CalendarGrid.UpdateLayout();
            Control? cell = CalendarGrid.ContainerFromIndex(index)?.As<Control>();
            if (cell is null)
            {
                CalendarGrid.ScrollIntoView(CalendarDays[index]);
                CalendarGrid.UpdateLayout();
                cell = CalendarGrid.ContainerFromIndex(index)?.As<Control>();
            }
            bool restored = cell is not null && cell.Focus(focusState);
            TraceCalendarFocus($"rebuilt cell {index}: " +
                $"{(cell is null ? "no container" : "container found")}, focused {restored}");
        }

        // A cell holds a day and a release list item a release card, so
        // neither container has text of its own for Narrator, which read the
        // item's type name. Name each after its date and releases.
        private void CalendarItems_ContainerContentChanging(
            ListViewBase sender,
            ContainerContentChangingEventArgs args)
        {
            string? name = args.Item switch
            {
                StremioCalendarDay day => day.AutomationName,
                StremioCalendarReleaseCard release => release.AutomationName,
                _ => null,
            };
            if (!args.InRecycleQueue && name is not null)
                AutomationProperties.SetName(args.ItemContainer, name);
        }

        private void CalendarGrid_SizeChanged(object sender, SizeChangedEventArgs e) =>
            ResizeCalendarCells();

        private void CalendarGrid_Loaded(object sender, RoutedEventArgs e) =>
            ResizeCalendarCells();

        private void ResizeCalendarCells()
        {
            // Release NativeAOT hands the realized panel back as a plain Panel, so a C# type
            // test never matches on the console; As<T> asks the native object instead.
            ItemsWrapGrid? panel = CalendarGrid.ItemsPanelRoot?.As<ItemsWrapGrid>();
            if (panel is null || CalendarGrid.ActualWidth <= 0 || CalendarGrid.ActualHeight <= 0)
                return;
            var size = ShellLayoutPolicy.CalendarCellSize(
                CalendarGrid.ActualWidth, CalendarGrid.ActualHeight, shellLayout?.TextScaleFactor ?? 1);
            panel.ItemWidth = size.Width;
            panel.ItemHeight = size.Height;
            // The weekday headings take the cell width, so each stays over its column.
            foreach (ColumnDefinition column in CalendarWeekdayHeader.ColumnDefinitions)
                column.Width = new GridLength(size.Width);
        }

        // A click on a month cell poster and a release list item open the
        // release; so does A on a cell that shows it (CalendarGrid_ItemClick).
        private async void CalendarReleaseCard_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button { Tag: StremioMediaCard card })
                return;
            await OpenCalendarReleaseAsync(card);
        }

        // A release opens its episode's sources, like official Calendar's
        // Cell and Episode (core CalendarItemDeepLinks.meta_details_streams).
        // A library title shown on its release date opens the episode list.
        private Task OpenCalendarReleaseAsync(StremioMediaCard card) =>
            StremioCalendarEpisodes.SourcesVideoId(calendarEpisodeReleases, card) is string videoId
                ? OpenMediaDetailsAsync(card, videoId)
                : OpenMediaDetailsAsync(card);

        // The gamepad stops on the day cell, never on its posters (official
        // Cell.tsx gives them tabIndex -1), so A on the cell (or Enter,
        // Space, a click) opens what it shows: its one release, or a menu of
        // several, as official's day sheet lists them at the console's width.
        // A day of the month without releases says so in that menu.
        private async void CalendarGrid_ItemClick(object sender, ItemClickEventArgs e)
        {
            if (e.ClickedItem is not StremioCalendarDay day)
                return;
            focusedCalendarItem = day;
            switch (StremioCalendarCell.Press(day.Releases, day.IsCurrentMonth))
            {
                case StremioCalendarCellPress.OpenRelease:
                    await OpenCalendarReleaseAsync(day.Releases[0]);
                    break;
                case StremioCalendarCellPress.ChooseRelease:
                case StremioCalendarCellPress.ShowEmptyDay:
                    ShowCalendarDayMenu(day);
                    break;
            }
        }

        // The console cell shows about two posters; the menu reaches every
        // release of the day, in the order the cell shows them. An empty
        // day of the month shows official's day sheet text instead; that item
        // opens nothing, it only gives the menu a stop (A or B closes it).
        private void ShowCalendarDayMenu(StremioCalendarDay day)
        {
            FrameworkElement? cell = CalendarGrid.ContainerFromItem(day)?.As<FrameworkElement>();
            if (cell is null)
                return;
            MenuFlyout flyout = RentMenuFlyout(ShellFlyout.CalendarDay);
            foreach (StremioMediaCard release in day.Releases)
            {
                var item = new MenuFlyoutItem { Text = release.Name };
                item.Click += async (_, _) => await OpenCalendarReleaseAsync(release);
                flyout.Items.Add(item);
            }
            if (day.Releases.Count == 0)
            {
                flyout.Items.Add(new MenuFlyoutItem
                {
                    Text = Localized("CalendarNoNewEpisodes", "No new episodes for this day"),
                });
            }
            flyout.ShowAt(cell);
        }

        // The desktop release list (wide windows only) has the same shape:
        // its item is the stop, like official's Episode button in List Item,
        // and the button inside is not one. A or Enter opens the release.
        private async void CalendarReleaseList_ItemClick(object sender, ItemClickEventArgs e)
        {
            if (e.ClickedItem is not StremioCalendarReleaseCard release)
                return;
            focusedCalendarItem = release;
            await OpenCalendarReleaseAsync(release.Card);
        }

        // The focused container is looked up by its list's index, never by
        // its DataContext: a cell container's DataContext is null (Release
        // NativeAOT trace: "SelectorItem (DataContext null)"; the item goes
        // to the template inside it). So 544 recorded no cell, and Right from
        // the rail and Up both missed it. PR #37 found ListViewItem.Content
        // was not the item either; IndexFromContainer works (PR #37, 443).
        private void CalendarGrid_GotFocus(object sender, RoutedEventArgs e)
        {
            DependencyObject? focused = e.OriginalSource as DependencyObject;
            int index = focused is null ? -1 : CalendarGrid.IndexFromContainer(focused);
            if (index >= 0 && index < CalendarDays.Count)
                focusedCalendarItem = CalendarDays[index];
            TraceCalendarFocus($"focus {DescribeCalendarFocus(focused)}: cell {index}");
        }

        private void CalendarReleaseList_GotFocus(object sender, RoutedEventArgs e)
        {
            DependencyObject? focused = e.OriginalSource as DependencyObject;
            int index = focused is null ? -1 : CalendarReleaseList.IndexFromContainer(focused);
            if (index >= 0 && index < CalendarReleaseItems.Count)
                focusedCalendarItem = CalendarReleaseItems[index];
            TraceCalendarFocus($"focus {DescribeCalendarFocus(focused)}: release {index}");
        }

        // Closing the details a cell or list item opened, and Back into the
        // Calendar, find no card to return to (a cell holds a day, a list
        // item a release card), so the Calendar's default focus is the item
        // focused last (DefaultFocusControl). A rebuilt month has new items
        // and starts over.
        private Control? FocusedCalendarItem()
        {
            Control? container = focusedCalendarItem switch
            {
                StremioCalendarDay day => CalendarGrid.ContainerFromItem(day)?.As<Control>(),
                StremioCalendarReleaseCard release =>
                    CalendarReleaseList.ContainerFromItem(release)?.As<Control>(),
                _ => null,
            };
            TraceCalendarFocus($"last item {focusedCalendarItem?.GetType().Name ?? "none"}: " +
                $"{(container is null ? "no container" : "container found")}");
            return container;
        }

        // Not named in MainPage.xaml: an x:Name becomes the route's
        // remembered focus key (ShellFocusKey), and Back from the details a
        // cell opened would then return to the month button, not the cell.
        private Button CalendarMonthButton(StremioCalendarMonthButton button)
        {
            Button[] buttons = CalendarMonthSelector.Children.OfType<Button>().ToArray();
            return button == StremioCalendarMonthButton.Previous ? buttons[0] : buttons[^1];
        }

        // The month button that holds the focused element, if any.
        private StremioCalendarMonthButton? CalendarMonthButtonOf(DependencyObject? focused)
        {
            if (focused is null || !IsDescendantOf(focused, CalendarMonthSelector))
                return null;
            if (IsDescendantOf(focused, CalendarMonthButton(StremioCalendarMonthButton.Previous)))
                return StremioCalendarMonthButton.Previous;
            if (IsDescendantOf(focused, CalendarMonthButton(StremioCalendarMonthButton.Next)))
                return StremioCalendarMonthButton.Next;
            return null;
        }

        // Up from the grid's first week goes to the month button nearer the
        // cell (Core StremioCalendarNavigation). XY focus went to the search
        // box from most cells, and to the rail from a cell entered from it
        // (waves 26 and 27). Inside the grid, the GridView moves up a week.
        // The cell is found by the grid's own index, not a DataContext test,
        // which never matched on 544 (the container's DataContext is null).
        private bool TryMoveCalendarFocus(
            DependencyObject? focused,
            FocusNavigationDirection direction)
        {
            // Up from a month button stays there: they are the top of the
            // route's content (Core UpFromMonthButton). XY focus went to the
            // search box and opened the search history (waves 28 and 29).
            if (direction == FocusNavigationDirection.Up &&
                CalendarMonthButtonOf(focused) is StremioCalendarMonthButton monthButton)
            {
                StremioCalendarMonthButton kept = StremioCalendarNavigation.UpFromMonthButton(monthButton);
                bool keptFocus = CalendarMonthButton(kept).Focus(FocusState.Keyboard);
                TraceCalendarFocus($"Up from month button {monthButton}: stays on {kept}, focused {keptFocus}");
                return true;
            }
            if (direction != FocusNavigationDirection.Up ||
                focused is null ||
                !IsDescendantOf(focused, CalendarGrid))
            {
                return false;
            }
            int index = CalendarGrid.IndexFromContainer(focused);
            FrameworkElement? cell = index < 0
                ? null
                : CalendarGrid.ContainerFromIndex(index)?.As<FrameworkElement>();
            StremioCalendarMonthButton? target = cell is null
                ? null
                : StremioCalendarNavigation.MonthButtonAbove(
                    index,
                    CalendarHorizontalCenter(cell),
                    CalendarHorizontalCenter(CalendarMonthButton(StremioCalendarMonthButton.Previous)),
                    CalendarHorizontalCenter(CalendarMonthButton(StremioCalendarMonthButton.Next)));
            bool moved = target is StremioCalendarMonthButton button &&
                CalendarMonthButton(button).Focus(FocusState.Keyboard);
            TraceCalendarFocus($"Up from {DescribeCalendarFocus(focused)}: cell {index}, " +
                $"target {target?.ToString() ?? "none (the grid moves)"}, moved {moved}");
            return moved;
        }

        private double CalendarHorizontalCenter(FrameworkElement element) =>
            element.TransformToVisual(CalendarMainGrid)
                .TransformPoint(new Windows.Foundation.Point(element.ActualWidth / 2, 0)).X;

        // The focused element's projected type and its DataContext's type:
        // on the device this shows what a cell container hands back.
        private static string DescribeCalendarFocus(DependencyObject? focused) =>
            focused is FrameworkElement element
                ? $"{element.GetType().Name} (DataContext {element.DataContext?.GetType().Name ?? "null"})"
                : focused?.GetType().Name ?? "none";

        [System.Diagnostics.Conditional("STREMIO_QA_CHANNEL")]
        private static void TraceCalendarFocus(string message)
        {
#if STREMIO_QA_CHANNEL
            QaDiagnostics.RecordTrace("Calendar focus: " + message);
#endif
        }

        private async Task LoadCalendarEpisodeReleasesAsync()
        {
            calendarCancellation?.Cancel();
            calendarCancellation?.Dispose();
            calendarCancellation = shellCancellation is null
                ? new CancellationTokenSource()
                : CancellationTokenSource.CreateLinkedTokenSource(shellCancellation.Token);
            CancellationToken token = calendarCancellation.Token;
            StremioMediaCard[] series = StremioCalendarEpisodes.SelectSeries(
                LibraryItems,
                card => card.Metadata);
            if (series.Length == 0)
            {
                calendarEpisodeReleases.Clear();
                BuildCalendar();
                return;
            }

            try
            {
                StremioCatalogCoordinator coordinator = CreateCatalogCoordinator();
                IReadOnlyList<StremioCalendarEpisodeRelease> releases =
                    await StremioCalendarEpisodes.LoadCalendarEpisodeReleasesAsync(
                        series,
                        card => card.Metadata,
                        coordinator.LoadDetailsAsync,
                        calendarMonth,
                        TimeZoneInfo.Local,
                        AppendRuntimeDiagnosticAsync,
                        token);
                token.ThrowIfCancellationRequested();
                calendarEpisodeReleases.Clear();
                foreach (StremioCalendarEpisodeRelease release in releases)
                {
                    calendarEpisodeReleases.Add((
                        release.Date,
                        new StremioMediaCard(release.Preview),
                        release.VideoId));
                }
                BuildCalendar();
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
            }
            catch (Exception exception)
            {
                await AppendRuntimeDiagnosticAsync("Calendar episode load failed", exception);
            }
        }

        // Sign-out: a load in flight must not bring the old account's
        // series back.
        private void ResetCalendarEpisodeReleases()
        {
            calendarCancellation?.Cancel();
            calendarEpisodeReleases.Clear();
        }

        private async void CalendarSubscribeButton_Click(object sender, RoutedEventArgs e)
        {
            if (accountService.SignedInUser is null ||
                string.IsNullOrWhiteSpace(accountService.SignedInUser.Id))
            {
                UpdateAccountUi(Localized(
                    "CalendarSubscriptionRequiresAccountStatus",
                    "Link your Stremio account before subscribing to the calendar."));
                return;
            }

            bool launched = await TryLaunchExternalUriAsync(
                StremioCalendarSubscription.BuildSubscriptionUri(accountService.SignedInUser.Id),
                "Calendar subscription URI launch failed");
            UpdateAccountUi(launched
                ? Localized(
                    "CalendarSubscriptionOpenedStatus",
                    "The Stremio calendar subscription was opened.")
                : Localized(
                    "CalendarSubscriptionFailedStatus",
                    "The calendar subscription could not be opened."));
        }
    }
}
