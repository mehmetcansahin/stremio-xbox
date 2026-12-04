using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Stremio.Account;
using Stremio.Addons;
using Stremio.Diagnostics;
using Stremio.Lifecycle;
using Stremio.Navigation;
using Stremio.Networking;
using Stremio.Playback;
using Stremio.Platform;
using Stremio.State;
using Stremio.Storage;
using Stremio.Torrents;
using Windows.Networking.Connectivity;
using Windows.Storage;
using Windows.System.Profile;
using Windows.UI.Core;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Media;

namespace Stremio
{
    public sealed partial class MainPage : Page
    {
        private const string FocusRefusalWarning =
            "UI_FOCUS_REFUSED: Xbox odağı kabul edilmedi.";
        private bool initialized;
        private TorrentSession? torrentSession;
        private CancellationTokenSource? metadataCancellation;
        private CancellationTokenSource? playbackCancellation;
        private TorrentRuntimeSnapshot? playbackStartupFailure;
        private CancellationTokenSource? subtitleLoadCancellation;
        private Task? subtitleLoadTask;
        private PlaybackAttachmentHandle playbackAttachmentHandle;
        private readonly PlaybackService playbackService;
        private readonly PlaybackBackNavigationGuard backNavigationGuard = new();
        private SystemNavigationManager? systemNavigationManager;
        private bool backNavigationRegistered;
        private StorageFolder? cacheFolder;
        private TorrentStorage? torrentStorage;
        private readonly object lifetimeGate = new();
        private readonly UiPublishedOperation shutdownOperation;
        private CancellationTokenSource? initializationCancellation;
        private TaskCompletionSource? initializationCompletion;
        private readonly DiagnosticsCollector diagnostics = new();
        private readonly ErrorDetailsCapture errorDetailsCapture = new();
        private bool errorDetailsOverlayOpen;
        private NetworkRecoveryCoordinator networkRecovery = CreateNetworkRecoveryCoordinator();
        private readonly NetworkRecoveryPlaybackStateTracker networkRecoveryPlaybackState = new();
        private CancellationTokenSource? networkRecoveryCancellation;
        private long networkRecoveryGeneration;
        private long? networkRecoveryHealthGeneration;
        private bool networkUnavailableObserved;
        private bool diagnosticsTickActive;
        private bool cacheExhaustionCleanupStarted;
        private bool torrentStartActive;
        private RingCacheOptions activeCacheOptions = RingCacheOptions.XboxPrototype;
        private readonly DispatcherTimer diagnosticsTimer = new()
        {
            Interval = TimeSpan.FromSeconds(1),
        };
        public MainPage()
        {
            cardImageLoader = new(
                remoteImagePipeline,
                () => shellCancellation?.Token ?? CancellationToken.None,
                AppendRuntimeDiagnosticAsync);
            addonService = new(
                addonProtocolClient,
                accountApiClient,
                localStateStore,
                AppendRuntimeDiagnosticAsync,
                loopbackAddonsReachable: !string.Equals(
                    AnalyticsInfo.VersionInfo.DeviceFamily,
                    "Windows.Xbox",
                    StringComparison.Ordinal));
            accountService = new(
                accountApiClient,
                addonProtocolClient,
                addonService,
                localStateStore,
                new WindowsCredentialStorage(),
                this,
                AppendRuntimeDiagnosticAsync);
            InitializeComponent();
            CloseErrorDetailsButton.Content = Localized("Close", "Close");
            shutdownOperation = new UiPublishedOperation(
                callback => _ = Dispatcher.RunAsync(
                    CoreDispatcherPriority.Normal,
                    () => callback()));
            playbackService = new PlaybackService(PlayerElement, ReportShellHttpStage);
            playbackService.BufferingStarted += PlaybackService_BufferingStarted;
            playbackService.BufferingEnded += PlaybackService_BufferingEnded;
            playbackService.PlaybackFailed += PlaybackService_PlaybackFailed;
            playbackService.PlaybackEnded += PlaybackService_PlaybackEnded;
            playbackService.PlaybackStateChanged += PlaybackService_PlaybackStateChanged;
            playbackService.MediaOpened += PlaybackService_MediaOpened;
            playbackService.VideoDimensionsChanged += PlaybackService_VideoDimensionsChanged;
            playbackService.PositionChanged += PlaybackService_PositionChanged;
            playbackService.SeekStarted += PlaybackService_SeekStarted;
            playbackService.SeekCompleted += PlaybackService_SeekCompleted;
            playbackService.StreamStateChanged += PlaybackService_StreamStateChanged;
            diagnostics.SnapshotAvailable += Diagnostics_SnapshotAvailable;
            State.PropertyChanged += State_PropertyChanged;
            MediaDetailsOverlay.RegisterPropertyChangedCallback(
                VisibilityProperty,
                MediaDetailsOverlay_VisibilityChanged);
            PlayerSurface.RegisterPropertyChangedCallback(
                VisibilityProperty,
                PlayerSurface_VisibilityChanged);
            SearchErrorDetailsSlot.Content = ErrorDetailsButton.Content;
            SearchRetryButton.RegisterPropertyChangedCallback(
                VisibilityProperty,
                SearchRecoveryActions_VisibilityChanged);
            ErrorDetailsButton.RegisterPropertyChangedCallback(
                VisibilityProperty,
                SearchRecoveryActions_VisibilityChanged);
            diagnosticsTimer.Tick += DiagnosticsTimer_Tick;
            GettingFocus += MainPage_GettingFocus;
            InitializeShellController();
        }

        public PrototypeState State { get; } = new();

        public ObservableCollection<TorrentFileItem> Files { get; } = new();

        private void MainPage_Loaded(object sender, RoutedEventArgs e)
        {
            InitializeResponsiveLayout();
            InitializeSubtitleOverlay();
#if STREMIO_QA_CHANNEL
            InitializeQaDiagnostics();
#endif
            App.AppendEarlyDiagnostic("MainPage Loaded entered");
            _ = AppendRuntimeDiagnosticAsync("MainPage Loaded started", exception: null);
            RegisterBackNavigation();
            App.AppendEarlyDiagnostic("InitializeShell started");
            InitializeShell();
            App.AppendEarlyDiagnostic("InitializeShell completed");
            // Error details follows diagnostics ticks. Start them with the page,
            // so a failed direct link shows details before any torrent init.
            diagnosticsTimer.Start();
            ReleaseIdleMediaSession("loaded");
            Visibility = Visibility.Visible;
            _ = AppendRuntimeDiagnosticAsync("MainPage Loaded completed", exception: null);
            _ = Dispatcher.RunAsync(CoreDispatcherPriority.Normal, () =>
            {
                bool initialFocusAccepted = TryFocusControl(HomeNavButton);
                _ = AppendRuntimeDiagnosticAsync(
                    $"Post-Loaded dispatcher callback completed; focus={initialFocusAccepted}",
                    exception: null);
            });
            App.AppendEarlyDiagnostic("MainPage Loaded completed");
        }

        private void RegisterBackNavigation()
        {
            if (backNavigationRegistered)
                return;

            systemNavigationManager ??= SystemNavigationManager.GetForCurrentView();
            systemNavigationManager.BackRequested += SystemNavigationManager_BackRequested;
            backNavigationRegistered = true;
        }

        private void UnregisterBackNavigation()
        {
            if (!backNavigationRegistered || systemNavigationManager is null)
                return;

            systemNavigationManager.BackRequested -= SystemNavigationManager_BackRequested;
            backNavigationRegistered = false;
        }

        private void SystemNavigationManager_BackRequested(
            object? sender,
            BackRequestedEventArgs e)
        {
            if (!e.Handled && ErrorDetailsOverlay.Visibility == Visibility.Visible)
            {
                e.Handled = true;
                CloseErrorDetailsOverlay(restoreFocus: true);
                return;
            }

            if (!e.Handled && TryCancelOpeningSource())
            {
                e.Handled = true;
                return;
            }

            if (!e.Handled && TryExitPlaybackFullScreen())
            {
                e.Handled = true;
                return;
            }

            if (!e.Handled && PlayerSurface.Visibility == Visibility.Visible)
            {
                e.Handled = true;
                _ = ClosePlayerSurfaceAsync();
                return;
            }

            if (!e.Handled && MediaDetailsOverlay.Visibility == Visibility.Visible)
            {
                e.Handled = true;
                if (TryCloseEpisodeDetails())
                    return;

                CloseMediaDetailsOverlay(restoreFocus: true);
                return;
            }

            PlaybackBackNavigationAction action = backNavigationGuard.Decide(
                playbackService.HasActivePlayback,
                PlayerElement.IsFullWindow,
                e.Handled);

            switch (action)
            {
                case PlaybackBackNavigationAction.ExitFullWindow:
                    e.Handled = true;
                    PlayerElement.IsFullWindow = false;
                    break;

                case PlaybackBackNavigationAction.Consume:
                    e.Handled = true;
                    break;

                case PlaybackBackNavigationAction.Ignore when !e.Handled:
                    e.Handled = NavigateShellBack();
                    break;
            }
        }

        public async Task InitializePrototypeAsync()
        {
            Task? pendingShutdown = shutdownOperation.Current;

            if (pendingShutdown is not null)
            {
                await pendingShutdown;
                shutdownOperation.TryReset(pendingShutdown);
            }

            CancellationTokenSource? initialization = null;
            TaskCompletionSource? completion = null;
            Task? inFlightInitialization = null;
            lock (lifetimeGate)
            {
                if (initialized)
                {
                    // A torrent play during resume must wait for the engine that
                    // is already starting, not report it as unavailable.
                    inFlightInitialization = initializationCompletion?.Task;
                }
                else
                {
                    initialized = true;
                    initialization = new CancellationTokenSource();
                    completion = new TaskCompletionSource(
                        TaskCreationOptions.RunContinuationsAsynchronously);
                    initializationCancellation = initialization;
                    initializationCompletion = completion;
                }
            }

            if (initialization is null || completion is null)
            {
                if (inFlightInitialization is not null)
                    await inFlightInitialization;
                return;
            }

            CancellationToken initializationToken = initialization.Token;
#if STREMIO_QA_CHANNEL
            long engineInitStarted = System.Diagnostics.Stopwatch.GetTimestamp();
            QaDiagnostics.RecordLifecycle(
                "engine-init-start",
                backgroundState.IsInBackground ? "background" : "foreground");
#endif
            TorrentStorage? candidateStorage = null;
            TorrentSession? candidateSession = null;
            // Shutdown (suspend, engine reload) stops the timer; restart it here.
            diagnosticsTimer.Start();
            // A failed start allows a retry; keep a single subscription.
            NetworkInformation.NetworkStatusChanged -= NetworkInformation_NetworkStatusChanged;
            NetworkInformation.NetworkStatusChanged += NetworkInformation_NetworkStatusChanged;
            State.TransitionTo(
                PrototypePhase.PlatformChecking,
                Localized("PlatformCheckingStatus", "Checking the runtime platform."));

            try
            {
#if STREMIO_QA_CHANNEL
                await EnableFreezeDiagnosticsIfRequestedAsync();
#endif
                var gate = new PlatformGate(
                    new WindowsPlatformProbe(),
                    new PlatformGateOptions(DesktopDevelopmentMode.IsEnabled));
                PlatformReport report = await gate.EvaluateAsync(initializationToken);
                if (!report.IsSupported)
                {
                    State.SetError(
                        report.Failure == PlatformFailure.NotXbox
                            ? PrototypeErrorCode.NotXbox
                            : PrototypeErrorCode.AotIncompatible,
                        report.Failure == PlatformFailure.NotXbox
                            ? Localized(
                                "PlatformUnsupportedStatus",
                                "This build requires Xbox or Desktop Development mode.")
                            : Localized(
                                "PlatformCompatibilityFailedStatus",
                                "This device is not compatible with the required runtime."));
                    return;
                }

                PlatformBadgeText.Text = report.IsDesktopDevelopment
                    ? "WINDOWS DEV • X64"
                    : "XBOX • X64";

                activeCacheOptions = new RingCacheOptions(
                    userSettings.CacheSizeMiB * 1024L * 1024L,
                    50L * 1024L * 1024L,
                    1024L * 1024L * 1024L);
                candidateStorage = new TorrentStorage(activeCacheOptions);
                StorageCapacityReport storageReport = await candidateStorage.InitializeAsync(
                    initializationToken);
                if (!storageReport.CanStart)
                {
                    State.SetError(
                        PrototypeErrorCode.InsufficientDisk,
                        string.Format(CultureInfo.CurrentUICulture, Localized(
                            "InsufficientTorrentStorageStatus",
                            "At least {0} MiB of free disk space is required for the torrent cache."),
                            (activeCacheOptions.TotalBytes + activeCacheOptions.MinimumFreeBytes) / (1024 * 1024)));
                    return;
                }

                initializationToken.ThrowIfCancellationRequested();
                StorageFolder candidateCacheFolder = candidateStorage.SessionFolder
                    ?? throw new InvalidOperationException("Torrent oturum klasörü oluşturulamadı.");
                StorageFolder candidateEngineStateFolder = candidateStorage.EngineStateFolder
                    ?? throw new InvalidOperationException("Torrent engine-state klasörü oluşturulamadı.");
                StorageFolder candidateDiagnosticsFolder = candidateStorage.DiagnosticsFolder
                    ?? throw new InvalidOperationException("Torrent diagnostics klasörü oluşturulamadı.");
                TorrentPerformanceProfile performanceProfile =
                    string.Equals(
                        userSettings.TorrentProfile,
                        "fast",
                        StringComparison.OrdinalIgnoreCase)
                        ? TorrentPerformanceProfile.Fast
                        : TorrentPerformanceProfile.Default;
                candidateSession = await Task.Run(
                    () => new TorrentSession(
                        candidateCacheFolder.Path,
                        candidateEngineStateFolder.Path,
                        candidateDiagnosticsFolder.Path,
                        activeCacheOptions,
                        performanceProfile,
                        candidateStorage.MetadataCacheFolder?.Path),
                    initializationToken);
                initializationToken.ThrowIfCancellationRequested();

                torrentStorage = candidateStorage;
                candidateStorage = null;
                cacheFolder = candidateCacheFolder;
                torrentSession = candidateSession;
                candidateSession = null;
                cacheExhaustionCleanupStarted = false;

                State.TransitionTo(
                    PrototypePhase.Idle,
                    Localized("PlatformReadyStatus", "Ready."));
            }
            catch (OperationCanceledException) when (initializationToken.IsCancellationRequested)
            {
            }
            catch (System.IO.IOException exception)
            {
                State.SetError(
                    PrototypeErrorCode.StorageFailure,
                    Localized(
                        "StorageInitializationFailedStatus",
                        "Temporary Xbox storage could not be prepared."));
                await AppendRuntimeDiagnosticAsync("Temporary storage initialization failed", exception);
            }
            catch (Exception exception)
            {
                State.SetError(
                    PrototypeErrorCode.AotIncompatible,
                    Localized(
                        "PlatformCompatibilityFailedStatus",
                        "This device is not compatible with the required runtime."));
                await AppendRuntimeDiagnosticAsync("Platform validation failed", exception);
            }
            finally
            {
                try
                {
                    Exception? cleanupError =
                        await MainPageCleanupCoordinator.CleanupAsync(
                            candidateSession is null
                                ? null
                                : () => candidateSession.DisposeAsync().AsTask(),
                            candidateStorage is null
                                ? null
                                : () => candidateStorage.DisposeAsync().AsTask());
                    if (cleanupError is not null)
                        throw cleanupError;
                }
                catch (Exception exception) when (initializationToken.IsCancellationRequested)
                {
                    System.Diagnostics.Debug.WriteLine(exception);
                }
                catch (Exception exception)
                {
                    State.SetError(
                        PrototypeErrorCode.StorageFailure,
                        Localized(
                            "StartupCleanupFailedStatus",
                            "Startup resources could not be cleaned up safely."));
                    await AppendRuntimeDiagnosticAsync("Startup resource cleanup failed", exception);
                }

                lock (lifetimeGate)
                {
                    if (ReferenceEquals(initializationCancellation, initialization))
                    {
                        initializationCancellation = null;
                        initializationCompletion = null;
                        initialization.Dispose();
                        // Platform, disk or engine failures leave no engine.
                        // Let the next torrent play, reload or resume retry
                        // instead of failing for the rest of the session.
                        // (A shutdown takes ownership above and resets this.)
                        if (torrentSession is null)
                            initialized = false;
                    }
                }

#if STREMIO_QA_CHANNEL
                QaDiagnostics.Record(new QaLifecycleRecord(
                    "engine-init-end",
                    QaDiagnostics.CaptureMemory())
                {
                    Detail = $"session={torrentSession is not null} " +
                        $"canceled={initializationToken.IsCancellationRequested}",
                    ElapsedMilliseconds = System.Diagnostics.Stopwatch
                        .GetElapsedTime(engineInitStarted).TotalMilliseconds,
                });
#endif
                completion.TrySetResult();
            }
        }

        private async Task ResolveMetadataAndMaybePlayAsync(
            string magnetUri,
            TorrentPlaybackContext playbackContext,
            CancellationToken sourceCancellation = default)
        {
            if (torrentSession is null || torrentStartActive)
                return;

            diagnostics.ClearRetainedWarning();
            torrentStartActive = true;
            using var metadataTimeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            var currentMetadata = CancellationTokenSource.CreateLinkedTokenSource(metadataTimeout.Token, sourceCancellation);
            CancellationTokenSource? retiredMetadata =
                Interlocked.Exchange(ref metadataCancellation, currentMetadata);
            Exception? metadataCleanupError = await MainPageCleanupCoordinator.CleanupAsync(
                () => CancellationSourceCleanup.CleanupAsync(retiredMetadata));
            if (metadataCleanupError is not null)
                System.Diagnostics.Debug.WriteLine(metadataCleanupError);

            Files.Clear();
            string titlePrefix = $"{playbackContext.DisplayName}: ";
            State.TransitionTo(
                PrototypePhase.ResolvingMetadata,
                titlePrefix + Localized(
                    "MagnetMetadataLoading",
                    "Loading torrent metadata..."));

            try
            {
                TorrentMetadataResult metadata = await torrentSession.ResolveMetadataAsync(
                    magnetUri,
                    currentMetadata.Token);

                foreach (TorrentFileItem file in metadata.Files)
                    Files.Add(file);

                int playableCount = metadata.Files.Count(file => file.IsSelectable);
                if (playableCount == 0)
                {
                    State.SetError(
                        PrototypeErrorCode.UnsupportedMedia,
                        Localized(
                            "TorrentUnsupportedMediaStatus",
                            "This torrent does not contain a supported video."));
                    return;
                }

                TorrentFileSelectionHint? selectionHint =
                    playbackContext.Stream is AddonStream hintedStream
                        ? new TorrentFileSelectionHint(
                            hintedStream.FileIndex,
                            hintedStream.FileName,
                            hintedStream.VideoSize)
                        : null;
                TorrentFileSelectionResult selection =
                    AutomaticPlaybackSelector.Select(metadata.Files, selectionHint);
                TorrentFileItem? selected = selection.File;
                if (!selection.IsSuccess || selected is null)
                {
                    State.SetError(
                        PrototypeErrorCode.UnsupportedMedia,
                        Localized(
                            "TorrentUnsupportedMediaStatus",
                            "This torrent does not contain a supported video."));
                    return;
                }

                await StartPlaybackAsync(
                    selected,
                    playbackContext.DisplayName,
                    playbackContext,
                    sourceCancellation);
            }
            catch (OperationCanceledException) when (metadataTimeout.IsCancellationRequested &&
                ReferenceEquals(metadataCancellation, currentMetadata))
            {
                State.SetError(
                    PrototypeErrorCode.MetadataTimeout,
                    Localized(
                        "TorrentMetadataTimeoutStatus",
                        "Torrent metadata timed out. Check the network and peer availability."));
            }
            catch (OperationCanceledException)
            {
                // Navigation/shutdown owns the next state; it is not a metadata timeout.
            }
            catch (TorrentSessionException exception)
            {
                State.SetError(
                    exception.Error switch
                    {
                        TorrentSessionError.InvalidMagnet => PrototypeErrorCode.InvalidMagnet,
                        TorrentSessionError.UnsupportedTorrent => PrototypeErrorCode.UnsupportedMedia,
                        _ => PrototypeErrorCode.MetadataInvalid,
                    },
                    exception.Error is TorrentSessionError.UnsupportedTorrent
                        ? Localized(
                            "TorrentUnsupportedMediaStatus",
                            "This torrent does not contain a supported video.")
                        : Localized(
                            "TorrentMetadataFailedStatus",
                            "Torrent metadata could not be loaded."));
                await AppendRuntimeDiagnosticAsync("Torrent metadata request failed", exception);
            }
            catch (Exception exception)
            {
                State.SetError(
                    PrototypeErrorCode.TorrentEngineFailure,
                    Localized(
                        "TorrentMetadataFailedStatus",
                        "Torrent metadata could not be loaded."));
                await AppendRuntimeDiagnosticAsync("Torrent metadata engine failed", exception);
            }
            finally
            {
                torrentStartActive = false;
            }
        }

        private async Task<bool> StartPlaybackAsync(
            TorrentFileItem file,
            string? contentTitle,
            TorrentPlaybackContext playbackContext,
            CancellationToken sourceCancellation = default)
        {
            if (torrentSession is null || cacheFolder is null)
                return false;

            ClosePlaybackStatisticsMenu();
            playbackAttachmentHandle = default;
            var currentPlayback = CancellationTokenSource.CreateLinkedTokenSource(sourceCancellation);
            CancellationTokenSource? retiredPlayback =
                Interlocked.Exchange(ref playbackCancellation, currentPlayback);
            CancellationTokenSource? retiredSubtitleLoad =
                Interlocked.Exchange(ref subtitleLoadCancellation, null);
            Task? retiredSubtitleTask =
                Interlocked.Exchange(ref subtitleLoadTask, null);
            CancellationTokenSource? retiredRecovery =
                RetireNetworkRecovery(unavailableObserved: false);
            Exception? retiredCleanupError = await MainPageCleanupCoordinator.CleanupAsync(
                () => CancellationSourceCleanup.CleanupAsync(retiredPlayback),
                () => CancellationSourceCleanup.CancelAsync(retiredSubtitleLoad),
                () => AwaitBackgroundTaskAsync(retiredSubtitleTask),
                () => CancellationSourceCleanup.DisposeAsync(retiredSubtitleLoad),
                () => CancellationSourceCleanup.CleanupAsync(retiredRecovery));
            if (retiredCleanupError is not null)
                System.Diagnostics.Debug.WriteLine(retiredCleanupError);
            playbackStartupFailure = null;
            using var startupCancellation = CancellationTokenSource.CreateLinkedTokenSource(
                currentPlayback.Token);
            startupCancellation.CancelAfter(TimeSpan.FromMinutes(2));

            string titlePrefix = contentTitle is null
                ? string.Empty
                : $"{contentTitle}: ";
            State.TransitionTo(
                PrototypePhase.Buffering,
                string.Format(
                    CultureInfo.CurrentUICulture,
                    Localized(
                        "TorrentBufferingFileFormat",
                        "{0}{1}: Buffering the first and last torrent pieces."),
                    titlePrefix,
                    file.DisplayName));
            ShowPlayerSurface();

            torrentSession.NotifyResumeRequested(playbackContext.ResumePosition ?? TimeSpan.Zero);

            bool started = false;
            bool nativeStartupStarted = false;
            try
            {
                StorageFolder dataFolder = await cacheFolder.CreateFolderAsync(
                    "Data",
                    CreationCollisionOption.OpenIfExists);
                IReadOnlyList<TorrentFileItem> subtitleFiles =
                    TorrentSubtitleSelector.SelectForVideo(Files, file);
                System.IO.Stream videoStream =
                    await torrentSession.OpenVideoAsync(
                    file.Path,
                    dataFolder.Path,
                    currentPlayback.Token,
                    startupCancellation.Token);

                nativeStartupStarted = true;
                PlaybackAttachmentHandle attachmentHandle =
                    await playbackService.PlayWithHandleAsync(
                    videoStream,
                    [],
                    [],
                    file.MediaContentType ?? throw new InvalidOperationException(
                        "Seçilen torrent dosyasının medya türü bulunamadı."),
                    startupCancellation.Token,
                    initialPosition: playbackContext.ResumePosition,
                    streamState: playbackContext.StreamState);
                playbackAttachmentHandle = attachmentHandle;
                playbackService.UpdateDisplayMetadata(
                    contentTitle ?? file.DisplayName,
                    file.DisplayName);

                IReadOnlyList<PlaybackSubtitleCandidate> localCandidates =
                    PlaybackSubtitleCandidateBuilder.FromTorrentFiles(subtitleFiles);
                if (localCandidates.Count > 0)
                {
                    TorrentSession materializationSession = torrentSession;
                    playbackService.PublishSubtitleCandidates(
                        attachmentHandle,
                        localCandidates,
                        async (candidate, token) =>
                            await materializationSession.LoadSubtitlesAsync(
                                candidate.TorrentPaths,
                                token));
                }
                StartSubtitleLoading(
                    attachmentHandle,
                    playbackContext,
                    file,
                    localCandidates,
                    currentPlayback.Token);
                if (playbackService.IsBuffering)
                {
                    TransitionPlaybackState(
                        PrototypePhase.Buffering,
                        Localized(
                            "PlaybackBufferingStatus",
                            "Waiting for torrent pieces at the playback position."));
                }
                else if (State.Phase != PrototypePhase.Paused)
                {
                    string subtitleStatus = playbackService.AvailableSubtitleCount == 0
                        ? ""
                        : " " + string.Format(
                            CultureInfo.CurrentUICulture,
                            Localized(
                                "ExternalSubtitlesReadyFormat",
                                "{0} external subtitles ready."),
                            playbackService.AvailableSubtitleCount);
                    TransitionPlaybackState(
                        PrototypePhase.Playing,
                        titlePrefix + Localized(
                            "TorrentPlaybackStarted",
                            "Video is streaming before the torrent download completes.") +
                        subtitleStatus);
                }
                started = true;
                return true;
            }
            catch (OperationCanceledException) when (
                startupCancellation.IsCancellationRequested &&
                !currentPlayback.IsCancellationRequested &&
                ReferenceEquals(playbackCancellation, currentPlayback))
            {
                if (nativeStartupStarted && CanReportNativePlaybackStartupFailure())
                    torrentSession.NotifyNativePlaybackStartupFailure(timedOut: true);
                playbackStartupFailure = torrentSession.LastStartupFailureSnapshot
                    ?? torrentSession.GetRuntimeSnapshot();
                State.SetError(
                    PrototypeErrorCode.PlaybackStartupTimeout,
                    Localized(
                        "TorrentPlaybackDidNotStart",
                        "Torrent playback did not start. Check peer availability and try again."));
                return false;
            }
            catch (OperationCanceledException)
            {
                if (State.Phase == PrototypePhase.Stopping)
                {
                    State.TransitionTo(
                        PrototypePhase.Idle,
                        Localized("PlaybackStopped", "Playback stopped."));
                }
                return false;
            }
            catch (TorrentSessionException exception)
            {
                if (nativeStartupStarted && ReferenceEquals(playbackCancellation, currentPlayback) &&
                    !sourceCancellation.IsCancellationRequested && CanReportNativePlaybackStartupFailure())
                    torrentSession.NotifyNativePlaybackStartupFailure(timedOut: false);
                PrototypeErrorCode errorCode = exception.Error switch
                {
                    TorrentSessionError.UnsupportedTorrent => PrototypeErrorCode.UnsupportedMedia,
                    TorrentSessionError.UnsupportedMedia => PrototypeErrorCode.UnsupportedMedia,
                    TorrentSessionError.CacheExhausted => PrototypeErrorCode.CacheExhausted,
                    _ => PrototypeErrorCode.TorrentEngineFailure,
                };
                State.SetError(
                    errorCode,
                    exception.Error is TorrentSessionError.UnsupportedTorrent or
                        TorrentSessionError.UnsupportedMedia
                        ? Localized(
                            "TorrentUnsupportedMediaStatus",
                            "This torrent does not contain a supported video.")
                        : exception.Error == TorrentSessionError.CacheExhausted
                            ? Localized(
                                "TorrentSessionStorageExceededStatus",
                                "Streaming stopped because the torrent session storage limit was reached.")
                            : Localized("PlaybackCouldNotStart", "Playback error, please try again"));
                await AppendRuntimeDiagnosticAsync("Torrent playback start failed", exception);
                return false;
            }
            catch (Exception exception)
            {
                if (nativeStartupStarted && ReferenceEquals(playbackCancellation, currentPlayback) &&
                    !sourceCancellation.IsCancellationRequested && CanReportNativePlaybackStartupFailure())
                    torrentSession.NotifyNativePlaybackStartupFailure(timedOut: false);
                State.SetError(
                    PrototypeErrorCode.PlaybackFailure,
                    Localized("PlaybackCouldNotStart", "Playback error, please try again"));
                await AppendRuntimeDiagnosticAsync(
                    "Torrent playback start failed",
                    exception);
                return false;
            }
            finally
            {
                if (!started)
                {
                    HidePlayerSurface();
                    Exception? cleanupError =
                        await CleanupPlaybackAndStreamingAsync();
                    if (cleanupError is not null)
                        System.Diagnostics.Debug.WriteLine(cleanupError);
                }
            }
        }

        private void StartSubtitleLoading(
            PlaybackAttachmentHandle handle,
            TorrentPlaybackContext playbackContext,
            TorrentFileItem videoFile,
            IReadOnlyList<PlaybackSubtitleCandidate> localCandidates,
            CancellationToken playbackToken)
        {
            var cancellation = CancellationTokenSource.CreateLinkedTokenSource(
                playbackToken);
            subtitleLoadCancellation = cancellation;
            subtitleLoadTask = LoadSubtitleCandidatesAsync(
                handle,
                playbackContext,
                videoFile,
                localCandidates,
                cancellation.Token);
        }

        private async Task LoadSubtitleCandidatesAsync(
            PlaybackAttachmentHandle handle,
            TorrentPlaybackContext playbackContext,
            TorrentFileItem videoFile,
            IReadOnlyList<PlaybackSubtitleCandidate> localCandidates,
            CancellationToken cancellationToken)
        {
            try
            {
                IReadOnlyList<PlaybackSubtitleSource> remoteSources = [];
                if (playbackContext.Stream is AddonStream stream)
                {
                    try
                    {
                        IReadOnlyList<AddonSubtitleResult> subtitleResults = [];
                        if (!string.IsNullOrWhiteSpace(playbackContext.ContentType) &&
                            !string.IsNullOrWhiteSpace(playbackContext.VideoId))
                        {
                            IReadOnlyDictionary<string, string>? subtitleExtras =
                                AddonSubtitlePlayback.CreateRequestExtras(
                                    stream,
                                    videoFile.Path,
                                    videoFile.Length);
                            subtitleResults = await CreateCatalogCoordinator()
                                .LoadSubtitlesAsync(
                                    playbackContext.ContentType,
                                    playbackContext.VideoId,
                                    subtitleExtras,
                                    cancellationToken);
                        }

                        remoteSources = AddonSubtitlePlayback.MergeForPlayback(
                            stream,
                            subtitleResults,
                            userSettings.GetSubtitleLanguageRank);
                    }
                    catch (OperationCanceledException) when (
                        cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception exception)
                    {
                        await AppendRuntimeDiagnosticAsync(
                            "Lazy remote subtitle discovery failed",
                            exception);
                    }
                }

                PlaybackSubtitleCandidate[] remoteCandidates = remoteSources
                    .Select(PlaybackSubtitleCandidate.FromRemote)
                    .ToArray();
                if (remoteCandidates.Length > 0)
                    playbackService.PublishSubtitleCandidates(handle, remoteCandidates);

                PlaybackSubtitleCandidate[] allCandidates = localCandidates
                    .Concat(remoteCandidates)
                    .ToArray();
                // The saved track of this stream first, else the default
                // subtitle language rule.
                string? automaticCandidateId = playbackService.SelectAutomaticSubtitleCandidate(
                    allCandidates,
                    userSettings.DefaultSubtitleLanguage,
                    userSettings.SecondarySubtitleLanguage);
                if (automaticCandidateId is null)
                    return;

                await WaitForStableSubtitleWindowAsync(cancellationToken);
                if (!playbackService.CanApplyAutomaticSubtitleSelection(handle))
                    return;

                _ = await playbackService.SelectSubtitleCandidateAsync(
                    handle,
                    automaticCandidateId,
                    cancellationToken,
                    automatic: true);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
            }
            catch (Exception exception)
            {
                await AppendRuntimeDiagnosticAsync(
                    "Lazy subtitle loading failed",
                    exception);
            }
        }

        private async Task WaitForStableSubtitleWindowAsync(
            CancellationToken cancellationToken)
        {
            TimeSpan stable = TimeSpan.Zero;
            TimeSpan interval = TimeSpan.FromMilliseconds(500);
            TimeSpan required = TimeSpan.FromSeconds(5);
            while (stable < required)
            {
                await Task.Delay(interval, cancellationToken);
                stable = playbackService.IsPlaying && !playbackService.IsBuffering
                    ? stable + interval
                    : TimeSpan.Zero;
            }
        }

        private static async Task AwaitBackgroundTaskAsync(Task? task)
        {
            if (task is not null)
                await task;
        }

        private Task<Exception?> CleanupPlaybackAndStreamingAsync()
        {
            ClosePlaybackStatisticsMenu();
            playbackAttachmentHandle = default;
            CancellationTokenSource? playback = TakePlaybackCancellation();
            CancellationTokenSource? subtitles =
                Interlocked.Exchange(ref subtitleLoadCancellation, null);
            Task? subtitleTask = Interlocked.Exchange(ref subtitleLoadTask, null);
            CancellationTokenSource? recovery = RetireNetworkRecovery(unavailableObserved: false);
            TorrentSession? session = torrentSession;
            return MainPageCleanupCoordinator.CleanupAsync(
                () => CancellationSourceCleanup.CancelAsync(playback),
                () => CancellationSourceCleanup.CancelAsync(subtitles),
                () => CancellationSourceCleanup.CancelAsync(recovery),
                () => AwaitBackgroundTaskAsync(subtitleTask),
                () => playbackService.StopAsync(),
                session is null ? null : () => session.StopStreamingAsync(),
                () => CancellationSourceCleanup.DisposeAsync(recovery),
                () => CancellationSourceCleanup.DisposeAsync(subtitles),
                () => CancellationSourceCleanup.DisposeAsync(playback));
        }

        private void PlaybackService_BufferingStarted(object? sender, EventArgs e)
        {
            // Discovery belongs to the playback lifetime. A transient buffer must
            // not permanently cancel it; automatic selection already waits for
            // five stable playback seconds before materializing a subtitle.
            torrentSession?.NotifyStallStarted();
            TransitionPlaybackState(
                PrototypePhase.Buffering,
                Localized(
                    "PlaybackBufferingStatus",
                    "Waiting for torrent pieces at the playback position."));
        }

        private void PlaybackService_BufferingEnded(object? sender, EventArgs e)
        {
            torrentSession?.NotifyStallEnded();
            TransitionPlaybackState(
                PrototypePhase.Playing,
                Localized("PlaybackBufferReadyStatus", "The buffer is ready; playback is continuing."));
        }

        private void PlaybackService_MediaOpened(object? sender, EventArgs e) =>
            torrentSession?.NotifyMediaOpened();

        private void PlaybackService_VideoDimensionsChanged(object? sender, EventArgs e) =>
            ApplyVideoScale();

        private void PlaybackService_PositionChanged(object? sender, EventArgs e)
        {
            if (sourceProgressTracker.Observe(
                playbackService.PlaybackTimeline.Position,
                playbackService.IsNativePlaying,
                playbackService.IsSeeking || playbackService.IsInitialResumePending,
                playbackService.PlaybackRate))
            {
                sourceFirstProgress = true;
                torrentSession?.NotifyPositivePlaybackProgress();
            }
        }

        private void PlaybackService_SeekStarted(object? sender, EventArgs e)
        {
            InvalidatePlaybackStatisticsBuffer();
            sourceProgressTracker.Reset();
            torrentSession?.NotifySeekStarted(
                playbackService.RequestedSeekPosition,
                playbackService.IsInitialResumePending);
        }

        private void PlaybackService_SeekCompleted(object? sender, EventArgs e) =>
            torrentSession?.NotifySeekCompleted();

        private void TransitionPlaybackState(PrototypePhase phase, string message)
        {
            NetworkRecoveryPlaybackTransition? transition =
                networkRecoveryPlaybackState.HandlePlaybackTransition(
                    State.Phase,
                    State.ErrorCode,
                    phase,
                    message);
            if (transition is null)
                return;

            State.TransitionTo(transition.Phase, transition.Message);
            UpdatePlayerControlsVisibilityForPlaybackState();
        }

        private static NetworkRecoveryCoordinator CreateNetworkRecoveryCoordinator()
        {
            return new NetworkRecoveryCoordinator(
                TimeSpan.FromSeconds(30),
                TimeSpan.FromSeconds(60));
        }

        private CancellationTokenSource? TakePlaybackCancellation()
        {
            return Interlocked.Exchange(ref playbackCancellation, null);
        }

        private CancellationToken ReplacePlaybackCancellation(
            CancellationToken ownerCancellationToken)
        {
            CancellationTokenSource replacement =
                CancellationTokenSource.CreateLinkedTokenSource(ownerCancellationToken);
            CancellationTokenSource? retired = Interlocked.Exchange(
                ref playbackCancellation,
                replacement);
            Exception? cleanupError = CancellationSourceCleanup.Cleanup(retired);
            if (cleanupError is not null)
                System.Diagnostics.Debug.WriteLine(cleanupError);
            return replacement.Token;
        }

        private CancellationTokenSource? TakeMetadataCancellation()
        {
            return Interlocked.Exchange(ref metadataCancellation, null);
        }

        private CancellationTokenSource? RetireNetworkRecovery(bool unavailableObserved)
        {
            if (unavailableObserved)
                networkRecoveryPlaybackState.BeginRecovery(
                    State.Phase,
                    State.StatusMessage);
            else
                networkRecoveryPlaybackState.Reset();
            networkRecoveryGeneration++;
            CancellationTokenSource? retired =
                Interlocked.Exchange(ref networkRecoveryCancellation, null);
            if (unavailableObserved)
            {
                networkRecovery = networkRecovery.CreateSuccessor();
            }
            else
            {
                networkRecovery.Reset();
                networkRecovery = CreateNetworkRecoveryCoordinator();
            }
            networkRecoveryHealthGeneration = null;
            networkUnavailableObserved = unavailableObserved;
            return retired;
        }

        private void InvalidateNetworkRecovery(bool unavailableObserved)
        {
            CancellationTokenSource? retired =
                RetireNetworkRecovery(unavailableObserved);
            Exception? error = CancellationSourceCleanup.Cleanup(retired);
            if (error is not null)
                System.Diagnostics.Debug.WriteLine(error);
        }

        private bool IsShutdownPending()
        {
            return shutdownOperation.Current is not null;
        }

        private async void PlaybackService_PlaybackFailed(object? sender, PlaybackFailureEventArgs e)
        {
            try
            {
                await HandlePlaybackFailureAsync(e);
            }
            catch (Exception exception)
            {
                State.SetError(
                    PrototypeErrorCode.PlaybackFailure,
                    Localized("PlaybackCouldNotStart", "Playback error, please try again"));
                await AppendRuntimeDiagnosticAsync(
                    "Playback failure handler failed",
                    exception);
            }
        }

        private bool CanReportNativePlaybackStartupFailure() =>
            !sourceFirstProgress && !playerCloseActive && !IsShutdownPending() &&
            State.Phase != PrototypePhase.Stopping &&
            playbackCancellation is { IsCancellationRequested: false } &&
            !sourceSelection.IsCancellationRequested;

        private async Task HandlePlaybackFailureAsync(PlaybackFailureEventArgs e)
        {
            // Native MediaFailed can enter cleanup before the startup await
            // resumes; preserve the failure before cleanup cancels that await.
            if (CanReportNativePlaybackStartupFailure())
                torrentSession?.NotifyNativePlaybackStartupFailure(timedOut: false);
            if (torrentSession?.IsCacheExhausted == true)
            {
                await HandleCacheExhaustionAsync(payloadExhausted: true);
                return;
            }

            Exception? cleanupFailure =
                await CleanupPlaybackAndStreamingAsync();
            HidePlayerSurfaceAndRestoreFocus();

            torrentStartActive = false;
            State.SetError(
                PrototypeErrorCode.UnsupportedMedia,
                Localized("PlaybackCouldNotStart", "Playback error, please try again"));
            await AppendRuntimeDiagnosticAsync(
                "Playback failed: " + e.Message,
                cleanupFailure);
        }

        private async void NetworkInformation_NetworkStatusChanged(object sender)
        {
            CancellationToken recoveryCancellation = default;
            TorrentSession? recoverySession = null;
            NetworkRecoveryCoordinator? recoveryCoordinator = null;
            long? recoveryGeneration = null;
            Task<NetworkRecoveryResult>? recoveryTask = null;

            try
            {
                NetworkConnectivityLevel connectivity =
                    NetworkInformation.GetInternetConnectionProfile()?.GetNetworkConnectivityLevel()
                    ?? NetworkConnectivityLevel.None;

                if (connectivity != NetworkConnectivityLevel.InternetAccess)
                {
                    await Dispatcher.RunAsync(CoreDispatcherPriority.Normal, () =>
                    {
                        if (IsShutdownPending() ||
                            playbackCancellation?.IsCancellationRequested == true)
                            return;

                        InvalidateNetworkRecovery(unavailableObserved: true);
                        State.SetRecoverableError(
                            PrototypePhase.RecoveringNetwork,
                            PrototypeErrorCode.NetworkUnavailable,
                            Localized(
                                "NetworkDisconnectedStatus",
                                "The internet connection was lost; the torrent session and current buffer are being preserved."));
                    });
                    return;
                }

                await Dispatcher.RunAsync(CoreDispatcherPriority.Normal, () =>
                {
                    if (IsShutdownPending() ||
                        playbackCancellation?.IsCancellationRequested == true)
                    {
                        return;
                    }

                    if (torrentSession?.IsStreaming != true)
                    {
                        InvalidateNetworkRecovery(unavailableObserved: false);
                        State.TransitionTo(
                            PrototypePhase.Idle,
                            Localized("NetworkAvailableStatus", "The internet connection is available."));
                        return;
                    }

                    if (!networkUnavailableObserved)
                        return;

                    networkUnavailableObserved = false;
                    recoverySession = torrentSession;
                    CancellationTokenSource? currentPlayback = playbackCancellation;
                    CancellationToken playbackToken = currentPlayback?.Token
                        ?? CancellationToken.None;
                    var currentRecovery = CancellationTokenSource.CreateLinkedTokenSource(
                        playbackToken);
                    CancellationTokenSource? retiredRecovery = Interlocked.Exchange(
                        ref networkRecoveryCancellation,
                        currentRecovery);
                    Exception? retiredRecoveryError =
                        CancellationSourceCleanup.Cleanup(retiredRecovery);
                    if (retiredRecoveryError is not null)
                        System.Diagnostics.Debug.WriteLine(retiredRecoveryError);
                    recoveryCancellation = currentRecovery.Token;
                    recoveryCoordinator = networkRecovery;
                    recoveryGeneration = networkRecoveryGeneration;
                    networkRecoveryHealthGeneration = recoveryGeneration;
                    State.SetRecoverableError(
                        PrototypePhase.RecoveringNetwork,
                        PrototypeErrorCode.NetworkUnavailable,
                        Localized(
                            "NetworkRecoveryRefreshingStatus",
                            "The internet connection is back; tracker and DHT peer discovery is refreshing."));
                    recoveryTask = recoveryCoordinator.TryRecoverAsync(
                        recoverySession.IsStreaming,
                        DateTimeOffset.UtcNow,
                        recoverySession.RefreshPeersAsync,
                        recoveryCancellation);
                });

                if (recoverySession is null ||
                    recoveryCoordinator is null ||
                    recoveryGeneration is null ||
                    recoveryTask is null)
                    return;

                NetworkRecoveryResult result = await recoveryTask;

                await Dispatcher.RunAsync(CoreDispatcherPriority.Normal, () =>
                {
                    if (networkRecoveryGeneration != recoveryGeneration.Value ||
                        networkRecoveryHealthGeneration != recoveryGeneration ||
                        !ReferenceEquals(networkRecovery, recoveryCoordinator) ||
                        networkUnavailableObserved ||
                        recoveryCancellation.IsCancellationRequested ||
                        !ReferenceEquals(torrentSession, recoverySession) ||
                        recoverySession.IsStreaming != true)
                        return;

                    switch (result.Outcome)
                    {
                        case NetworkRecoveryOutcome.Started:
                            State.SetRecoverableError(
                                PrototypePhase.RecoveringNetwork,
                                PrototypeErrorCode.NetworkUnavailable,
                                Localized(
                                    "NetworkRecoveryRefreshedStatus",
                                    "The internet connection is back; peer discovery was refreshed."));
                            break;

                        case NetworkRecoveryOutcome.Throttled:
                            State.SetRecoverableError(
                                PrototypePhase.RecoveringNetwork,
                                PrototypeErrorCode.NetworkUnavailable,
                                Localized(
                                    "NetworkRecoveryContinuingStatus",
                                    "The internet connection is back; peer discovery is still running."));
                            break;

                        case NetworkRecoveryOutcome.NotStreaming:
                            InvalidateNetworkRecovery(unavailableObserved: false);
                            State.TransitionTo(
                                PrototypePhase.Idle,
                                Localized("NetworkAvailableStatus", "The internet connection is available."));
                            break;

                        case NetworkRecoveryOutcome.Failed:
                            State.SetRecoverableError(
                                PrototypePhase.RecoveringNetwork,
                                PrototypeErrorCode.NetworkUnavailable,
                                Localized(
                                    "NetworkRecoveryFailedStatus",
                                    "The connection is back, but torrent peer discovery could not be refreshed."));
                            _ = AppendRuntimeDiagnosticAsync(
                                "Network peer refresh failed: " + (result.ErrorMessage ?? "unknown error"),
                                exception: null);
                            break;
                    }
                });
            }
            catch (OperationCanceledException) when (recoveryCancellation.IsCancellationRequested)
            {
            }
            catch (Exception exception)
            {
                try
                {
                    await Dispatcher.RunAsync(CoreDispatcherPriority.Normal, () =>
                    {
                        if ((recoveryGeneration is not null &&
                             recoveryGeneration.Value != networkRecoveryGeneration) ||
                            playbackCancellation?.IsCancellationRequested == true ||
                            State.Phase == PrototypePhase.Stopping ||
                            State.Phase == PrototypePhase.Faulted)
                        {
                            return;
                        }

                        State.SetRecoverableError(
                            PrototypePhase.RecoveringNetwork,
                            PrototypeErrorCode.NetworkUnavailable,
                            Localized(
                                "NetworkRecoveryFailedStatus",
                                "The connection is back, but torrent peer discovery could not be refreshed."));
                    });
                    await AppendRuntimeDiagnosticAsync("Network recovery failed", exception);
                }
                catch (Exception dispatchException)
                {
                    System.Diagnostics.Debug.WriteLine(dispatchException);
                }
            }
        }

        private async void DiagnosticsTimer_Tick(object? sender, object e)
        {
            if (diagnosticsTickActive)
                return;

            diagnosticsTickActive = true;
            try
            {
                // Capture identity before reading the counters: cache cleanup below
                // can await and retire this playback before the sample is published.
                PlaybackAttachmentHandle sampledHandle = playbackAttachmentHandle;
                TorrentSession? sampledSession = torrentSession;
                CancellationTokenSource? sampledPlayback = playbackCancellation;
                TorrentRuntimeSnapshot torrent = (State.ErrorCode == PrototypeErrorCode.PlaybackStartupTimeout
                    ? playbackStartupFailure
                    : null) ?? torrentSession?.GetRuntimeSnapshot()
                    ?? new TorrentRuntimeSnapshot(0, 0, 0, 0, 0, 0, activeCacheOptions.PayloadBytes, 0);
                UpdateTorrentWaitingStage(torrent);
                NetworkRecoveryHealth recoveryHealth =
                    networkRecoveryHealthGeneration == networkRecoveryGeneration
                        ? networkRecovery.Evaluate(
                            DateTimeOffset.UtcNow,
                            torrent.ConnectedPeers,
                            torrent.DownloadBytesPerSecond)
                        : NetworkRecoveryHealth.Inactive;
                if (recoveryHealth == NetworkRecoveryHealth.TimedOut)
                {
                    State.SetRecoverableError(
                        PrototypePhase.RecoveringNetwork,
                        PrototypeErrorCode.NoPeers,
                        Localized(
                            "NetworkRecoveryTimedOutStatus",
                            "The connection is back, but no usable torrent peers were found yet; retrying."));
                }
                else if (recoveryHealth == NetworkRecoveryHealth.Recovered &&
                         State.Phase == PrototypePhase.RecoveringNetwork &&
                         (State.ErrorCode == PrototypeErrorCode.NetworkUnavailable ||
                          State.ErrorCode == PrototypeErrorCode.NoPeers))
                {
                    NetworkRecoveryPlaybackTransition playbackState =
                        networkRecoveryPlaybackState.CompleteRecovery(
                            Localized(
                                "NetworkRecoverySucceededStatus",
                                "Torrent peers and download speed are available again."));
                    State.TransitionTo(playbackState.Phase, playbackState.Message);
                }

                // The session total walks every payload, metadata and log file.
                // Run that file-system walk off the UI thread on every tick.
                TorrentStorage? sampledStorage = torrentStorage;
                long sessionBytes = sampledStorage is null
                    ? 0
                    : await Task.Run(sampledStorage.GetCurrentSessionBytes);
                bool cacheExhausted = torrentSession?.IsCacheExhausted == true;

                if ((cacheExhausted ||
                     sessionBytes > activeCacheOptions.TotalBytes) &&
                    State.Phase != PrototypePhase.Stopping)
                    await HandleCacheExhaustionAsync(cacheExhausted);

                PlaybackTimelineSnapshot playbackTimeline =
                    playbackService.PlaybackTimeline;

                PlaybackDiagnosticObservation? observation = torrentSession is null
                    ? null
                    : playbackService.CaptureDiagnosticObservation();
                torrentSession?.UpdatePlaybackDiagnostics(
                    observation,
                    playbackService.ReadDiagnostics,
                    playbackService.TimelineDiagnostics);

                bool isCurrentTorrentSample = sampledHandle.IsValid &&
                    sampledHandle == playbackAttachmentHandle &&
                    ReferenceEquals(sampledSession, torrentSession) &&
                    ReferenceEquals(sampledPlayback, playbackCancellation) &&
                    IsTorrentStatisticsPlaybackActive();
                diagnostics.Publish(new DiagnosticSnapshot
                {
                    TorrentPlaybackHandle = isCurrentTorrentSample ? sampledHandle : default,
                    ReportedBufferedAheadSeconds = isCurrentTorrentSample
                        ? observation?.ReportedBufferedAheadSeconds : null,
                    TorrentContiguousBytes = isCurrentTorrentSample &&
                        observation?.TorrentBuffer is { HasCurrentRead: true } buffer
                            ? buffer.ContiguousBytes : null,
                    Phase = State.Phase,
                    DownloadBytesPerSecond = torrent.DownloadBytesPerSecond,
                    ConnectedPeers = torrent.ConnectedPeers,
                    KnownPeers = torrent.KnownPeers,
                    DataSendingPeers = torrent.DataSendingPeers,
                    DownloadProgressPercent = torrent.DownloadProgressPercent,
                    BufferProgressPercent = playbackService.BufferProgressPercent,
                    CacheBytes = torrent.CacheBytes,
                    CacheAllocatedBytes = torrent.CacheAllocatedBytes,
                    CacheVerifiedBytes = torrent.CacheVerifiedBytes,
                    CacheLimitBytes = torrent.CacheLimitBytes,
                    SessionStorageBytes = sessionBytes,
                    SessionStorageLimitBytes = activeCacheOptions.TotalBytes,
                    EvictedPieces = torrent.EvictedPieces,
                    RedownloadedPieces = torrent.RedownloadedPieces,
                    RejectedStaleMediaReads = torrent.RejectedStaleMediaReads,
                    RejectedStalePeerUploads = torrent.RejectedStalePeerUploads,
                    VideoDimensions = playbackService.VideoDimensions,
                    SessionDownloadedBytes = torrent.SessionDownloadedBytes,
                    PlaybackPosition = playbackTimeline.Position,
                    PlaybackDuration = playbackTimeline.Duration,
                    MetadataDiscovery = torrentSession?.MetadataDiscoveryReport ?? string.Empty,
                    Status = State.StatusMessage,
                    ErrorCode = State.ErrorCode,
                });
            }
            catch (Exception exception)
            {
                State.SetError(
                    PrototypeErrorCode.StorageFailure,
                    Localized(
                        "TorrentStorageFailureStatus",
                        "Torrent cache status could not be read or stopped safely."));
                await AppendRuntimeDiagnosticAsync("Torrent diagnostics storage check failed", exception);
            }
            finally
            {
                diagnosticsTickActive = false;
            }
        }

        private async Task HandleCacheExhaustionAsync(bool payloadExhausted)
        {
            if (cacheExhaustionCleanupStarted)
                return;

            cacheExhaustionCleanupStarted = true;
            Exception? cleanupFailure =
                await CleanupPlaybackAndStreamingAsync();
            HidePlayerSurfaceAndRestoreFocus();
            torrentStartActive = false;
            State.SetError(
                PrototypeErrorCode.CacheExhausted,
                payloadExhausted
                    ? string.Format(
                        CultureInfo.CurrentUICulture,
                        Localized(
                            "TorrentPayloadCacheExhaustedFormat",
                            "The {0} MiB torrent cache is full and no safe unpinned item can be evicted."),
                        activeCacheOptions.PayloadBytes / (1024 * 1024))
                    : Localized(
                        "TorrentSessionStorageExceededStatus",
                        "Streaming stopped because the torrent session storage limit was reached."));
            if (cleanupFailure is not null)
                await AppendRuntimeDiagnosticAsync("Cache exhaustion cleanup failed", cleanupFailure);
        }

        private void Diagnostics_SnapshotAvailable(object? sender, DiagnosticSnapshot snapshot)
        {
            bool hadRetainedWarningAtSnapshotStart = diagnostics.RetainedWarning is not null;
            ErrorDetailsSnapshot? details = errorDetailsCapture.Observe(
                State.Phase,
                State.ErrorCode,
                State.StatusMessage,
                snapshot,
                DateTimeOffset.Now);
            bool hasDetails = details is not null && !errorDetailsCapture.IsDismissed;
            ErrorDetailsButton.Visibility = hasDetails ? Visibility.Visible : Visibility.Collapsed;
            ErrorDetailsButton.IsEnabled = hasDetails;
            if (!hasDetails && errorDetailsOverlayOpen)
            {
                CloseErrorDetailsOverlay(restoreFocus: false);
                FocusSafeStartingControl();
            }

            ReconcileRetainedFocusWarning(hadRetainedWarningAtSnapshotStart);
            string accessibleDiagnosticStatus =
                snapshot.ErrorCode == PrototypeErrorCode.None
                    ? diagnostics.RetainedWarning ?? State.StatusMessage
                    : snapshot.Status;
            Windows.UI.Xaml.Automation.AutomationProperties.SetHelpText(
                ErrorDetailsButton,
                accessibleDiagnosticStatus);
        }

        private void ErrorDetailsButton_Click(object sender, RoutedEventArgs e) =>
            OpenErrorDetailsOverlay();

        private void CloseErrorDetailsButton_Click(object sender, RoutedEventArgs e) =>
            CloseErrorDetailsOverlay(restoreFocus: true);

        private void OpenErrorDetailsOverlay()
        {
            ErrorDetailsSnapshot? details = errorDetailsCapture.Current;
            if (details is null)
                return;

            ErrorDetailsText.Text = ErrorDetailsFormatter.Format(
                details,
                new ErrorDetailsLabels(
                    Localized("ErrorDetailsErrorLabel", "Error"),
                    Localized("ErrorDetailsStatusLabel", "Status"),
                    Localized("ErrorDetailsMessageLabel", "Message"),
                    Localized("ErrorDetailsDownloadsLabel", "Downloads"),
                    Localized("ErrorDetailsPeersLabel", "Peers"),
                    Localized("ErrorDetailsBufferedLabel", "Buffered"),
                    Localized("ErrorDetailsDownloadedLabel", "Downloaded"),
                    Localized("ErrorDetailsCacheSizeLabel", "Cache size"),
                    Localized("ErrorDetailsSessionsLabel", "Sessions")));
            PushShellOverlay(Navigation.ShellNavigationDestination.ErrorOverlay);
            errorDetailsOverlayOpen = true;
            ErrorDetailsOverlay.Visibility = Visibility.Visible;
            TryFocusControl(CloseErrorDetailsButton);
        }

        private void CloseErrorDetailsOverlay(bool restoreFocus)
        {
            string? focusRestoreKey = PopShellOverlay(
                Navigation.ShellNavigationDestination.ErrorOverlay);
            errorDetailsOverlayOpen = false;
            ErrorDetailsOverlay.Visibility = Visibility.Collapsed;
            if (restoreFocus && ErrorDetailsButton.Visibility == Visibility.Visible)
            {
                if (string.IsNullOrWhiteSpace(focusRestoreKey))
                    TryFocusControl(ErrorDetailsButton);
                else
                    RestoreShellFocus(focusRestoreKey);
            }
            else if (restoreFocus)
                RestoreShellFocus(focusRestoreKey);
        }

        // Error details belongs to the page where playback failed. Leaving that
        // page, or starting another playback, hides it until the next error.
        private void DismissErrorDetails()
        {
            errorDetailsCapture.Dismiss();
            ErrorDetailsButton.Visibility = Visibility.Collapsed;
            ErrorDetailsButton.IsEnabled = false;
        }

        private void State_PropertyChanged(
            object? sender,
            System.ComponentModel.PropertyChangedEventArgs e)
        {
            // A new error, or the end of one, brings Error details back. The
            // fresh capture also covers a retry that fails again, with the
            // same message, before the next diagnostics tick.
            if (e.PropertyName == nameof(PrototypeState.ErrorCode))
                errorDetailsCapture.Clear();
        }

        private void MediaDetailsOverlay_VisibilityChanged(
            DependencyObject sender,
            DependencyProperty property)
        {
            // Opening or closing media details leaves the page with the error.
            DismissErrorDetails();
            ApplyPlaybackRecoveryActionsLayout();
        }

        private void PlayerSurface_VisibilityChanged(
            DependencyObject sender,
            DependencyProperty property)
        {
            // Showing the player starts another playback. Hiding it after a
            // failure returns to the page the error belongs to.
            if (PlayerSurface.Visibility == Visibility.Visible)
                DismissErrorDetails();
            ApplyPlaybackRecoveryActionsLayout();
        }

        private void ApplyPlaybackRecoveryActionsLayout()
        {
            if (shellLayout is null)
                return;

            bool detailsPage = MediaDetailsOverlay.Visibility == Visibility.Visible &&
                PlayerSurface.Visibility != Visibility.Visible;
            Thickness header = MediaDetailsHeaderActions.Margin;
            ShellInsets placement = PlaybackRecoveryActionsPlacement.Resolve(
                shellLayout,
                detailsPage
                    ? new ShellInsets(header.Left, header.Top, header.Right, header.Bottom)
                    : null,
                detailsPage ? null : SearchErrorDetailsSlotBounds());
            Thickness margin = ToThickness(placement);
            // Layout passes re-run this; an unchanged margin must not start another.
            if (!PlaybackRecoveryActions.Margin.Equals(margin))
                PlaybackRecoveryActions.Margin = margin;
        }

        // While Retry or Error details shows, the Search header keeps room for
        // the button right after Retry and wraps its localized labels around it.
        private void SearchRecoveryActions_VisibilityChanged(
            DependencyObject sender,
            DependencyProperty property)
        {
            SearchErrorDetailsSlot.Visibility =
                SearchRetryButton.Visibility == Visibility.Visible ||
                ErrorDetailsButton.Visibility == Visibility.Visible
                    ? Visibility.Visible
                    : Visibility.Collapsed;
            // Retry reserved the room on failure, so Error details can take it
            // before its first frame.
            ApplyPlaybackRecoveryActionsLayout();
        }

        // Also catches title, status and Retry changes that move the reserved
        // room without resizing the actions.
        private void PlaybackRecoveryActions_LayoutUpdated(object? sender, object e)
        {
            if (ErrorDetailsButton.Visibility == Visibility.Visible)
                ApplyPlaybackRecoveryActionsLayout();
        }

        private LayoutRect? SearchErrorDetailsSlotBounds()
        {
            if (SearchResultsView.Visibility != Visibility.Visible ||
                PlayerSurface.Visibility == Visibility.Visible ||
                SearchErrorDetailsSlot.Visibility != Visibility.Visible ||
                SearchErrorDetailsSlot.ActualWidth <= 0)
            {
                return null;
            }

            Windows.Foundation.Rect slot = SearchErrorDetailsSlot
                .TransformToVisual(ApplicationShell)
                .TransformBounds(new Windows.Foundation.Rect(
                    0,
                    0,
                    SearchErrorDetailsSlot.ActualWidth,
                    SearchErrorDetailsSlot.ActualHeight));
            // The actions panel also holds the button's own margin.
            Thickness button = ErrorDetailsButton.Margin;
            return new LayoutRect(
                slot.X - button.Left,
                slot.Y - button.Top,
                slot.Width + button.Left + button.Right,
                slot.Height + button.Top + button.Bottom);
        }

        private void FocusSafeStartingControl()
        {
            if (TryFocusControl(HomeNavButton))
                return;

            if (TryFocusControl(PlayerElement))
                return;

            if (!IsLoaded || IsShutdownPending())
                return;

            diagnostics.RetainWarning(FocusRefusalWarning);
        }

        private bool TryFocusControl(Control control)
        {
            if (!control.IsEnabled || control.Visibility != Visibility.Visible)
                return false;

            bool focusAccepted = control.Focus(FocusState.Programmatic);
            if (focusAccepted)
                diagnostics.ClearRetainedWarning();

            return focusAccepted;
        }

        private void ReconcileRetainedFocusWarning(bool hadRetainedWarningAtSnapshotStart)
        {
            bool hasWarning = diagnostics.RetainedWarning is not null;
            Control? focusedControl = FocusManager.GetFocusedElement() as Control;
            bool isWithinPage = focusedControl is not null &&
                IsDescendantOf(focusedControl, this);
            bool isInErrorOverlay = focusedControl is not null &&
                IsDescendantOf(focusedControl, ErrorDetailsOverlay);

            var observation = new FocusWarningObservation(
                HasRetainedWarning: hasWarning,
                WasRetainedWarningPresentAtSnapshotStart: hadRetainedWarningAtSnapshotStart,
                IsPageLoaded: IsLoaded,
                IsShutdownPending: IsShutdownPending(),
                HasFocusedControl: focusedControl is not null,
                IsWithinPage: isWithinPage,
                IsEnabled: focusedControl?.IsEnabled == true,
                HasFocus: focusedControl?.FocusState != FocusState.Unfocused,
                IsEffectivelyVisible: focusedControl is not null &&
                    IsEffectivelyVisibleWithin(focusedControl, this),
                IsInClosedOverlay: !errorDetailsOverlayOpen && isInErrorOverlay);

            if (FocusWarningReconciliationPolicy.ShouldClear(observation))
                diagnostics.ClearRetainedWarning();
        }

        private void MainPage_GettingFocus(object sender, GettingFocusEventArgs args)
        {
            DependencyObject? activeSurface;
            Control safeFocusTarget;
            if (ErrorDetailsOverlay.Visibility == Visibility.Visible)
            {
                activeSurface = ErrorDetailsOverlay;
                safeFocusTarget = CloseErrorDetailsButton;
            }
            else if (PlayerSurface.Visibility == Visibility.Visible)
            {
                activeSurface = PlayerSurface;
                safeFocusTarget = PlayerControlsOverlay.Visibility == Visibility.Visible
                    ? GetPlayerRestoreFocusControl()
                    : PlayerElement;
            }
            else if (MediaDetailsOverlay.Visibility == Visibility.Visible)
            {
                activeSurface = MediaDetailsOverlay;
                safeFocusTarget = MediaDetailsBackButton;
            }
            else
            {
                return;
            }

            DependencyObject? newFocusedElement = args.NewFocusedElement;
            if (IsDescendantOf(newFocusedElement, activeSurface))
                return;

            // Media details shows Error details in its header band, so it is
            // part of that page.
            if (ReferenceEquals(activeSurface, MediaDetailsOverlay) &&
                IsDescendantOf(newFocusedElement, PlaybackRecoveryActions))
            {
                return;
            }

            args.TrySetNewFocusedElement(safeFocusTarget);
        }

        private static bool IsDescendantOf(DependencyObject? element, DependencyObject ancestor)
        {
            for (DependencyObject? current = element;
                 current is not null;
                 current = VisualTreeHelper.GetParent(current))
            {
                if (ReferenceEquals(current, ancestor))
                    return true;
            }

            return false;
        }

        private static bool IsEffectivelyVisibleWithin(
            DependencyObject element,
            DependencyObject pageAncestor)
        {
            for (DependencyObject? current = element;
                 current is not null;
                 current = VisualTreeHelper.GetParent(current))
            {
                if (current is UIElement currentElement &&
                    currentElement.Visibility != Visibility.Visible)
                {
                    return false;
                }

                if (ReferenceEquals(current, pageAncestor))
                    return true;
            }

            return false;
        }

        public Task ShutdownAsync()
        {
            // A shutdown while hidden is a background release; see MainPage.Lifecycle.cs.
            if (backgroundState.IsInBackground)
                backgroundState.BeginRelease();
            return shutdownOperation.RunAsync(ShutdownCoreAsync);
        }

        private async Task ShutdownCoreAsync()
        {
            // Before playback cleanup detaches an idle element player without
            // disposing it, which would leave its media session behind.
            ReleaseIdleMediaSession("shutdown");
            bool playbackWasActive =
                playbackService.HasActivePlayback || playbackCancellation is not null;
            RetirePlayerStarts();
            // A suspend neither waits for a source still opening nor holds
            // the next play back on it: its addon may ignore the token, and
            // its late end leaves a later source alone.
            sourceSelection.Retire();
            sourceSelectionTask = null;
            sourceTorrentOpening = false;
            PlayerTorrentStageText.Visibility = Visibility.Collapsed;
            PersistPlaybackProgressForShutdown();
            CloseErrorDetailsOverlay(restoreFocus: false);
            CloseMediaDetailsOverlay(restoreFocus: false);
            ErrorDetailsButton.Visibility = Visibility.Collapsed;
            ErrorDetailsButton.IsEnabled = false;
            errorDetailsCapture.Clear();
            diagnostics.ClearRetainedWarning();
            HidePlayerSurface();
            playbackAttachmentHandle = default;
            CancellationTokenSource? playback = TakePlaybackCancellation();
            CancellationTokenSource? subtitles =
                Interlocked.Exchange(ref subtitleLoadCancellation, null);
            Task? pendingSubtitles = Interlocked.Exchange(ref subtitleLoadTask, null);
            CancellationTokenSource? metadata = TakeMetadataCancellation();
            CancellationTokenSource? recovery =
                RetireNetworkRecovery(unavailableObserved: false);
            CancellationTokenSource? initialization;
            Task? pendingInitialization;
            lock (lifetimeGate)
            {
                initialization = initializationCancellation;
                initializationCancellation = null;
                pendingInitialization = initializationCompletion?.Task;
                initializationCompletion = null;
            }

            diagnosticsTimer.Stop();
            NetworkInformation.NetworkStatusChanged -= NetworkInformation_NetworkStatusChanged;
            var cleanup = new TorrentShutdownCleanupResult<TorrentSession, TorrentStorage>(
                torrentSession,
                torrentStorage,
                null);
            Exception? cleanupError =
                await MainPageCleanupCoordinator.CleanupAsync(
                    () => CancellationSourceCleanup.CancelAsync(playback),
                    () => CancellationSourceCleanup.CancelAsync(subtitles),
                    () => CancellationSourceCleanup.CancelAsync(metadata),
                    () => CancellationSourceCleanup.CancelAsync(recovery),
                    () => CancellationSourceCleanup.CancelAsync(initialization),
                    pendingInitialization is null ? null : () => pendingInitialization,
                    () => AwaitBackgroundTaskAsync(pendingSubtitles),
                    () => playbackService.StopAsync(),
                    async () =>
                    {
                        cleanup = await TorrentShutdownCoordinator.CleanupAsync(
                            torrentSession,
                            torrentStorage,
                            session => session.DisposeAsync().AsTask(),
                            storage => storage.DisposeAsync().AsTask());
                        if (cleanup.Error is not null)
                            throw cleanup.Error;
                    },
                    () => CancellationSourceCleanup.DisposeAsync(recovery),
                    () => CancellationSourceCleanup.DisposeAsync(metadata),
                    () => CancellationSourceCleanup.DisposeAsync(subtitles),
                    () => CancellationSourceCleanup.DisposeAsync(playback),
                    () => CancellationSourceCleanup.DisposeAsync(initialization));
            cleanup = cleanup with { Error = cleanupError };
            torrentSession = cleanup.RetainedSession;
            torrentStorage = cleanup.RetainedStorage;
            if (torrentStorage is null)
                cacheFolder = null;
            cacheExhaustionCleanupStarted = false;
            torrentStartActive = false;
            initialized = torrentSession is not null || torrentStorage is not null;

            if (cleanup.Error is not null)
            {
                State.SetError(
                    PrototypeErrorCode.StorageFailure,
                    Localized(
                        "TorrentCleanupFailedStatus",
                        "Temporary torrent resources could not be cleaned up safely."));
                await AppendRuntimeDiagnosticAsync("Torrent shutdown cleanup failed", cleanup.Error);
            }

            // Every suspend stops playback now; say so as B does, instead of
            // leaving "Playing direct HTTP stream." on the page (QA 450).
            if (playbackWasActive)
            {
                SearchResultsStatusText.Text = Localized(
                    "PlaybackStopped",
                    "Playback stopped.");
            }

            if (backgroundState.IsInBackground)
                TrimMemoryForBackground();
        }

        private async void MainPage_Unloaded(object sender, RoutedEventArgs e)
        {
            ShutdownSubtitleOverlay();
            ShutdownResponsiveLayout();
            GettingFocus -= MainPage_GettingFocus;
            ShutdownShellController();
            UnregisterBackNavigation();
            try
            {
                await ShutdownAsync();
            }
            catch (Exception error)
            {
                System.Diagnostics.Debug.WriteLine(error);
                State.SetError(
                    PrototypeErrorCode.StorageFailure,
                    Localized(
                        "ApplicationCleanupFailedStatus",
                        "Application resources could not be cleaned up safely."));
                await AppendRuntimeDiagnosticAsync("Application unload cleanup failed", error);
            }
        }
    }
}
