using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Stremio.Account;
using Stremio.Addons;
using Stremio.Library;
using Stremio.Navigation;
using Stremio.Playback;
using Stremio.Presentation;
using Stremio.Ratings;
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
        private readonly IStremioRatingApiClient ratingApiClient =
            new StremioRatingApiClient(ShellHttpTransport);
        private readonly StremioLibraryNotifications libraryNotifications =
            new(AppendRuntimeDiagnosticAsync);
        private string librarySort = StremioLibraryFilter.LastWatchedSort;
        private StremioRatingStatus? currentRating;
        private readonly List<StremioLibraryItem> libraryTombstones = [];

        public ObservableCollection<StremioMediaCard> LibraryItems { get; } = new();

        public ObservableCollection<StremioMediaCard> FilteredLibraryItems { get; } = new();

        private void MediaCard_ContextRequested(
            UIElement sender,
            ContextRequestedEventArgs e)
        {
            if (sender is not Button { DataContext: StremioMediaCard card } button)
                return;

            // A Board, Discover or Search card shows the title's record, so
            // its menu offers the same Play and Mark watched as the record's.
            TakeTitleRecord(card);
            IReadOnlyList<StremioMediaCardMenuEntry> entries = StremioMediaCardMenu.Build(
                inLibrary: LibraryItems.Any(item => SameMedia(item, card)),
                inContinueWatching: ContinueWatchingItems.Any(item => SameMedia(item, card)),
                watched: StremioWatchedState.IsTitleWatched(card),
                hasLastStream: streamsBucket.Find(card.Id, card.ResumeVideoId) is not null);
            if (entries.Count == 0)
                return;

            MenuFlyout flyout = RentMenuFlyout(ShellFlyout.MediaCard, AttachMediaCardMenuLifetime);
            bool inContinueWatchingRow = IsDescendantOf(button, ContinueWatchingList);
            bool inLibraryGrid = IsDescendantOf(button, LibraryGrid);
            void AddAction(string label, Func<Task> action)
            {
                var item = new MenuFlyoutItem { Text = label };
                item.Click += async (_, _) =>
                {
                    // Dismiss, Mark watched and Remove take a Continue
                    // Watching card out of its row; Remove and Mark watched
                    // take a Library card off its page or move it. Focus
                    // then stays there.
                    if (inContinueWatchingRow)
                        ArmContinueWatchingMenuFocus(card);
                    else if (inLibraryGrid)
                        ArmLibraryMenuFocus(card);
                    await action();
                };
                flyout.Items.Add(item);
            }

            foreach (StremioMediaCardMenuEntry entry in entries)
            {
                switch (entry)
                {
                    case StremioMediaCardMenuEntry.Play:
                        AddAction(
                            Localized("LibraryPlay", "Play"),
                            () => PlayMediaCardFromMenuAsync(card));
                        break;
                    case StremioMediaCardMenuEntry.Details:
                        AddAction(
                            Localized("LibraryDetails", "Details"),
                            () => OpenCardDetailsAsync(card, inContinueWatchingRow));
                        break;
                    case StremioMediaCardMenuEntry.Dismiss:
                        AddAction(
                            Localized("LibraryDismiss", "Dismiss"),
                            () => DismissMediaCardAsync(card));
                        break;
                    case StremioMediaCardMenuEntry.MarkWatched:
                        AddAction(
                            Localized("MarkWatched", "Mark watched"),
                            () => ToggleMediaCardWatchedAsync(card));
                        break;
                    case StremioMediaCardMenuEntry.MarkUnwatched:
                        AddAction(
                            Localized("MarkUnwatched", "Mark unwatched"),
                            () => ToggleMediaCardWatchedAsync(card));
                        break;
                    case StremioMediaCardMenuEntry.Remove:
                        AddAction(
                            Localized("LibraryRemove", "Remove"),
                            () => ToggleLibraryAsync(card));
                        break;
                }
            }

            mediaCardMenuOpener = (flyout, button);
            flyout.ShowAt(button);
            e.Handled = true;
        }

        private async Task PlayMediaCardFromMenuAsync(StremioMediaCard card)
        {
            // Like the official LibItem, Play replays the stream last played
            // for the card's video, never another source; the menu offers it
            // only when this device has one.
            if (streamsBucket.Find(card.Id, card.ResumeVideoId) is not StremioStreamsItem lastStream)
                return;

            // The details open over the page before the menu's Closed work
            // runs, and Back from the player returns to them, as after a
            // source picked there.
            await OpenMediaDetailsAsync(card);
            if (!ReferenceEquals(selectedMediaCard, card) || !mediaDetailsOverlayOpen)
                return;

            // Series details stop at the episode picker; open the stream's
            // episode so Back from the player lands on its sources.
            if (EpisodePickerPanel.Visibility == Visibility.Visible && !episodeDetailsOpen)
            {
                StremioEpisodeCard? episode = DetailEpisodeItems.FirstOrDefault(candidate => string.Equals(
                    candidate.Video.Id,
                    lastStream.VideoId,
                    StringComparison.Ordinal));
                if (episode is not null)
                {
                    await OpenEpisodeDetailsAsync(episode);
                    if (!episodeDetailsOpen ||
                        !ReferenceEquals(selectedMediaCard, card) ||
                        !string.Equals(selectedVideoId, episode.Video.Id, StringComparison.Ordinal))
                    {
                        return;
                    }
                }
            }

            var stream = new StremioStreamCard(lastStream.ToStreamResult(addonService.InstalledAddons));
            ReportShellHttpStage(
                $"Card menu Play: last stream provider={stream.ProviderName} video={lastStream.VideoId}");
            CancellationToken token = detailsRequests.Token;
            await PlayOfficialStreamAsync(
                stream,
                card,
                lastStream.VideoId,
                token);
        }

        // The card menu's Dismiss, like the official RewindLibraryItem: the
        // title's record loses its resume point and keeps its flags. The
        // card leaves Continue Watching even when that record is removed.
        private async Task DismissMediaCardAsync(StremioMediaCard card)
        {
            TakeTitleRecord(card);
            StremioWatchedState.Dismiss(card, DateTimeOffset.UtcNow);
            StremioLibraryItem accountChange = UpdateTitleRecord(card);
            StremioMediaCard? continueCard = ContinueWatchingItems.FirstOrDefault(
                item => SameMedia(item, card));
            if (continueCard is not null)
                ContinueWatchingItems.Remove(continueCard);

            UpdateContinueWatchingVisibility();
            PersistContinueWatching();
            await TryPushLibraryItemAsync(accountChange);
        }

        // The card menu's and the Discover preview's Mark watched/unwatched.
        // A Board or Discover card toggles the title's record, never its own
        // empty state over the Library card or the temporary record.
        private async Task ToggleMediaCardWatchedAsync(StremioMediaCard card)
        {
            TakeTitleRecord(card);
            StremioWatchedState.ToggleCard(card, DateTimeOffset.UtcNow);
            StremioLibraryItem accountChange = UpdateTitleRecord(card);
            ApplyLibraryFilter();
            await TryPushLibraryItemAsync(accountChange);
        }

        private async void DetailEpisodeWatched_Click(
            object sender,
            RoutedEventArgs e)
        {
            if (sender is not Button { DataContext: StremioEpisodeCard episode } ||
                selectedMediaCard is null ||
                selectedMetaDetails is null)
            {
                return;
            }

            bool markWatched = StremioWatchedState.ToggleEpisode(
                selectedMediaCard,
                selectedMetaDetails,
                episode.Video.Id,
                DateTimeOffset.UtcNow);

            StremioLibraryItem accountChange = UpdateTitleRecord(selectedMediaCard);
            ApplyLibraryFilter();
            if (DetailSeasonCombo.SelectedItem is StremioSeasonOption season)
                PopulateEpisodesForSeason(season.Number);
            UpdateDetailWatchedButton();
            StreamsStatusText.Text = markWatched
                ? Localized("EpisodeMarkedWatched", "Episode marked as watched.")
                : Localized("EpisodeMarkedUnwatched", "Episode marked as unwatched.");

            await TryPushLibraryItemAsync(accountChange);
        }

        private async void MarkSeasonWatchedButton_Click(
            object sender,
            RoutedEventArgs e)
        {
            if (selectedMediaCard is null ||
                selectedMetaDetails is null ||
                DetailSeasonCombo.SelectedItem is not StremioSeasonOption season)
            {
                return;
            }

            if (StremioWatchedState.ToggleSeason(
                    selectedMediaCard,
                    selectedMetaDetails,
                    season.Number,
                    DateTimeOffset.UtcNow) is not bool markWatched)
            {
                return;
            }

            StremioLibraryItem accountChange = UpdateTitleRecord(selectedMediaCard);
            PopulateEpisodesForSeason(season.Number);
            UpdateEpisodePickerActions();
            UpdateDetailWatchedButton();
            StreamsStatusText.Text = markWatched
                ? Localized("SeasonMarkedWatched", "Season marked as watched.")
                : Localized("SeasonMarkedUnwatched", "Season marked as unwatched.");

            await TryPushLibraryItemAsync(accountChange);
        }

        private async void SeriesNotificationsButton_Click(
            object sender,
            RoutedEventArgs e)
        {
            if (selectedMediaCard is null)
                return;
            // The details can close while the push is in flight, which clears
            // selectedMediaCard, so the code after the push reads this card.
            StremioMediaCard card = selectedMediaCard;
            StremioMediaCard? libraryCard = LibraryItems.FirstOrDefault(
                item => SameMedia(item, card));
            if (libraryCard is null)
            {
                StreamsStatusText.Text = Localized(
                    "AddToLibraryForNotifications",
                    "Add this series to your library to receive notifications.");
                return;
            }

            bool notificationsOn = StremioLibraryNotifications.ToggleNotifications(
                card,
                libraryCard,
                DateTimeOffset.UtcNow);
            PersistLibrary();
            UpdateEpisodePickerActions();
            StreamsStatusText.Text = notificationsOn
                ? Localized("NotificationsEnabled", "Notifications enabled.")
                : Localized("NotificationsDisabled", "Notifications disabled.");
            await TryPushLibraryItemAsync(StremioAccountLibrary.ToAccountLibraryItem(
                libraryCard,
                removed: false,
                temporary: false));
            // The badge refresh is for the Library and Continue Watching, so
            // it runs whether or not the details are still open.
            if (!card.NoNotifications && shellCancellation is not null)
                _ = LoadLibraryNotificationsAsync(shellCancellation.Token);
        }

        private async void LibraryActionButton_Click(object sender, RoutedEventArgs e)
        {
            if (selectedMediaCard is null)
                return;

            // The push completes even if the details close or open another
            // title meanwhile; only the same open details redraw their buttons.
            StremioMediaCard card = selectedMediaCard;
            CancellationTokenSource? requestCancellation = detailsRequests.Current;
            await ToggleLibraryAsync(card);
            if (requestCancellation is null ||
                !IsCurrentDetailsRequest(card, requestCancellation))
            {
                return;
            }
            UpdateLibraryActionButton(card);
            UpdateEpisodePickerActions();
        }

        private void UpdateLibraryActionButton(StremioMediaCard card)
        {
            LibraryAddIcon.Visibility = card.IsInLibrary
                ? Visibility.Collapsed
                : Visibility.Visible;
            LibraryRemoveIcon.Visibility = card.IsInLibrary
                ? Visibility.Visible
                : Visibility.Collapsed;
            AutomationProperties.SetName(LibraryActionButton, card.LibraryActionText);
        }

        private async Task LoadRatingStatusAsync(
            StremioMediaCard card,
            CancellationTokenSource requestCancellation)
        {
            CancellationToken cancellationToken = requestCancellation.Token;
            string? authKey = accountService.TryLoadAuthKey();
            bool supported = accountService.SignedInUser is not null &&
                !string.IsNullOrWhiteSpace(authKey) &&
                StremioRatingApiClient.IsSupported(card.Id, card.Type);
            if (!supported)
            {
                currentRating = null;
                UpdateRatingButtons(card, loading: false);
                return;
            }

            UpdateRatingButtons(card, loading: true);
            try
            {
                StremioRatingStatus? loadedRating = await ratingApiClient.GetStatusAsync(
                    authKey!,
                    card.Id,
                    card.Type,
                    cancellationToken);
                if (!IsCurrentDetailsRequest(card, requestCancellation))
                    return;
                currentRating = loadedRating;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                if (IsCurrentDetailsRequest(card, requestCancellation))
                {
                    currentRating = null;
                    StreamsStatusText.Text = Localized(
                        "RatingLoadFailed",
                        "Your rating could not be loaded.");
                }
                await AppendRuntimeDiagnosticAsync("Rating load failed", exception);
            }
            finally
            {
                if (IsCurrentDetailsRequest(card, requestCancellation))
                    UpdateRatingButtons(card, loading: false);
            }
        }

        private async void RatingButton_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button { Tag: string tag } || selectedMediaCard is null)
                return;
            StremioRatingStatus? next = StremioRatingSelection.Next(
                currentRating,
                StremioRatingSelection.FromTag(tag));
            string? authKey = accountService.TryLoadAuthKey();
            if (string.IsNullOrWhiteSpace(authKey) ||
                !StremioRatingApiClient.IsSupported(
                    selectedMediaCard.Id,
                    selectedMediaCard.Type))
            {
                return;
            }

            StremioMediaCard card = selectedMediaCard;
            CancellationTokenSource? requestCancellation = detailsRequests.Current;
            if (requestCancellation is null)
                return;
            CancellationToken token = requestCancellation.Token;
            UpdateRatingButtons(card, loading: true);
            try
            {
                StremioRatingStatus? savedRating = await ratingApiClient.SetStatusAsync(
                    authKey,
                    card.Id,
                    card.Type,
                    next,
                    token);
                if (!IsCurrentDetailsRequest(card, requestCancellation))
                    return;
                currentRating = savedRating;
                StreamsStatusText.Text = Localized("RatingSaved", "Rating saved.");
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                if (IsCurrentDetailsRequest(card, requestCancellation))
                {
                    StreamsStatusText.Text = Localized(
                        "RatingSaveFailed",
                        "Your rating could not be saved.");
                }
                await AppendRuntimeDiagnosticAsync("Rating save failed", exception);
            }
            finally
            {
                if (IsCurrentDetailsRequest(card, requestCancellation))
                    UpdateRatingButtons(card, loading: false);
            }
        }

        private void UpdateRatingButtons(StremioMediaCard card, bool loading)
        {
            bool supported = accountService.SignedInUser is not null &&
                StremioRatingApiClient.IsSupported(card.Id, card.Type);
            RatingLikeButton.Visibility = supported ? Visibility.Visible : Visibility.Collapsed;
            RatingLoveButton.Visibility = supported ? Visibility.Visible : Visibility.Collapsed;
            RatingLikeButton.IsEnabled = supported && !loading;
            RatingLoveButton.IsEnabled = supported && !loading;
            bool liked = currentRating == StremioRatingStatus.Liked;
            bool loved = currentRating == StremioRatingStatus.Loved;
            RatingLikeButton.Opacity = liked ? 1 : 0.62;
            RatingLoveButton.Opacity = loved ? 1 : 0.62;
            RatingLikeOutlineIcon.Visibility = liked ? Visibility.Collapsed : Visibility.Visible;
            RatingLikeFilledIcon.Visibility = liked ? Visibility.Visible : Visibility.Collapsed;
            RatingLoveOutlineIcon.Visibility = loved ? Visibility.Collapsed : Visibility.Visible;
            RatingLoveFilledIcon.Visibility = loved ? Visibility.Visible : Visibility.Collapsed;
            AutomationProperties.SetName(
                RatingLikeButton,
                currentRating == StremioRatingStatus.Liked
                    ? Localized("Unlike", "Unlike")
                    : Localized("Like", "Like"));
            AutomationProperties.SetName(
                RatingLoveButton,
                currentRating == StremioRatingStatus.Loved
                    ? Localized("Unlove", "Unlove")
                    : Localized("Love", "Love"));
        }

        // Every Library add and remove (details, Discover preview, card menu)
        // comes here. An add keeps the title's watch state from its
        // Continue Watching card or tombstone; a removal takes the title
        // out of Continue Watching.
        private async Task ToggleLibraryAsync(StremioMediaCard card)
        {
            StremioLibraryItem accountChange = StremioLibraryMembership.Toggle(
                LibraryItems,
                ContinueWatchingItems,
                libraryTombstones,
                card,
                DateTimeOffset.UtcNow);
            PersistLibrary();
            ApplyLibraryFilter();
            BuildCalendar();
            SynchronizeAllLibraryFlags();
            PersistLibraryTombstones();
            UpdateContinueWatchingVisibility();
            PersistContinueWatching();
            await TryPushLibraryItemAsync(accountChange);
        }

        private async void MarkWatchedButton_Click(object sender, RoutedEventArgs e)
        {
            if (selectedMediaCard is null)
                return;

            StremioMediaCard? libraryCard = LibraryItems.FirstOrDefault(
                item => SameMedia(item, selectedMediaCard));
            StremioDetailWatchedChange change = StremioWatchedState.ToggleDetail(
                selectedMediaCard,
                libraryCard,
                selectedMetaDetails,
                selectedVideoId,
                DateTimeOffset.UtcNow);
            if (change.EpisodeChanged &&
                DetailSeasonCombo.SelectedItem is StremioSeasonOption season)
            {
                PopulateEpisodesForSeason(season.Number);
            }

            StremioLibraryItem accountChange = UpdateTitleRecord(selectedMediaCard);
            ApplyLibraryFilter();
            UpdateDetailWatchedButton();
            StreamsStatusText.Text = change.Watched
                ? Localized("MarkedWatched", "Marked as watched.")
                : Localized("MarkedUnwatched", "Marked as unwatched.");
            await TryPushLibraryItemAsync(accountChange);
        }

        // A card shows the title's account record (the details, the card
        // menu, the Discover preview).
        private void TakeTitleRecord(StremioMediaCard card) =>
            StremioLibraryMembership.TakeTitleRecord(
                LibraryItems,
                ContinueWatchingItems,
                libraryTombstones,
                card);

        // The watched actions (the details' button, episode and season marks,
        // the card menu's and Discover preview's Mark watched) change the
        // title's account record and keep its flags: the Library's card, a
        // tombstone that stays removed, or a temporary record that Continue
        // Watching follows and the tombstones keep outside it. Everything is
        // saved before the push.
        private StremioLibraryItem UpdateTitleRecord(StremioMediaCard card)
        {
            StremioLibraryItem accountChange = StremioLibraryMembership.UpdateTitleRecord(
                LibraryItems,
                ContinueWatchingItems,
                libraryTombstones,
                card);
            PersistLibrary();
            PersistLibraryTombstones();
            UpdateContinueWatchingVisibility();
            PersistContinueWatching();
            return accountChange;
        }

        // Playback changed the playing card, which is its title's record
        // now: outside the Library and Continue Watching (finished, or a
        // watched title played again) the tombstones keep it.
        private void KeepPlayedRecord(StremioMediaCard card)
        {
            if (StremioLibraryMembership.KeepPlayedRecord(
                    LibraryItems,
                    ContinueWatchingItems,
                    libraryTombstones,
                    card))
            {
                PersistLibraryTombstones();
            }
        }

        private void UpdateDetailWatchedButton()
        {
            bool watched = IsSelectedDetailWatched();
            AutomationProperties.SetName(
                MarkWatchedButton,
                watched
                    ? Localized("MarkUnwatched", "Mark unwatched")
                    : Localized("MarkWatched", "Mark watched"));
            MarkWatchedIcon.Visibility = watched
                ? Visibility.Collapsed
                : Visibility.Visible;
            MarkUnwatchedIcon.Visibility = watched
                ? Visibility.Visible
                : Visibility.Collapsed;
            MarkWatchedButton.Opacity = watched ? 1 : 0.78;
        }

        private bool IsSelectedDetailWatched() =>
            selectedMediaCard is not null &&
            StremioWatchedState.IsDetailWatched(
                selectedMediaCard,
                selectedMetaDetails,
                selectedVideoId);

        private void LibraryFilter_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (shellInitialized)
                ApplyLibraryFilter();
        }

        private void LibrarySortButton_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button button)
                librarySort = button.Tag?.ToString() ?? StremioLibraryFilter.LastWatchedSort;
            ApplyLibraryFilter();
        }

        private void ApplyLibraryFilter()
        {
            UpdateLibrarySortVisuals();
            StremioMediaCard[] filtered = StremioLibraryFilter.Apply(
                LibraryItems,
                GetComboTag(LibraryTypeCombo, StremioLibraryFilter.AllTypes),
                librarySort,
                CultureInfo.CurrentCulture);
            if (!FilteredLibraryItems.SequenceEqual(filtered))
            {
                if (FilteredLibraryItems.Count > 0)
                    FilteredLibraryItems.Clear();
                foreach (StremioMediaCard item in filtered)
                    FilteredLibraryItems.Add(item);
            }
            LibraryEmptyText.Text = LibraryItems.Count == 0
                ? Localized(
                    "LibraryEmptyStatus",
                    "Your library is empty. Add a movie or series from its details page.")
                : Localized(
                    "LibraryNoMatchesStatus",
                    "No library items match the selected filters.");
            LibraryEmptyText.Visibility = FilteredLibraryItems.Count == 0
                ? Visibility.Visible
                : Visibility.Collapsed;
        }

        // The Library card a card menu action was chosen on, and its index on
        // the page then.
        private (StremioMediaCard Card, int Index)? pendingLibraryMenuFocus;

        private void ArmLibraryMenuFocus(StremioMediaCard card)
        {
            int index = FilteredLibraryItems.IndexOf(card);
            pendingLibraryMenuFocus = index >= 0 ? (card, index) : null;
        }

        // Run from the card menu's Closed (MainPage.HomeNavigation.cs).
        // Remove, and Mark watched under the Watched or Not Watched filter,
        // take the card off the page; Mark watched under Most Watched moves
        // it. ApplyLibraryFilter refills the page while the menu closes, and
        // the Popup hands focus back to the card's old Button, which the
        // refill gave to another card or took off the page. When the first
        // card left, that Button showed the next card (QA 494); when the last
        // card leaves or the page empties, no card has it. Focus goes to the
        // card where it is now, else to the card that took its index (the
        // previous one when it was last), else to the type filter.
        private void KeepFocusInLibraryGrid()
        {
            if (pendingLibraryMenuFocus is not (StremioMediaCard card, int index))
                return;
            pendingLibraryMenuFocus = null;
            // Play and Details open the details over the page and focus them.
            if (currentShellView != ShellView.Library || mediaDetailsOverlayOpen)
                return;
            StremioMediaCard? shown = FilteredLibraryItems.FirstOrDefault(
                item => SameMedia(item, card));
            int newIndex = shown is null ? -1 : FilteredLibraryItems.IndexOf(shown);
            int target = CardMenuFocusPolicy.CardAfterChange(index, newIndex, FilteredLibraryItems.Count);
            // An empty page keeps only its filters and the empty text.
            Control? next = target >= 0
                ? FocusableItemControl(LibraryGrid, target)
                : LibraryTypeCombo;
            bool focused = next?.Focus(FocusState.Keyboard) == true;
            string moved = newIndex < 0 ? "left" : newIndex == index ? "stayed" : "moved";
            string placed = target >= 0
                ? $"card {target + 1} of {FilteredLibraryItems.Count}"
                : "the type filter";
            TraceLibraryFocus($"card {index + 1} {moved}: {placed} {focused}");
            if (!focused)
                return;
            // Focus from code has no direction: the card is the Library
            // position LT/RT and Back return to, not the card that left.
            ObserveShellContentFocus(next);
            pendingRouteEntryFocus = null;
        }

        [System.Diagnostics.Conditional("STREMIO_QA_CHANNEL")]
        private static void TraceLibraryFocus(string message)
        {
#if STREMIO_QA_CHANNEL
            QaDiagnostics.RecordTrace("Library focus: " + message);
#endif
        }

        private void UpdateLibrarySortVisuals()
        {
            // App.xaml's StremioChipSelectedBrush; a resource cast does not survive Release NativeAOT.
            Brush selectedBackground = CreateShellBrush(0xFF, 0x12, 0x45, 0xA6);
            Brush muted = CreateShellBrush(0x99, 0xFF, 0xFF, 0xFF);
            Brush transparent = new SolidColorBrush(Colors.Transparent);
            Button[] buttons =
            {
                LastWatchedSortButton,
                AscendingSortButton,
                DescendingSortButton,
                MostWatchedSortButton,
                WatchedSortButton,
                NotWatchedSortButton,
            };

            foreach (Button button in buttons)
            {
                bool selected = string.Equals(
                    button.Tag?.ToString(),
                    librarySort,
                    StringComparison.OrdinalIgnoreCase);
                button.Background = selected ? selectedBackground : transparent;
                button.Foreground = selected
                    ? new SolidColorBrush(Colors.White)
                    : muted;
            }
        }

        private static bool SameMedia(StremioMediaCard left, StremioMediaCard right) =>
            StremioLibraryMembership.SameMedia(left, right);

        private void SynchronizeAllLibraryFlags()
        {
            foreach (StremioHomeCatalogRowViewModel row in HomeCatalogRows)
                SynchronizeLibraryFlags(row.Items);
            SynchronizeLibraryFlags(DiscoverItems);
            SynchronizeLibraryFlags(SearchResultItems);
        }

        private void SynchronizeLibraryFlags(IEnumerable<StremioMediaCard> cards)
        {
            StremioLibraryMembership.SynchronizeFlags(cards, LibraryItems);
        }

        private async Task LoadLibraryNotificationsAsync(
            CancellationToken cancellationToken)
        {
            CancellationToken token = libraryNotifications.Begin(cancellationToken);

            ClearNotificationCounts();
            if (accountService.SignedInUser is null)
                return;

            StremioMediaCard[] series = StremioLibraryNotifications.SelectSeries(LibraryItems);
            if (series.Length == 0)
                return;

            StremioCatalogCoordinator coordinator = CreateCatalogCoordinator();
            await libraryNotifications.LoadLibraryNotificationsAsync(
                series,
                coordinator.LoadDetailsAsync,
                ContinueWatchingItems,
                token);
        }

        private void ClearNotificationCounts()
        {
            foreach (StremioMediaCard card in LibraryItems.Concat(ContinueWatchingItems))
                card.NotificationCount = 0;
        }

        private async Task TryPushLibraryItemAsync(StremioLibraryItem item)
        {
            string? authKey = accountService.TryLoadAuthKey();
            if (string.IsNullOrWhiteSpace(authKey) || shellCancellation is null)
                return;
            try
            {
                await accountApiClient.PutLibraryAsync(
                    authKey,
                    [item],
                    shellCancellation.Token);
            }
            catch (OperationCanceledException) when (shellCancellation.IsCancellationRequested)
            {
            }
            catch (Exception exception)
            {
                await AppendRuntimeDiagnosticAsync("Library item push failed", exception);
                if (accountService.SignedInUser is not null)
                    UpdateAccountUi(Localized(
                        "LibrarySyncDeferredStatus",
                        "Saved locally; library sync will retry later."));
            }
        }

        private void PersistLibrary()
        {
            localStateStore.PersistLibrary(
                LibraryItems.Select(StremioMediaCardLocalRecord.ToRecord));
        }

        private void RestoreLibrary()
        {
            localStateStore.RestoreLibrary(record =>
            {
                StremioMediaCard card = StremioMediaCardLocalRecord.ToCard(record);
                card.IsInLibrary = true;
                LibraryItems.Add(card);
            });
        }

        // Once per install, before the first account sync: titles that builds
        // reading watched from the progress saved as watched keep reading so
        // (StremioWatchedState.CountLegacyWatched). The tombstones need none;
        // those builds saved them with the count the push filled in. A
        // Continue Watching card can be the Library's card, and its saved
        // line restores over that card, so both files are saved.
        private void CountLegacyWatchedTitles()
        {
            if (!localStateStore.NeedsLegacyWatchedCount())
                return;

            bool libraryCounted = StremioWatchedState.CountLegacyWatched(LibraryItems);
            bool continueCounted = StremioWatchedState.CountLegacyWatched(ContinueWatchingItems);
            if (libraryCounted || continueCounted)
            {
                PersistLibrary();
                PersistContinueWatching();
            }
            localStateStore.MarkLegacyWatchedCounted();
        }

        private void PersistLibraryTombstones()
        {
            localStateStore.PersistLibraryTombstones(libraryTombstones);
        }

        private void RestoreLibraryTombstones()
        {
            localStateStore.RestoreLibraryTombstones(libraryTombstones.Add);
        }
    }
}
