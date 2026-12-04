using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Stremio.Addons;
using Stremio.Details;
using Stremio.Navigation;
using Stremio.Playback;
using Stremio.Presentation;
using Windows.UI.Core;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Automation;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Controls.Primitives;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Media;

namespace Stremio
{
    public sealed partial class MainPage
    {
        private readonly StremioDetailsRequests detailsRequests = new();
        private bool mediaDetailsOverlayOpen;
        private bool episodeDetailsOpen;
        private bool episodePickerUpdating;
        private StremioMediaCard? selectedMediaCard;
        private AddonMetaDetails? selectedMetaDetails;
        private string? selectedVideoId;
        // The video whose sources the open details were opened on (a
        // Continue Watching card, a detail link), for a meta that loads again.
        private string? detailsSourcesVideoId;
        private readonly List<StremioStreamCard> loadedStreamItems = [];

        public ObservableCollection<StremioStreamCard> OfficialStreamItems { get; } = new();

        public ObservableCollection<StremioSeasonOption> DetailSeasonItems { get; } = new();

        public ObservableCollection<StremioEpisodeCard> DetailEpisodeItems { get; } = new();

        public ObservableCollection<string> MediaDetailsGenreItems { get; } = new();

        public ObservableCollection<string> MediaDetailsCastItems { get; } = new();

        public ObservableCollection<string> MediaDetailsDirectorItems { get; } = new();

        private async void MediaCard_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button { DataContext: StremioMediaCard card } button)
                return;
            await OpenCardDetailsAsync(card, IsDescendantOf(button, ContinueWatchingList));
        }

        // A Continue Watching card and its menu's Details open on the
        // record's episode sources while it has a resume point, like the
        // official card (core LibraryItemDeepLinks.meta_details_streams).
        // Library, catalog and other cards open the episode list.
        private Task OpenCardDetailsAsync(StremioMediaCard card, bool inContinueWatchingRow) =>
            inContinueWatchingRow && StremioContinueWatching.SourcesVideoId(card) is string videoId
                ? OpenMediaDetailsAsync(card, videoId)
                : OpenMediaDetailsAsync(card);

        // With sourcesVideoId the details open on that episode's sources
        // instead of the list, and Back goes to the list on its season.
        private async Task OpenMediaDetailsAsync(StremioMediaCard card, string? sourcesVideoId = null)
        {
            CancellationTokenSource requestCancellation = detailsRequests.Begin(
                shellCancellation?.Token ?? CancellationToken.None);
            CancellationToken token = requestCancellation.Token;

            // A Board, Discover or Search card has no watch state of its own;
            // the details show, play and change the title's account record.
            TakeTitleRecord(card);

            selectedMediaCard = card;
            selectedMetaDetails = null;
            selectedVideoId = null;
            detailsSourcesVideoId = sourcesVideoId;
            currentRating = null;
            episodeDetailsOpen = false;
            detailsRequests.InvalidateStreams();
            card.IsInLibrary = LibraryItems.Any(item => SameMedia(item, card));
            PopulateMediaDetails(card.Metadata, null);
            _ = LoadMediaDetailsImagesAsync(card.Metadata, token);
            OfficialStreamItems.Clear();
            loadedStreamItems.Clear();
            StreamProviderCombo.Items.Clear();
            DetailSeasonItems.Clear();
            DetailEpisodeItems.Clear();
            SetEpisodePickerVisibility(Visibility.Collapsed);
            EpisodeStreamPanel.Visibility = Visibility.Visible;
            EpisodeDetailsHeader.Visibility = Visibility.Collapsed;
            EpisodeDetailsThumbnailImage.Source = null;
            StreamsStatusText.Text = Localized(
                "StreamsLoadingStatus",
                "loading...");
            UpdateLibraryActionButton(card);
            TrailerButton.IsEnabled = false;
            UpdateRatingButtons(card, loading: false);
            UpdateDetailWatchedButton();
            PushShellOverlay(ShellNavigationDestination.DetailsOverlay);
            MediaDetailsOverlay.Visibility = Visibility.Visible;
            mediaDetailsOverlayOpen = true;
            // Visibility and the pointer/item-click focus transition settle on
            // separate dispatcher turns. Focusing during the same turn can be
            // rejected and leave the hidden global search box as the keyboard
            // owner behind the overlay. Apply layout first, then claim focus on
            // the following turn with a programmatic focus request.
            await Dispatcher.RunAsync(
                Windows.UI.Core.CoreDispatcherPriority.Low,
                () => MediaDetailsOverlay.UpdateLayout());
            FocusMovementResult focusResult = await FocusManager.TryFocusAsync(
                MediaDetailsBackButton,
                FocusState.Programmatic);
            if (!focusResult.Succeeded)
            {
                await Dispatcher.RunAsync(
                    Windows.UI.Core.CoreDispatcherPriority.Low,
                    () => TryFocusControl(MediaDetailsBackButton));
            }

            if (card.Id.StartsWith("local:", StringComparison.Ordinal))
            {
                StreamsStatusText.Text = Localized(
                    "NoPlayableStreams",
                    "No playable streams were found.");
                return;
            }

            try
            {
                StremioCatalogCoordinator coordinator = CreateCatalogCoordinator();
                AddonMetaDetails details = await coordinator.LoadDetailsAsync(card.Metadata, token);
                token.ThrowIfCancellationRequested();
                if (!detailsRequests.IsCurrent(requestCancellation) ||
                    !ReferenceEquals(selectedMediaCard, card) ||
                    !mediaDetailsOverlayOpen)
                {
                    return;
                }
                Task ratingTask = LoadRatingStatusAsync(card, requestCancellation);
                await ShowMediaDetailsMetaAsync(card, details, sourcesVideoId, token);
                await ratingTask;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
            }
            catch (Exception exception)
            {
                StreamsStatusText.Text = Localized(
                    "CatalogLoadFailedStatus",
                    "The content did not load, error occurred.");
                System.Diagnostics.Debug.WriteLine(exception);
            }
        }

        private bool IsCurrentDetailsRequest(
            StremioMediaCard card,
            CancellationTokenSource requestCancellation) =>
            detailsRequests.IsCurrent(requestCancellation) &&
            ReferenceEquals(selectedMediaCard, card) &&
            mediaDetailsOverlayOpen;

        // The title's meta arrived: its details and episode list, then the
        // sources of sourcesVideoId as if picked from the list, or without a
        // list the sources of the title's video.
        private async Task ShowMediaDetailsMetaAsync(
            StremioMediaCard card,
            AddonMetaDetails details,
            string? sourcesVideoId,
            CancellationToken token)
        {
            card.UpdateMetadata(details.Preview);
            PopulateMediaDetails(details.Preview, details);
            _ = LoadMediaDetailsImagesAsync(details.Preview, token);
            selectedMetaDetails = details;
            TrailerButton.IsEnabled = details.Trailers.Count > 0;
            AddonVideo? initialEpisode = PopulateEpisodePicker(details, sourcesVideoId);
            selectedVideoId = initialEpisode?.Id ?? details.Videos.FirstOrDefault()?.Id ?? card.Id;
            UpdateDetailWatchedButton();
            if (initialEpisode is not null)
            {
                ShowEpisodePicker(restoreFocus: false);
                // As if picked from the list: its sources, with focus on
                // the first one once they load.
                StremioEpisodeCard? sourcesEpisode = DetailEpisodeItems.FirstOrDefault(episode => string.Equals(
                    episode.Video.Id,
                    sourcesVideoId,
                    StringComparison.Ordinal));
                if (sourcesEpisode is not null)
                    await OpenEpisodeDetailsAsync(sourcesEpisode);
                return;
            }

            EpisodeStreamPanel.Visibility = Visibility.Visible;
            EpisodeDetailsHeader.Visibility = Visibility.Collapsed;
            await LoadStreamsForVideoAsync(card, selectedVideoId, token);
        }

        // Details opened during the startup restore (a cold protocol link,
        // a Continue Watching card) loaded the rating without the signed-in
        // user, and the meta and the sources with the built-in addons only.
        private void ReloadMediaDetailsAfterStartupRestore()
        {
            CancellationTokenSource? requestCancellation = detailsRequests.EndStartupRestore();
            if (requestCancellation is null ||
                selectedMediaCard is not StremioMediaCard card ||
                !IsCurrentDetailsRequest(card, requestCancellation))
            {
                return;
            }

            StremioDetailsRestoreReload reload = StremioDetailsRestoreReload.For(
                detailsLoaded: selectedMetaDetails is not null,
                previewOnly: selectedMetaDetails is { IsPreviewOnly: true },
                episodePickerShown: EpisodePickerPanel.Visibility == Visibility.Visible,
                playerShown: PlayerSurface.Visibility == Visibility.Visible);
            _ = AppendRuntimeDiagnosticAsync(
                $"Details reload after startup restore: rating={reload.Rating}, streams={reload.Streams}, meta={reload.Meta}",
                exception: null);
            if (reload.Rating)
                _ = LoadRatingStatusAsync(card, requestCancellation);
            if (reload.Streams && selectedVideoId is string videoId)
                _ = ReloadStreamsAfterStartupRestoreAsync(card, videoId, requestCancellation.Token);
            if (reload.Meta)
                _ = ReloadMetaAfterStartupRestoreAsync(card, requestCancellation);
        }

        // Official MetaDetails asks the restored profile's addons for the
        // meta when the profile changes (core meta_items_update), then loads
        // the streams of the video it shows. Details that kept the catalog
        // preview, as no built-in addon gave the meta, load it from the
        // restored addons and open on the video they were opened on.
        private async Task ReloadMetaAfterStartupRestoreAsync(
            StremioMediaCard card,
            CancellationTokenSource requestCancellation)
        {
            CancellationToken token = requestCancellation.Token;
            string? sourcesVideoId = detailsSourcesVideoId;
            try
            {
                AddonMetaDetails details = await CreateCatalogCoordinator()
                    .LoadDetailsAsync(card.Metadata, token);
                token.ThrowIfCancellationRequested();
                // A source that began to play meanwhile keeps the focus.
                if (!IsCurrentDetailsRequest(card, requestCancellation) ||
                    PlayerSurface.Visibility == Visibility.Visible)
                {
                    return;
                }

                _ = AppendRuntimeDiagnosticAsync(
                    $"Details meta reload after startup restore: previewOnly={details.IsPreviewOnly}, videos={details.Videos.Count}",
                    exception: null);
                // The episode list takes the sources' place, or the sources
                // empty while they load: focus leaves them first.
                if (IsDescendantOf(FocusManager.GetFocusedElement() as DependencyObject, EpisodeStreamPanel))
                    TryFocusControl(MediaDetailsBackButton);
                await ShowMediaDetailsMetaAsync(card, details, sourcesVideoId, token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
            }
            catch (Exception exception)
            {
                if (!IsCurrentDetailsRequest(card, requestCancellation))
                    return;

                StreamsStatusText.Text = NetworkAwareFailureMessage(
                    "CatalogLoadFailedStatus",
                    "The content did not load, error occurred.");
                await AppendRuntimeDiagnosticAsync("Details meta reload after startup restore failed", exception);
            }
        }

        private async Task ReloadStreamsAfterStartupRestoreAsync(
            StremioMediaCard card,
            string videoId,
            CancellationToken token)
        {
            // The list empties while it loads; a focused source would take
            // the focus with it.
            if (IsDescendantOf(FocusManager.GetFocusedElement() as DependencyObject, OfficialStreamsList))
                TryFocusControl(MediaDetailsBackButton);
            try
            {
                await LoadStreamsForVideoAsync(card, videoId, token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
            }
            catch (Exception exception)
            {
                if (!ReferenceEquals(selectedMediaCard, card) ||
                    !string.Equals(selectedVideoId, videoId, StringComparison.Ordinal))
                {
                    return;
                }

                StreamsStatusText.Text = NetworkAwareFailureMessage(
                    "CatalogLoadFailedStatus",
                    "The content did not load, error occurred.");
                await AppendRuntimeDiagnosticAsync("Sources reload after startup restore failed", exception);
            }
        }

        private AddonVideo? PopulateEpisodePicker(AddonMetaDetails details, string? sourcesVideoId)
        {
            episodePickerUpdating = true;
            try
            {
                DetailSeasonItems.Clear();
                DetailEpisodeItems.Clear();
                StremioEpisodePickerStart? picker = StremioEpisodePicker.Open(
                    details,
                    selectedMediaCard?.ResumeVideoId,
                    sourcesVideoId);
                if (picker is null)
                {
                    SetEpisodePickerVisibility(Visibility.Collapsed);
                    return null;
                }

                foreach (int season in picker.Seasons)
                    DetailSeasonItems.Add(new StremioSeasonOption(season));
                ApplyDetailSeasonColumnWidth(shellLayout);
                SetEpisodePickerVisibility(Visibility.Visible);
                DetailSeasonCombo.SelectedIndex = picker.SeasonIndex;
                PopulateEpisodesForSeason(picker.Season);
                UpdateEpisodePickerActions();
                return picker.Episode;
            }
            finally
            {
                episodePickerUpdating = false;
            }
        }

        private AddonVideo? PopulateEpisodesForSeason(int season)
        {
            DetailEpisodeItems.Clear();
            if (selectedMetaDetails is null)
                return null;

            IReadOnlyList<StremioPickerEpisode> episodes = StremioEpisodePicker.Episodes(
                selectedMetaDetails,
                season,
                selectedMediaCard?.WatchedField);
            foreach (StremioPickerEpisode episode in episodes)
            {
                DetailEpisodeItems.Add(new StremioEpisodeCard(
                    episode.Video,
                    LoadEpisodeThumbnailAsync,
                    episode.Watched,
                    userSettings.BlurUnwatchedEpisodeImages));
            }
            return episodes.FirstOrDefault()?.Video;
        }

        // 320 px: the 160 logical px a row shows, at the console's 200 % scale.
        private Task<ImageSource?> LoadEpisodeThumbnailAsync(Uri uri) =>
            TryLoadRemoteImageAsync(uri, 320, "Episode thumbnail load failed", detailsRequests.Token);

        private void DetailEpisodesList_ContainerContentChanging(
            ListViewBase sender,
            ContainerContentChangingEventArgs args)
        {
            if (args.InRecycleQueue && args.Item is StremioEpisodeCard card)
                card.ReleaseThumbnail();
        }

        private void DetailSeasonCombo_SelectionChanged(
            object sender,
            SelectionChangedEventArgs e)
        {
            if (episodePickerUpdating ||
                DetailSeasonCombo.SelectedItem is not StremioSeasonOption season ||
                selectedMediaCard is null ||
                selectedMetaDetails is null)
            {
                return;
            }

            AddonVideo? episode = PopulateEpisodesForSeason(season.Number);
            if (episode is null)
                return;
            selectedVideoId = episode.Id;
            UpdateEpisodePickerActions();
            UpdateDetailWatchedButton();
        }

        private async void DetailEpisode_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button { DataContext: StremioEpisodeCard episode } ||
                selectedMediaCard is null)
            {
                return;
            }

            await OpenEpisodeDetailsAsync(episode);
        }

        private async Task OpenEpisodeDetailsAsync(StremioEpisodeCard episode)
        {
            if (selectedMediaCard is null || !mediaDetailsOverlayOpen)
                return;

            StremioMediaCard card = selectedMediaCard;
            ShowEpisodeSources(episode);

            CancellationToken token = detailsRequests.Token;
            try
            {
                await LoadStreamsForVideoAsync(card, episode.Video.Id, token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
            }
            catch (Exception exception)
            {
                if (!episodeDetailsOpen ||
                    !ReferenceEquals(selectedMediaCard, card) ||
                    !string.Equals(selectedVideoId, episode.Video.Id, StringComparison.Ordinal))
                {
                    return;
                }

                StreamsStatusText.Text = NetworkAwareFailureMessage(
                    "CatalogLoadFailedStatus",
                    "The content did not load, error occurred.");
                await AppendRuntimeDiagnosticAsync("Episode sources failed", exception);
            }
        }

        // The episode's sources in place of the episode list, under its
        // code, title and release; Back goes to the list.
        private void ShowEpisodeSources(StremioEpisodeCard episode)
        {
            selectedVideoId = episode.Video.Id;
            episodeDetailsOpen = true;
            SetEpisodePickerVisibility(Visibility.Collapsed);
            EpisodeStreamPanel.Visibility = Visibility.Visible;
            EpisodeDetailsHeader.Visibility = Visibility.Visible;
            EpisodeDetailsThumbnailImage.Source = episode.ThumbnailSource;
            if (EpisodeDetailsThumbnailImage.Source is null && episode.Video.ThumbnailUri is not null)
                ShowEpisodeDetailsThumbnailWhenLoaded(episode);
            EpisodeDetailsLabelText.Text =
                StremioEpisodePicker.EpisodeCode(episode.Video) ?? episode.EpisodeLabel;
            EpisodeDetailsTitleText.Text = episode.Title;
            EpisodeDetailsReleaseText.Text = episode.ReleaseText;
            UpdateEpisodePickerActions();
            UpdateDetailWatchedButton();
        }

        // The episode's row may not have been shown, or its thumbnail is still
        // loading: the header takes it once it arrives, if still on this episode.
        private void ShowEpisodeDetailsThumbnailWhenLoaded(StremioEpisodeCard episode)
        {
            System.ComponentModel.PropertyChangedEventHandler? loaded = null;
            loaded = (_, args) =>
            {
                if (args.PropertyName != nameof(StremioEpisodeCard.ThumbnailSource))
                    return;
                episode.PropertyChanged -= loaded;
                if (episodeDetailsOpen &&
                    string.Equals(selectedVideoId, episode.Video.Id, StringComparison.Ordinal))
                {
                    EpisodeDetailsThumbnailImage.Source = episode.ThumbnailSource;
                }
            };
            episode.PropertyChanged += loaded;
        }

        // Official Player moves to the next video with navigate(replace) to
        // its player link, which only a video carrying one stream of its own
        // has (core VideoDeepLinks), else to its streams page. Addon episodes
        // carry none, so the details behind the player move to the next
        // episode as it starts: its season, its header and the sources the
        // next-episode request loaded. Back from the player lands on them,
        // and Back again on the list at that episode. The player keeps focus.
        private void ShowNextEpisodeSources(
            StremioMediaCard card,
            AddonVideo nextEpisode,
            IReadOnlyList<AddonStreamResult> streams)
        {
            if (!mediaDetailsOverlayOpen || !ReferenceEquals(selectedMediaCard, card))
                return;

            selectedVideoId = nextEpisode.Id;
            if (selectedMetaDetails is not null &&
                StremioEpisodePicker.ForEpisode(selectedMetaDetails, nextEpisode.Id) is StremioEpisodePickerStart picker)
            {
                if (DetailSeasonCombo.SelectedIndex != picker.SeasonIndex)
                {
                    episodePickerUpdating = true;
                    try
                    {
                        DetailSeasonCombo.SelectedIndex = picker.SeasonIndex;
                        PopulateEpisodesForSeason(picker.Season);
                    }
                    finally
                    {
                        episodePickerUpdating = false;
                    }
                }

                StremioEpisodeCard? episode = DetailEpisodeItems.FirstOrDefault(candidate => string.Equals(
                    candidate.Video.Id,
                    nextEpisode.Id,
                    StringComparison.Ordinal));
                if (episode is not null)
                    ShowEpisodeSources(episode);
            }

            // A source list still loading for the previous episode is dropped.
            detailsRequests.InvalidateStreams();
            loadedStreamItems.Clear();
            foreach (AddonStreamResult stream in streams)
                loadedStreamItems.Add(new StremioStreamCard(stream));
            PopulateStreamProviderFilter();
            ApplyStreamProviderFilter();
        }

        private void EpisodeDetailsBackButton_Click(object sender, RoutedEventArgs e) =>
            TryCloseEpisodeDetails();

        private bool TryCloseEpisodeDetails()
        {
            if (!episodeDetailsOpen)
                return false;

            if (TryCancelOpeningSource())
                return true;

            ShowEpisodePicker(restoreFocus: true);
            return true;
        }

        private void ShowEpisodePicker(bool restoreFocus)
        {
            detailsRequests.InvalidateStreams();
            episodeDetailsOpen = false;
            EpisodeStreamPanel.Visibility = Visibility.Visible;
            EpisodeDetailsHeader.Visibility = Visibility.Collapsed;
            EpisodeDetailsThumbnailImage.Source = null;
            OfficialStreamItems.Clear();
            loadedStreamItems.Clear();
            StreamProviderCombo.Items.Clear();
            StreamsStatusText.Text = Localized(
                "SelectEpisodeForStreams",
                "Select an episode to view sources.");
            SetEpisodePickerVisibility(Visibility.Visible);

            if (!restoreFocus)
                return;

            _ = Dispatcher.RunAsync(
                CoreDispatcherPriority.Low,
                FocusSelectedEpisodeOrSeason);
        }

        // The right panel shows either the episode list or the sources,
        // never both, like the official MetaDetails. The list's background
        // is translucent, so the sources' heading, filter and status left
        // visible under it show through.
        private void SetEpisodePickerVisibility(Visibility visibility)
        {
            EpisodePickerPanel.Visibility = visibility;
            Visibility sources = visibility == Visibility.Visible
                ? Visibility.Collapsed
                : Visibility.Visible;
            StreamFilterHeader.Visibility = sources;
            OfficialStreamsList.Visibility = sources;
            StreamsStatusText.Visibility = sources;
        }

        private void FocusSelectedEpisodeOrSeason()
        {
            EpisodePickerPanel.UpdateLayout();
            StremioEpisodeCard? selectedEpisode = DetailEpisodeItems.FirstOrDefault(
                episode => string.Equals(
                    episode.Video.Id,
                    selectedVideoId,
                    StringComparison.Ordinal));
            if (selectedEpisode is not null)
            {
                DetailEpisodesList.ScrollIntoView(selectedEpisode);
                DetailEpisodesList.UpdateLayout();
                // Under NativeAOT the row container projects as SelectorItem,
                // not ListViewItem (QA 442 trace).
                if (DetailEpisodesList.ContainerFromItem(selectedEpisode) is SelectorItem item)
                {
                    Control? episodeButton = FindVisualDescendant<Button>(item);
                    if (episodeButton is not null && TryFocusControl(episodeButton))
                        return;
                }
            }

            TryFocusControl(DetailSeasonCombo);
        }

        private bool TryFocusFirstStream()
        {
            if (OfficialStreamItems.Count == 0)
                return false;

            Control? streamButton = FirstFocusableItemControl(OfficialStreamsList);
            return streamButton is not null && TryFocusControl(streamButton);
        }

        private void UpdateEpisodePickerActions()
        {
            bool hasSeries = selectedMediaCard is not null &&
                selectedMetaDetails is not null &&
                DetailSeasonCombo.SelectedItem is StremioSeasonOption;
            MarkSeasonWatchedButton.IsEnabled = hasSeries;
            SeriesNotificationsButton.IsEnabled = hasSeries &&
                selectedMediaCard is not null &&
                LibraryItems.Any(item => SameMedia(item, selectedMediaCard));
            if (!hasSeries ||
                selectedMediaCard is null ||
                selectedMetaDetails is null ||
                DetailSeasonCombo.SelectedItem is not StremioSeasonOption season)
            {
                return;
            }

            bool seasonWatched = StremioEpisodePicker.IsSeasonWatched(
                selectedMetaDetails,
                season.Number,
                selectedMediaCard.WatchedField);
            MarkSeasonWatchedIcon.Visibility = seasonWatched ? Visibility.Collapsed : Visibility.Visible;
            MarkSeasonUnwatchedIcon.Visibility = seasonWatched ? Visibility.Visible : Visibility.Collapsed;
            AutomationProperties.SetName(
                MarkSeasonWatchedButton,
                seasonWatched
                    ? Localized("MarkSeasonUnwatched", "Mark season unwatched")
                    : Localized("MarkSeasonWatched", "Mark season watched"));

            bool notificationsEnabled = !selectedMediaCard.NoNotifications;
            SeriesNotificationsButton.Opacity = notificationsEnabled ? 1 : 0.58;
            AutomationProperties.SetName(
                SeriesNotificationsButton,
                notificationsEnabled
                    ? Localized("DisableNotifications", "Disable notifications")
                    : Localized("EnableNotifications", "Enable notifications"));
        }

        private async Task LoadStreamsForVideoAsync(
            StremioMediaCard card,
            string videoId,
            CancellationToken cancellationToken)
        {
            int requestGeneration = detailsRequests.BeginStreams();
            OfficialStreamItems.Clear();
            loadedStreamItems.Clear();
            StreamsStatusText.Text = Localized(
                "StreamsLoadingStatus",
                "loading...");
            IReadOnlyList<AddonStreamResult> streams = await CreateCatalogCoordinator()
                .LoadStreamsAsync(card.Type, videoId, cancellationToken);
            if (!detailsRequests.IsCurrentStreams(requestGeneration, cancellationToken) ||
                !ReferenceEquals(selectedMediaCard, card) ||
                !string.Equals(selectedVideoId, videoId, StringComparison.Ordinal))
            {
                return;
            }

            foreach (AddonStreamResult stream in streams)
                loadedStreamItems.Add(new StremioStreamCard(stream));
            PopulateStreamProviderFilter();
            ApplyStreamProviderFilter();
            if (episodeDetailsOpen && OfficialStreamItems.Count > 0)
            {
                await Dispatcher.RunAsync(
                    CoreDispatcherPriority.Low,
                    () => TryFocusFirstStream());
            }
        }

        private void PopulateStreamProviderFilter()
        {
            string? previousKey =
                (StreamProviderCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString();
            StreamProviderCombo.Items.Clear();
            StreamProviderCombo.Items.Add(new ComboBoxItem
            {
                Content = Localized("All", "All"),
                Tag = StremioStreamProviderFilter.AllProviders,
            });
            foreach (StremioStreamProvider provider in StremioStreamProviderFilter.Providers(
                loadedStreamItems.Select(item => item.Result)))
            {
                StreamProviderCombo.Items.Add(new ComboBoxItem
                {
                    Content = provider.Label,
                    Tag = provider.Key,
                });
            }

            SelectComboTag(
                StreamProviderCombo,
                previousKey ?? StremioStreamProviderFilter.AllProviders);
            if (StreamProviderCombo.SelectedIndex < 0)
                StreamProviderCombo.SelectedIndex = 0;
        }

        private void StreamProviderCombo_SelectionChanged(
            object sender,
            SelectionChangedEventArgs e) => ApplyStreamProviderFilter();

        private void ApplyStreamProviderFilter()
        {
            if (StreamProviderCombo is null)
                return;

            string providerKey = GetComboTag(
                StreamProviderCombo,
                StremioStreamProviderFilter.AllProviders);
            OfficialStreamItems.Clear();
            foreach (StremioStreamCard stream in loadedStreamItems)
            {
                if (StremioStreamProviderFilter.Shows(stream.Result, providerKey))
                    OfficialStreamItems.Add(stream);
            }

            StremioStreamListStatus status = StremioStreamProviderFilter.Status(
                loadedStreamItems.Count,
                providerKey);
            StreamsStatusText.Text = status switch
            {
                StremioStreamListStatus.NoStreams => Localized(
                    "StreamsNoneInstallAddonStatus",
                    "No streams found. Install an addon that provides this title."),
                StremioStreamListStatus.AllStreams => string.Format(
                    CultureInfo.CurrentCulture,
                    Localized("StreamsAvailableFormat", "{0} streams available"),
                    loadedStreamItems.Count),
                _ => string.Format(
                    CultureInfo.CurrentCulture,
                    Localized("StreamsFilteredFormat", "{0} of {1} streams"),
                    OfficialStreamItems.Count,
                    loadedStreamItems.Count),
            };
        }

        private void PopulateMediaDetails(
            AddonMetaPreview preview,
            AddonMetaDetails? details)
        {
            TrailerButtonLabel.Text = Localized("TrailerButton/Content", "▶  Trailer")
                .Replace("▶", string.Empty, StringComparison.Ordinal)
                .Trim();
            AutomationProperties.SetName(TrailerButton, TrailerButtonLabel.Text);
            MediaDetailsBackgroundBrush.ImageSource = null;
            MediaDetailsLogoImage.Source = null;
            MediaDetailsLogoImage.Visibility = preview.LogoUri is null
                ? Visibility.Collapsed
                : Visibility.Visible;
            MediaDetailsTitleText.Text = preview.Name;
            MediaDetailsTitleText.Visibility = preview.LogoUri is null
                ? Visibility.Visible
                : Visibility.Collapsed;
            MediaDetailsRuntimeText.Text = preview.Runtime;
            MediaDetailsReleaseText.Text = preview.ReleaseInfo;
            MediaDetailsRatingText.Text = preview.Rating?.ToString("0.0", CultureInfo.InvariantCulture) ?? "";
            MediaDetailsGenresText.Text = string.Join("  •  ", preview.Genres);
            MediaDetailsDescriptionText.Text = preview.Description;
            MediaDetailsCastText.Text = details is { Cast.Count: > 0 }
                ? "Cast  " + string.Join(", ", details.Cast.Take(8))
                : "";
            MediaDetailsDirectorsText.Text = details is { Directors.Count: > 0 }
                ? "Director  " + string.Join(", ", details.Directors.Take(4))
                : "";
            ReplaceTextItems(MediaDetailsGenreItems, preview.Genres.Take(8));
            ReplaceTextItems(MediaDetailsCastItems, details?.Cast.Take(8));
            ReplaceTextItems(MediaDetailsDirectorItems, details?.Directors.Take(4));
            // stremio-web's MetaPreview renders a links group only when it has links; an empty
            // heading also pushed the summary below the visible panel on TV.
            MediaDetailsGenresSection.Visibility = MediaDetailsGenreItems.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            MediaDetailsCastSection.Visibility = MediaDetailsCastItems.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            MediaDetailsDirectorsSection.Visibility = MediaDetailsDirectorItems.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            MediaDetailsSummaryHeading.Visibility = MediaDetailsDescriptionText.Visibility =
                string.IsNullOrWhiteSpace(preview.Description) ? Visibility.Collapsed : Visibility.Visible;
        }

        private void MediaDetailsBody_SizeChanged(object sender, SizeChangedEventArgs e) => FitMediaDetailsSummary();

        // TV: the details body holds nothing focusable, so it never scrolls and a long summary was
        // cut through its last visible line. It ends with an ellipsis on the last line that fits.
        // The summary's own height does not move its top, so setting MaxLines settles at once.
        // With fewer than two lines of room (Genres, Cast and Directors filled the column, QA 567
        // showed no summary at all), Directors and then Cast give theirs: stremio-web's compact
        // MetaPreview puts the description before every links group. A collapsed group resizes
        // MediaDetailsInfoPanel, whose SizeChanged fits again; PopulateMediaDetails restores it.
        private void FitMediaDetailsSummary()
        {
            if (shellLayout?.IsTelevision != true ||
                MediaDetailsDescriptionText.Visibility != Visibility.Visible ||
                MediaDetailsDescriptionText.LineHeight <= 0 ||
                MediaDetailsBodyScrollViewer.ViewportHeight <= 0)
                return;
            double top = MediaDetailsInfoPanel.Margin.Top + MediaDetailsDescriptionText
                .TransformToVisual(MediaDetailsInfoPanel)
                .TransformPoint(new Windows.Foundation.Point(0, 0)).Y;
            int lines = (int)Math.Floor(
                (MediaDetailsBodyScrollViewer.ViewportHeight - top) / MediaDetailsDescriptionText.LineHeight);
            if (lines < 2)
            {
                foreach (StackPanel group in new[] { MediaDetailsDirectorsSection, MediaDetailsCastSection })
                {
                    if (group.Visibility == Visibility.Visible)
                    {
                        group.Visibility = Visibility.Collapsed;
                        return;
                    }
                }
            }
            lines = Math.Max(1, lines);
            if (MediaDetailsDescriptionText.MaxLines != lines)
                MediaDetailsDescriptionText.MaxLines = lines;
        }

        private async Task LoadMediaDetailsImagesAsync(
            AddonMetaPreview preview,
            CancellationToken cancellationToken)
        {
            try
            {
                Uri? backgroundUri = preview.BackgroundUri ?? preview.PosterUri;
                ImageSource? background = await TryLoadRemoteImageAsync(
                    backgroundUri,
                    1320,
                    "Media details image load failed",
                    cancellationToken);
                ImageSource? logo = await TryLoadRemoteImageAsync(
                    preview.LogoUri,
                    520,
                    "Media details image load failed",
                    cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                if (selectedMediaCard?.Id != preview.Id)
                    return;

                MediaDetailsBackgroundBrush.ImageSource = background;
                MediaDetailsLogoImage.Source = logo;
                MediaDetailsLogoImage.Visibility = logo is null
                    ? Visibility.Collapsed
                    : Visibility.Visible;
                MediaDetailsTitleText.Visibility = logo is null
                    ? Visibility.Visible
                    : Visibility.Collapsed;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
            }
            catch (Exception exception)
            {
                await AppendRuntimeDiagnosticAsync("Media details image load failed", exception);
            }
        }

        // One failed image must not take the other with it: null shows the text fallback.
        private async Task<ImageSource?> TryLoadRemoteImageAsync(
            Uri? imageUri,
            int decodePixelWidth,
            string failureContext,
            CancellationToken cancellationToken)
        {
            if (imageUri is null)
                return null;
            try
            {
                return await remoteImagePipeline.LoadRemoteImageSourceAsync(
                    imageUri,
                    decodePixelWidth: decodePixelWidth,
                    cancellationToken: cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                await AppendRuntimeDiagnosticAsync(failureContext, exception);
                return null;
            }
        }

        private static void ReplaceTextItems(
            ObservableCollection<string> target,
            IEnumerable<string>? values)
        {
            target.Clear();
            if (values is null)
                return;

            foreach (string value in values.Where(value => !string.IsNullOrWhiteSpace(value)))
                target.Add(value);
        }

        private void CloseMediaDetailsButton_Click(object sender, RoutedEventArgs e)
        {
            if (TryCloseEpisodeDetails())
                return;

            CloseMediaDetailsOverlay(restoreFocus: true);
        }

        private void CloseMediaDetailsOverlay(bool restoreFocus)
        {
            string? focusRestoreKey = PopShellOverlay(
                ShellNavigationDestination.DetailsOverlay);
            detailsRequests.Close();
            detailsRequests.InvalidateStreams();
            mediaDetailsOverlayOpen = false;
            episodeDetailsOpen = false;
            MediaDetailsOverlay.Visibility = Visibility.Collapsed;
            OfficialStreamItems.Clear();
            loadedStreamItems.Clear();
            StreamProviderCombo.Items.Clear();
            DetailSeasonItems.Clear();
            DetailEpisodeItems.Clear();
            SetEpisodePickerVisibility(Visibility.Collapsed);
            EpisodeStreamPanel.Visibility = Visibility.Visible;
            EpisodeDetailsHeader.Visibility = Visibility.Collapsed;
            EpisodeDetailsThumbnailImage.Source = null;
            selectedMediaCard = null;
            selectedMetaDetails = null;
            selectedVideoId = null;
            detailsSourcesVideoId = null;
            if (!restoreFocus)
                return;
            RestoreShellFocus(focusRestoreKey);
        }

        private async void TrailerButton_Click(object sender, RoutedEventArgs e)
        {
            AddonTrailer? trailer = selectedMetaDetails?.Trailers.FirstOrDefault();
            if (trailer is null)
            {
                StreamsStatusText.Text = Localized(
                    "NoStreamsStatus",
                    "No streams were found");
                return;
            }

            bool launched = await TryLaunchExternalUriAsync(
                trailer.WatchUri,
                "Trailer URI launch failed");
            if (!launched)
                StreamsStatusText.Text = Localized(
                    "ExternalLinkFailedStatus",
                    "Failed opening external link");
        }
    }
}
