using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Stremio.Account;
using Stremio.Addons;
using Stremio.Library;
using Stremio.Playback;
using Stremio.Presentation;
using Stremio.State;
using Stremio.Torrents;
using Windows.ApplicationModel.DataTransfer;
using Windows.UI.Core;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;

namespace Stremio
{
    public sealed partial class MainPage
    {
        private DispatcherTimer? shellPlaybackProgressTimer;
        private StremioMediaCard? playingMediaCard;
        private AddonMetaDetails? playingMetaDetails;
        private string? playingVideoId;
        private string? playingAddonId;
        // The playing addon installation's transport URL: autoplay stays on it.
        private string? playingStreamProviderKey;
        private string? playingBingeGroup;
        private int lastPersistedPlaybackPercent = -1;
        // The playing video played to its end: its saved end is final, and
        // the timeline's end position must not be captured over it.
        private bool playingVideoEnded;
        // The next episode's transition, from its stream lookup until its
        // source opened. A close, a suspend or another play retires it.
        private readonly PendingPlayerStart nextEpisodeStart = new();
        private bool nextVideoPopupDismissed;
        private bool nextVideoPopupOpen;
        private ContentDialog? nextVideoContentDialog;
        private StremioStreamsBucket streamsBucket = new();
        // The bucket entry of the stream playing; the player's state is saved on it.
        private (string MetaId, string VideoId)? playingStreamKey;

        public ObservableCollection<StremioMediaCard> ContinueWatchingItems { get; } = new();

        private async Task PlayClipboardLinkAsync()
        {
            try
            {
                DataPackageView content = Clipboard.GetContent();
                if (content.Contains(StandardDataFormats.Text))
                {
                    string value = (await content.GetTextAsync()).Trim();
                    if (await TryHandlePlayUrlAsync(value))
                        return;
                }
            }
            catch (Exception exception)
            {
                await AppendRuntimeDiagnosticAsync(
                    "Profile clipboard playback failed",
                    exception);
            }

            // An Xbox user has no way to copy a link, so the clipboard holds none
            // (QA 567 showed only this error). Take the link in the search box,
            // which plays a pasted link (StremioSearchInput.IsDirectRoute).
            if (shellLayout?.IsTelevision == true)
            {
                // Addons hides the search box and media details covers it; Board shows it.
                if (SearchContainer.Visibility != Visibility.Visible ||
                    MediaDetailsOverlay.Visibility == Visibility.Visible)
                    NavigateToShellView(ShellView.Home);
                _ = Dispatcher.RunAsync(CoreDispatcherPriority.Low, () => TryFocusControl(SearchTextBox));
                return;
            }

            NavigateToShellView(ShellView.Home);
            HomeCatalogStatusText.Text = Localized(
                "ClipboardInvalidPlayUrl",
                "Clipboard does not contain a valid URL or magnet link.");
            HomeCatalogStatusPanel.Visibility = Visibility.Visible;
        }

        private async Task<bool> TryHandlePlayUrlAsync(string input)
        {
            if (Uri.TryCreate(input, UriKind.Absolute, out Uri? deepLink) &&
                StremioProtocolScheme.IsSupported(
                    deepLink.Scheme,
                    StremioProtocolChannel.AllowsQaProtocol))
            {
                await HandleProtocolUriAsync(deepLink);
                return true;
            }

            bool isDevelopmentFixture = false;
            Uri? developmentFixtureUri = null;
#if STREMIO_QA_CHANNEL
            isDevelopmentFixture =
                StremioDevelopmentPlaybackFixture.TryResolve(
                    input,
                    DesktopDevelopmentMode.IsEnabled,
                    out developmentFixtureUri);
#endif
            StremioPlayUrl? playUrl = isDevelopmentFixture
                ? new StremioPlayUrl(
                    StremioPlayUrlKind.DirectHttp,
                    developmentFixtureUri!)
                : null;
            if (!isDevelopmentFixture &&
                !StremioPlayUrlParser.TryParse(input, out playUrl))
            {
                return false;
            }
            if (playUrl is null)
            {
                return false;
            }

            searchUsesHomeRows = false;
            // Hide a previous failure's Retry before NavigateToShellView picks
            // the Search default focus, which prefers a visible Retry.
            if (!searchCatalogService.RetryActive)
                SearchRetryButton.Visibility = Visibility.Collapsed;
            NavigateToShellView(ShellView.Search);
            SearchResultItems.Clear();
            int stopGeneration = playerStopGeneration;
            CancellationToken token = BeginSearchRequest().CancellationToken;
            CancellationToken playbackToken = token;
            try
            {
                await BeginStandalonePlaybackAsync();
                // A suspend during the cleanup retired this play; it must
                // not open the player in the background (ShutdownCoreAsync).
                if (stopGeneration != playerStopGeneration)
                    return true;
                if (playUrl.Kind == StremioPlayUrlKind.DirectHttp)
                {
                    playbackToken = ReplacePlaybackCancellation(token);
                    string directTitle = isDevelopmentFixture
                        ? "QA media fixture"
                        : Localized(
                            "DirectHttpStreamTitle",
                            "Direct HTTP stream");
                    string directLoading = isDevelopmentFixture
                        ? "Loading packaged QA media..."
                        : Localized(
                            "DirectHttpStreamLoading",
                            "Loading HTTP stream...");
                    string directPlaying = isDevelopmentFixture
                        ? "Playing packaged QA media."
                        : Localized(
                            "DirectHttpStreamPlaying",
                            "Playing direct HTTP stream.");
                    SearchResultsTitle.Text = directTitle;
                    SearchResultsStatusText.Text = directLoading;
                    // A text search with results collapses the status; this
                    // page's later Playing/Playback stopped lines need it.
                    SearchResultsStatusText.Visibility = Visibility.Visible;
                    PlayerElement.Width = double.NaN;
                    PlayerElement.Height = double.NaN;
                    PlayerElement.HorizontalAlignment = HorizontalAlignment.Stretch;
                    PlayerElement.VerticalAlignment = VerticalAlignment.Stretch;
                    PlayerElement.Opacity = 1;
                    TransitionPlaybackState(
                        PrototypePhase.Buffering,
                        directLoading);
                    ShowPlayerSurface();
                    IReadOnlyList<(Uri Url, string Language)> subtitles = [];
#if STREMIO_QA_CHANNEL
                    if (isDevelopmentFixture)
                    {
                        subtitles =
                            [(StremioDevelopmentPlaybackFixture.CreateSubtitleUri(), "en")];
                    }
#endif
                    await playbackService.PlayUriAsync(
                        playUrl.Uri,
                        subtitles,
                        playbackToken,
                        isLoopingEnabled: isDevelopmentFixture);
                    playbackService.UpdateDisplayMetadata(
                        directTitle,
                        isDevelopmentFixture ? "Packaged media" : playUrl.Uri.Host);
                    TransitionPlaybackState(
                        PrototypePhase.Playing,
                        directPlaying);
                    SearchResultsStatusText.Text = directPlaying;
                    SearchRetryButton.Visibility = Visibility.Collapsed;
                    return true;
                }

                SearchResultsTitle.Text = Localized("MagnetLinkTitle", "Magnet link");
                SearchResultsStatusText.Text = Localized(
                    "MagnetMetadataLoading",
                    "Loading torrent metadata...");
                SearchResultsStatusText.Visibility = Visibility.Visible;
                if (torrentSession is null)
                    await InitializePrototypeAsync();
                if (stopGeneration != playerStopGeneration)
                {
                    SearchResultsStatusText.Text = Localized(
                        "PlaybackStopped",
                        "Playback stopped.");
                    return true;
                }
                if (torrentSession is null)
                {
                    throw new InvalidOperationException(
                        "The native torrent engine is not available on this device.");
                }

                string magnet = playUrl.Uri.OriginalString;
                await ResolveMetadataAndMaybePlayAsync(
                    magnet,
                    new TorrentPlaybackContext(
                        Localized("MagnetLinkTitle", "Magnet link")),
                    token);
                token.ThrowIfCancellationRequested();
                SearchResultsStatusText.Text = GetPublicTorrentStatus();
                if (playbackService.HasActivePlayback)
                    SearchRetryButton.Visibility = Visibility.Collapsed;
                return true;
            }
            catch (OperationCanceledException) when (
                token.IsCancellationRequested || playbackToken.IsCancellationRequested)
            {
                return true;
            }
            catch (Exception exception) when (stopGeneration != playerStopGeneration)
            {
                // The user closed the player while the startup was failing;
                // ClosePlayerSurfaceAsync owns the UI and the cleanup.
                await AppendRuntimeDiagnosticAsync("Pasted playback failed after stop", exception);
                return true;
            }
            catch (Exception exception)
            {
                SearchResultsStatusText.Text = Localized(
                    "PlaybackCouldNotStart",
                    "Playback error, please try again");
                SearchResultsStatusText.Visibility = Visibility.Visible;
                // Retry replays the link still in the search box. Show it before
                // restoring focus so the Search default focus lands on it rather
                // than on the empty results grid or the on-screen keyboard.
                SearchRetryButton.Visibility = Visibility.Visible;
                SearchRetryButton.IsEnabled = true;
                HidePlayerSurfaceAndRestoreFocus();
                Exception? cleanupError = await CleanupPlaybackAndStreamingAsync();
                ClearContentPlaybackContext();
                State.SetError(
                    PrototypeErrorCode.PlaybackFailure,
                    SearchResultsStatusText.Text);
                if (cleanupError is not null)
                {
                    await AppendRuntimeDiagnosticAsync(
                        "Pasted playback cleanup failed",
                        cleanupError);
                }
                await AppendRuntimeDiagnosticAsync("Pasted playback link failed", exception);
                return true;
            }
        }

        private async Task BeginStandalonePlaybackAsync()
        {
            Exception? cleanupError = await CleanupPlaybackAndStreamingAsync();
            if (cleanupError is not null)
                throw cleanupError;
            ClearContentPlaybackContext();
        }

        private void ClearContentPlaybackContext()
        {
            UnloadPlayingCard();
            playingVideoEnded = false;
            playingMediaCard = null;
            playingMetaDetails = null;
            playingVideoId = null;
            playingAddonId = null;
            playingStreamProviderKey = null;
            playingBingeGroup = null;
            playingStreamKey = null;
            nextEpisodeStart.Retire();
            nextVideoPopupDismissed = false;
            nextVideoPopupOpen = false;
            nextVideoContentDialog?.Hide();
            nextVideoContentDialog = null;
            lastPersistedPlaybackPercent = -1;
        }

        private string GetPublicTorrentStatus()
        {
            return StremioTorrentStatus.PublicStatus(State.ErrorCode, State.Phase) switch
            {
                StremioTorrentPublicStatus.Failed => PlaybackFailureMessagePolicy.PreferPublicStatus(
                    State.StatusMessage,
                    Localized(
                        "TorrentPlaybackDidNotStart",
                        "Torrent playback did not start. Check peer availability and try again.")),
                StremioTorrentPublicStatus.Streaming => Localized(
                    "TorrentPlaybackStarted",
                    "Video is streaming before the torrent download completes."),
                StremioTorrentPublicStatus.Stopped => Localized(
                    "PlaybackStopped",
                    "Playback stopped."),
                _ => Localized(
                    "MagnetMetadataLoading",
                    "Loading torrent metadata..."),
            };
        }

        private async void OfficialStream_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button { DataContext: StremioStreamCard card } ||
                selectedMediaCard is null)
            {
                return;
            }

            CancellationToken token = detailsRequests.Token;
            await PlayOfficialStreamAsync(
                card,
                selectedMediaCard,
                selectedVideoId ?? selectedMediaCard.Id,
                token);
        }

        private readonly PendingPlayerStart sourceSelection = new();
        private Task? sourceSelectionTask;
        private bool sourceTorrentOpening;
        private bool sourceFirstProgress;
        private readonly PlaybackProgressTracker sourceProgressTracker = new();

        private async Task PlayOfficialStreamAsync(
            StremioStreamCard card,
            StremioMediaCard mediaCard,
            string videoId,
            CancellationToken token)
        {
            if (playerCloseActive || sourceSelectionTask is { IsCompleted: false })
                return;
            using PendingPlayerStart.Lease opening = sourceSelection.Begin(token);
            sourceTorrentOpening = card.Result.Stream.IsTorrent;
            sourceFirstProgress = false;
            sourceProgressTracker.Reset();
            try
            {
                sourceSelectionTask = OpenSourceAndObserveProgressAsync(card, mediaCard, videoId, opening.Token);
                await sourceSelectionTask;
            }
            finally
            {
                // A suspend let this source go (ShutdownCoreAsync); a source
                // opened since then owns these.
                if (opening.IsCurrent)
                {
                    sourceSelectionTask = null;
                    sourceTorrentOpening = false;
                    PlayerTorrentStageText.Visibility = Visibility.Collapsed;
                }
            }
        }

        private async Task OpenSourceAndObserveProgressAsync(StremioStreamCard card,
            StremioMediaCard mediaCard, string videoId, CancellationToken token)
        {
            try
            {
                await PlayOfficialStreamCoreAsync(card, mediaCard, videoId, token);
                // Native MediaOpened does not mean the initial resume data is ready.
                while (card.Result.Stream.IsTorrent && playbackService.HasActivePlayback &&
                    !sourceFirstProgress && State.Phase != PrototypePhase.Faulted)
                    await Task.Delay(250, token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        }

        private void UpdateTorrentWaitingStage(TorrentRuntimeSnapshot snapshot)
        {
            bool starting = sourceTorrentOpening && !sourceFirstProgress;
            bool waiting = State.Phase != PrototypePhase.Stopping &&
                State.Phase != PrototypePhase.Faulted &&
                (starting || (torrentSession?.IsStreaming == true &&
                    playbackService.HasActivePlayback && (playbackService.IsBuffering || playbackService.IsSeeking)));
            PlayerTorrentStageText.Visibility = waiting
                ? Visibility.Visible : Visibility.Collapsed;
            if (!waiting)
                return;

            StremioTorrentWaitingStage stage = StremioTorrentStatus.WaitingStage(
                torrentSession?.HasMetadata == true,
                playbackService.IsInitialResumePending,
                playbackService.PlaybackTimeline.Duration,
                playbackService.IsSeeking,
                snapshot.ConnectedPeers);
            string message = stage switch
            {
                StremioTorrentWaitingStage.Metadata => Localized("TorrentStageMetadata", "Finding video information…"),
                StremioTorrentWaitingStage.Resume => Localized("TorrentStageResume", "Returning to your saved position…"),
                StremioTorrentWaitingStage.Seek => Localized("TorrentStageSeek", "Loading the selected position…"),
                StremioTorrentWaitingStage.Connecting => Localized("TorrentStageConnecting", "Connecting to sources…"),
                _ => Localized("TorrentStageVideoData", "Waiting for video data…"),
            };

            // Download totals and the native read cursor do not measure playable
            // progress. Keep this a stage label, with no invented percentage/ETA.
            PlayerTorrentStageText.Text = message;
            if (starting && mediaDetailsOverlayOpen)
                StreamsStatusText.Text = message;
        }

        private async Task PlayOfficialStreamCoreAsync(
            StremioStreamCard card,
            StremioMediaCard mediaCard,
            string videoId,
            CancellationToken token)
        {
            AddonStream stream = card.Result.Stream;
            CancellationToken playbackToken = token;
            int stopGeneration = playerStopGeneration;
            ReportShellHttpStage(
                $"Playback source selected: provider={card.ProviderName} " +
                $"mode={(stream.IsTorrent ? "torrent" : stream.Url is not null ? "direct" : "external")} " +
                $"video={videoId}");
            // Core records the stream when the player loads it, before it
            // plays or fails; the card menu's Play replays it. It starts
            // with the tracks and delay chosen for this stream or release.
            StremioStreamItemState? streamState = RecordLastStream(card.Result, mediaCard, videoId);
            if (mediaDetailsOverlayOpen && ReferenceEquals(selectedMediaCard, mediaCard))
            {
                StreamsStatusText.Text = stream.IsTorrent
                    ? Localized("MagnetMetadataLoading", "Loading torrent metadata...")
                    : Localized("DirectHttpStreamLoading", "Loading HTTP stream...");
            }
            try
            {
                if (stream.Url is not null && !stream.IsTorrent)
                {
                    IReadOnlyDictionary<string, string>? subtitleExtras =
                        AddonSubtitlePlayback.CreateRequestExtras(stream);
                    IReadOnlyList<AddonSubtitleResult> subtitleResults =
                        await CreateCatalogCoordinator().LoadSubtitlesAsync(
                            mediaCard.Type,
                            videoId,
                            subtitleExtras,
                            token);
                    // A close or a suspend during the request retired this
                    // source; an addon that answers anyway must not open the
                    // player (RetirePlayerStarts).
                    token.ThrowIfCancellationRequested();
                    IReadOnlyList<PlaybackSubtitleSource> subtitles =
                        AddonSubtitlePlayback.MergeForPlayback(
                            stream,
                            subtitleResults,
                            userSettings.GetSubtitleLanguageRank);
                    PlayerElement.Width = double.NaN;
                    PlayerElement.Height = double.NaN;
                    PlayerElement.HorizontalAlignment = HorizontalAlignment.Stretch;
                    PlayerElement.VerticalAlignment = VerticalAlignment.Stretch;
                    PlayerElement.Opacity = 1;
                    TransitionPlaybackState(
                        PrototypePhase.Buffering,
                        Localized("DirectHttpStreamLoading", "Loading HTTP stream..."));
                    ShowPlayerSurface();
                    playbackToken = ReplacePlaybackCancellation(token);
                    await playbackService.PlayUriAsync(
                        stream.Url,
                        subtitles,
                        playbackToken,
                        streamState: streamState);
                    token.ThrowIfCancellationRequested();
                    playbackService.UpdateDisplayMetadata(
                        mediaCard.Name,
                        videoId);
                    TransitionPlaybackState(
                        PrototypePhase.Playing,
                        Localized("DirectHttpStreamPlaying", "Playing direct HTTP stream."));
                }
                else if (stream.IsTorrent)
                {
                    if (torrentSession is null)
                        await InitializePrototypeAsync();
                    token.ThrowIfCancellationRequested();
                    if (torrentSession is null)
                        throw new InvalidOperationException("The native torrent engine is not available on this device.");
                    Uri magnetUri = AddonStreamLinkBuilder.GetMagnetUri(stream) ??
                        throw new InvalidOperationException(
                            "The addon returned an invalid torrent magnet.");
                    string magnet = magnetUri.OriginalString;
                    var playbackContext = new TorrentPlaybackContext(
                        mediaCard.Name,
                        mediaCard.Type,
                        videoId,
                        stream,
                        StremioPlaybackProgress.ResumePosition(mediaCard, videoId),
                        streamState);
                    if (mediaDetailsOverlayOpen && ReferenceEquals(selectedMediaCard, mediaCard))
                    {
                        StreamsStatusText.Text = Localized(
                            "MagnetMetadataLoading",
                            "Loading torrent metadata...");
                    }
                    await ResolveMetadataAndMaybePlayAsync(magnet, playbackContext, token);
                    token.ThrowIfCancellationRequested();
                    if (!playbackService.HasActivePlayback)
                    {
                        throw new InvalidOperationException(
                            Localized(
                                "TorrentPlaybackDidNotStart",
                                "Torrent playback did not start. Check peer availability and try again."));
                    }
                }
                else
                {
                    throw new InvalidOperationException("This addon returned an unsupported stream type.");
                }

                string currentVideoId = videoId;
                if (!stream.IsTorrent &&
                    StremioPlaybackProgress.ResumePosition(mediaCard, currentVideoId) is TimeSpan resumePosition)
                {
                    playbackService.TrySeek(resumePosition);
                }
                playingMediaCard = mediaCard;
                StremioPlaybackProgress.Start(
                    mediaCard,
                    LibraryItems.FirstOrDefault(item => SameMedia(item, mediaCard)),
                    currentVideoId,
                    DateTimeOffset.UtcNow);
                playingMetaDetails = selectedMetaDetails ?? playingMetaDetails;
                playingVideoId = currentVideoId;
                playingAddonId = card.Result.Addon.Manifest.Id;
                playingStreamProviderKey = card.Result.Addon.StreamProviderKey;
                playingBingeGroup = stream.BingeGroup;
                playingVideoEnded = false;
                nextVideoPopupDismissed = false;
                nextVideoPopupOpen = false;
                nextVideoContentDialog?.Hide();
                nextVideoContentDialog = null;
                lastPersistedPlaybackPercent = -1;
                UpdateContinueWatching(mediaCard);
                PersistContinueWatching();
                KeepPlayedRecord(mediaCard);
                if (mediaDetailsOverlayOpen && ReferenceEquals(selectedMediaCard, mediaCard))
                {
                    StreamsStatusText.Text = stream.IsTorrent
                        ? Localized(
                            "TorrentPlaybackStarted",
                            "Video is streaming before the torrent download completes.")
                        : Localized(
                            "DirectHttpStreamPlaying",
                            "Playing direct HTTP stream.");
                }
            }
            catch (OperationCanceledException) when (
                token.IsCancellationRequested || playbackToken.IsCancellationRequested)
            {
            }
            catch (Exception exception) when (stopGeneration != playerStopGeneration)
            {
                // Closed by the user while failing; the close owns the UI.
                await AppendRuntimeDiagnosticAsync(
                    "Official stream playback failed after stop",
                    exception);
            }
            catch (Exception exception)
            {
                HidePlayerSurfaceAndRestoreFocus();
                if (mediaDetailsOverlayOpen && ReferenceEquals(selectedMediaCard, mediaCard))
                {
                    StreamsStatusText.Text = stream.IsTorrent
                        ? PlaybackFailureMessagePolicy.PreferPublicStatus(
                            State.ErrorCode == PrototypeErrorCode.None
                                ? null
                                : State.StatusMessage,
                            Localized(
                                "TorrentPlaybackDidNotStart",
                                "Torrent playback did not start. Check peer availability and try again."))
                        : stream.Url is null
                            ? Localized(
                                "NoPlayableStreams",
                                "No playable streams were found.")
                            : Localized(
                                "PlaybackCouldNotStart",
                                "Playback error, please try again");
                }
                await AppendRuntimeDiagnosticAsync(
                    "Official stream playback failed",
                    exception);
            }
        }

        private async void PlaybackService_PlaybackEnded(object? sender, EventArgs e)
        {
            try
            {
                await HandlePlaybackEndedAsync();
            }
            catch (Exception exception)
            {
                await AppendRuntimeDiagnosticAsync(
                    "Playback completion handler failed",
                    exception);
                StreamsStatusText.Text = Localized(
                    "PlaybackCompletionFailed",
                    "Playback completion could not be saved. Try again.");
            }
        }

        private async Task HandlePlaybackEndedAsync()
        {
            if (nextEpisodeStart.IsPending)
                return;

            // A link played without a title has nothing to save and no next
            // video.
            if (playingMediaCard is null)
            {
                await CloseEndedPlayerAsync();
                return;
            }

            StremioMediaCard mediaCard = playingMediaCard;
            string completedVideoId = playingVideoId ?? mediaCard.Id;
            AddonMetaDetails? details = playingMetaDetails;
            playingVideoEnded = true;
            bool episodeWatched = StremioPlaybackProgress.Complete(
                mediaCard,
                details,
                completedVideoId,
                playbackService.PlaybackTimeline.Duration ?? TimeSpan.Zero,
                DateTimeOffset.UtcNow);
            if (episodeWatched &&
                mediaDetailsOverlayOpen && ReferenceEquals(selectedMediaCard, mediaCard) &&
                DetailSeasonCombo.SelectedItem is StremioSeasonOption selectedSeason)
            {
                PopulateEpisodesForSeason(selectedSeason.Number);
            }
            UpdateContinueWatching(mediaCard);
            PersistContinueWatching();
            KeepPlayedRecord(mediaCard);
            StremioMediaCard? completedLibraryCard = LibraryItems.FirstOrDefault(
                item => SameMedia(item, mediaCard));
            if (completedLibraryCard is not null)
            {
                StremioAccountLibrary.CopyAccountState(mediaCard, completedLibraryCard);
                PersistLibrary();
            }
            _ = TryPushLibraryItemAsync(StremioAccountLibrary.ToAccountLibraryItem(
                mediaCard,
                removed: completedLibraryCard is null,
                temporary: completedLibraryCard is null));

            // With a next video Complete kept the title in Continue Watching
            // at the ended video (core NextVideo), whether the player now
            // moves on or goes back; the Unload that follows keeps that 1 ms.
            nextVideoContentDialog?.Hide();
            if (!StremioPlaybackEnd.MovesToNextVideo(
                    details,
                    completedVideoId,
                    userSettings.AutoPlayNextEpisode,
                    DateTimeOffset.UtcNow))
            {
                await CloseEndedPlayerAsync();
                return;
            }

            if (shellCancellation is null)
                return;

            await TryStartNextEpisodeAsync(
                mediaCard,
                details,
                completedVideoId,
                shellCancellation.Token);
        }

        // Official Player onEnded calls goBack() with nothing to play next:
        // the player closes as Back closes it, on the sources or the page it
        // was opened from, once the end is saved.
        private Task CloseEndedPlayerAsync() =>
            shellCancellation is null || PlayerSurface.Visibility != Visibility.Visible
                ? Task.CompletedTask
                : ClosePlayerSurfaceAsync();

        private async Task<bool> TryStartNextEpisodeAsync(
            StremioMediaCard mediaCard,
            AddonMetaDetails details,
            string completedVideoId,
            CancellationToken token)
        {
            if (nextEpisodeStart.IsPending)
                return false;

            AddonVideo? nextEpisode = EpisodeSelection.GetNextEpisode(
                details,
                completedVideoId,
                DateTimeOffset.UtcNow);
            if (nextEpisode is null)
                return false;

            using PendingPlayerStart.Lease transition = nextEpisodeStart.Begin(token);
            try
            {
                IReadOnlyList<AddonStreamResult> streams = await CreateCatalogCoordinator()
                    .LoadStreamsAsync(mediaCard.Type, nextEpisode.Id, transition.Token);
                // Back or a suspend during the request retired the
                // transition, even if the addon ignored the token, or a
                // source is still opening (PlayOfficialStreamAsync would not
                // start the episode); the details must not move under the
                // user, nor the player open in the background.
                if (!transition.IsCurrent ||
                    sourceSelectionTask is { IsCompleted: false })
                {
                    return false;
                }
                AddonStreamResult? nextStream = StremioAutoPlayStreamSelector.Select(
                    streams,
                    playingStreamProviderKey,
                    playingBingeGroup);
                if (nextStream is null)
                {
                    // Official moves to the next video's streams page when
                    // the video has no player link of its own. The Xbox
                    // plays the binge match in its place; with none, the
                    // player closes on the next episode's sources. Back's
                    // close focuses the list, then the first source.
                    ShowNextEpisodeSources(mediaCard, nextEpisode, streams);
                    Task closing = ClosePlayerSurfaceAsync();
                    _ = Dispatcher.RunAsync(
                        CoreDispatcherPriority.Low,
                        () => TryFocusFirstStream());
                    await closing;
                    return false;
                }

                ShowNextEpisodeSources(mediaCard, nextEpisode, streams);
                // A video still playing gives up its place, so the next
                // episode starts at 1 %. An ended one already resumes at
                // 1 ms (core NextVideo), which a close before the next
                // episode starts must keep, as official does.
                if (!playingVideoEnded)
                {
                    mediaCard.Progress = 0;
                    mediaCard.ResumePosition = TimeSpan.Zero;
                }
                await PlayOfficialStreamAsync(
                    new StremioStreamCard(nextStream),
                    mediaCard,
                    nextEpisode.Id,
                    transition.Token);
                return true;
            }
            catch (OperationCanceledException) when (transition.Token.IsCancellationRequested)
            {
                return false;
            }
            catch (Exception exception)
            {
                // A retired transition leaves the details to what retired it.
                if (transition.IsCurrent && mediaDetailsOverlayOpen)
                    StreamsStatusText.Text = Localized(
                        "PlaybackCouldNotStart",
                        "Playback error, please try again");
                System.Diagnostics.Debug.WriteLine(exception);
                return false;
            }
        }

        private async Task ShowNextVideoPopupAsync(
            StremioMediaCard mediaCard,
            AddonMetaDetails details,
            string currentVideoId,
            AddonVideo nextEpisode)
        {
            var dialog = new ContentDialog
            {
                Title = Localized("NextVideoPopupTitle", "Coming up next"),
                Content = string.IsNullOrWhiteSpace(nextEpisode.Title)
                    ? Localized("NextVideoPopupDescription", "The next episode is ready.")
                    : nextEpisode.Title,
                PrimaryButtonText = Localized("WatchNextVideo", "Watch now"),
                CloseButtonText = Localized("DismissNextVideo", "Dismiss"),
                DefaultButton = ContentDialogButton.Primary,
                FlowDirection = App.InterfaceFlowDirection,
            };
            nextVideoContentDialog = dialog;
            try
            {
                ContentDialogResult result = await dialog.ShowAsync();
                if (result == ContentDialogResult.Primary &&
                    shellCancellation is { IsCancellationRequested: false })
                {
                    await TryStartNextEpisodeAsync(
                        mediaCard,
                        details,
                        currentVideoId,
                        shellCancellation.Token);
                }
                else
                {
                    nextVideoPopupDismissed = true;
                }
            }
            catch (Exception exception) when (IsDialogAlreadyOpen(exception))
            {
                // Another app-level dialog is already visible. Do not interrupt
                // it; suppress this notification for the current video.
                nextVideoPopupDismissed = true;
                System.Diagnostics.Debug.WriteLine(exception);
            }
            finally
            {
                if (ReferenceEquals(nextVideoContentDialog, dialog))
                    nextVideoContentDialog = null;
                nextVideoPopupOpen = false;
            }
        }

        private void TryShowNextVideoPopup(PlaybackTimelineSnapshot timeline)
        {
            if (nextVideoPopupOpen || subtitleAppearanceDialogOpen ||
                nextVideoPopupDismissed ||
                playingMediaCard is null ||
                playingMetaDetails is null ||
                string.IsNullOrWhiteSpace(playingVideoId) ||
                !StremioNextVideoPopup.IsDue(
                    userSettings.NextVideoPopupDurationSeconds,
                    timeline.Duration,
                    timeline.Position))
            {
                return;
            }

            AddonVideo? nextEpisode = EpisodeSelection.GetNextEpisode(
                playingMetaDetails,
                playingVideoId,
                DateTimeOffset.UtcNow);
            if (nextEpisode is null)
                return;

            nextVideoPopupOpen = true;
            _ = ShowNextVideoPopupAsync(
                playingMediaCard,
                playingMetaDetails,
                playingVideoId,
                nextEpisode);
        }

        private void UpdateContinueWatchingVisibility()
        {
            bool hasItems = ContinueWatchingItems.Count > 0;
            ContinueWatchingSection.Visibility = hasItems
                ? Visibility.Visible
                : Visibility.Collapsed;
            ContinueWatchingEmptyText.Visibility = Visibility.Collapsed;
        }

        private void ShellPlaybackProgressTimer_Tick(object? sender, object? e)
        {
            UpdatePlayerControls();
            if (playingMediaCard is null)
                return;

            PlaybackTimelineSnapshot timeline = playbackService.PlaybackTimeline;
            TryShowNextVideoPopup(timeline);
            double progress = CapturePlaybackProgress(timeline);
            if (progress <= 0)
                return;

            if (StremioPlaybackProgress.ShouldSave(progress, ref lastPersistedPlaybackPercent))
            {
                PersistContinueWatching();
                // Past 95 % the title leaves Continue Watching before it ends.
                KeepPlayedRecord(playingMediaCard);
            }
        }

        private double CapturePlaybackProgress(PlaybackTimelineSnapshot timeline)
        {
            if (playingMediaCard is null || playingVideoEnded)
                return 0;

            double progress = StremioPlaybackProgress.Capture(
                playingMediaCard,
                LibraryItems.FirstOrDefault(item => SameMedia(item, playingMediaCard)),
                playingVideoId,
                timeline.Position,
                timeline.Duration,
                DateTimeOffset.UtcNow);
            if (progress <= 0)
                return 0;

            UpdateContinueWatching(playingMediaCard);
            return progress;
        }

        // Official Unload saves the closed player's record through core
        // item_state_update: a title closed past its credits does not
        // resume there. It runs as the playing context ends, after playback
        // stopped, so no later tick captures over it.
        private void UnloadPlayingCard()
        {
            if (playingMediaCard is null)
                return;

            StremioMediaCard? libraryCard = LibraryItems.FirstOrDefault(
                item => SameMedia(item, playingMediaCard));
            if (!StremioPlaybackProgress.Unload(
                    playingMediaCard,
                    libraryCard,
                    playingMetaDetails,
                    DateTimeOffset.UtcNow))
            {
                return;
            }

            UpdateContinueWatching(playingMediaCard);
            PersistContinueWatching();
            if (libraryCard is not null)
                PersistLibrary();
            KeepPlayedRecord(playingMediaCard);
        }

        private void PersistPlaybackProgressForShutdown()
        {
            CapturePlaybackProgress(playbackService.PlaybackTimeline);
            PersistContinueWatching();
            PersistLibrary();
            if (playingMediaCard is not null)
                KeepPlayedRecord(playingMediaCard);
        }

        private void UpdateContinueWatching(StremioMediaCard card)
        {
            StremioContinueWatching.Update(ContinueWatchingItems, card);
            UpdateContinueWatchingVisibility();
        }

        private void PersistContinueWatching()
        {
            localStateStore.PersistContinueWatching(
                ContinueWatchingItems.Select(StremioMediaCardLocalRecord.ToRecord));
        }

        private void RestoreContinueWatching()
        {
            localStateStore.RestoreContinueWatching(record =>
                StremioContinueWatching.Restore(
                    ContinueWatchingItems,
                    StremioMediaCardLocalRecord.ToCard(record),
                    card => LibraryItems.FirstOrDefault(item => SameMedia(item, card))));
        }

        private StremioStreamItemState? RecordLastStream(
            AddonStreamResult source,
            StremioMediaCard mediaCard,
            string videoId)
        {
            StremioStreamsItem item = streamsBucket.RecordLoaded(
                source.Stream,
                mediaCard.Type,
                mediaCard.Id,
                videoId,
                source.Addon.TransportUrl,
                LoadedMetaVideos(mediaCard),
                DateTimeOffset.UtcNow);
            playingStreamKey = (mediaCard.Id, videoId);
            PersistStreams();
            ReportShellHttpStage(
                $"Stream state restored: {StremioStreamItemState.Describe(item.State)}");
            return item.State;
        }

        // The title's videos, when its meta is loaded, for core's look back
        // to an earlier episode's stream.
        private IReadOnlyList<AddonVideo>? LoadedMetaVideos(StremioMediaCard mediaCard) =>
            new[] { selectedMetaDetails, playingMetaDetails }
                .FirstOrDefault(details => details is not null &&
                    string.Equals(details.Preview.Id, mediaCard.Id, StringComparison.Ordinal))
                ?.Videos;

        // Core's StreamStateChanged: a track or delay the user chose is saved
        // on the stream the player loaded from an addon; a link played
        // outside an addon has no entry.
        private void PlaybackService_StreamStateChanged(object? sender, EventArgs e)
        {
            if (playingStreamKey is not { } key ||
                !streamsBucket.UpdateState(key.MetaId, key.VideoId, playbackService.StreamState))
            {
                return;
            }
            PersistStreams();
            ReportShellHttpStage(
                $"Stream state saved: {StremioStreamItemState.Describe(playbackService.StreamState)}");
        }

        private void PersistStreams()
        {
            localStateStore.PersistStreams(streamsBucket);
        }

        private void RestoreStreams()
        {
            streamsBucket = localStateStore.RestoreStreams();
        }
    }
}
