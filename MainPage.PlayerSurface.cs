using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Stremio.Playback;
using Stremio.State;
using Windows.UI.Core;
using Windows.UI.ViewManagement;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Controls.Primitives;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Media;

namespace Stremio
{
    public sealed partial class MainPage
    {
        private static readonly TimeSpan PlayerControlsAutoHideDelay =
            TimeSpan.FromSeconds(3);
        private bool updatingPlayerControls;
        private PlaybackVideoScaleMode videoScaleMode;
        private bool playerCloseActive;
        // Bumped by every close and shutdown (RetirePlayerStarts), so a
        // startup that fails after it stopped leaves the "Playback stopped."
        // state alone.
        private int playerStopGeneration;
        private DispatcherTimer? playerControlsAutoHideTimer;
        private int openPlayerMenuCount;
        private Windows.Foundation.Point? lastPlayerPointerPosition;

        private void ShowPlayerSurface()
        {
            bool wasVisible = PlayerSurface.Visibility == Visibility.Visible;
            PlayerElement.Visibility = Visibility.Visible;
            PlayerSurface.Visibility = Visibility.Visible;
            if (!wasVisible)
            {
                openPlayerMenuCount = 0;
                lastPlayerPointerPosition = null;
                playerNavigation.Reset();
            }
            ShowPlayerControls();
            PlayerSurface.UpdateLayout();
            UpdatePlayerControls();
            if (!wasVisible)
            {
                _ = Dispatcher.RunAsync(CoreDispatcherPriority.Normal, () =>
                {
                    if (PlayerSurface.Visibility == Visibility.Visible &&
                        PlayerControlsOverlay.Visibility == Visibility.Visible)
                        TryRevealPlayerControlsForController();
                });
            }
        }

        private void PlaybackService_PlaybackStateChanged(object? sender, EventArgs e)
        {
            UpdatePlayerControls();
            UpdatePlayerControlsVisibilityForPlaybackState();
            RefreshPlayerTrackStatus();
        }

        private void HidePlayerSurface()
        {
            ClosePlaybackStatisticsMenu();
            StopPlayerControlsAutoHide();
            HidePlayerTrackStatus();
            PlayerControlsOverlay.Visibility = Visibility.Collapsed;
            openPlayerMenuCount = 0;
            lastPlayerPointerPosition = null;
            PlayerSurface.Visibility = Visibility.Collapsed;
            if (ApplicationView.GetForCurrentView().IsFullScreenMode)
                ApplicationView.GetForCurrentView().ExitFullScreenMode();
        }

        private void HidePlayerSurfaceAndRestoreFocus()
        {
            HidePlayerSurface();
            if (mediaDetailsOverlayOpen)
            {
                ApplyStreamProviderFilter();
                RestoreShellFocus(nameof(OfficialStreamsList));
            }
            else
                RestoreShellFocus(DefaultFocusKey(currentShellView));
        }

        private async void PlayerBackButton_Click(object sender, RoutedEventArgs e) =>
            await ClosePlayerSurfaceAsync();

        private bool TryCancelOpeningSource()
        {
            if (sourceSelectionTask is not { IsCompleted: false })
                return false;
            _ = ClosePlayerSurfaceAsync();
            return true;
        }

        private async Task ClosePlayerSurfaceAsync()
        {
            if (playerCloseActive)
                return;

            playerCloseActive = true;
            try
            {
                // Back can arrive before a playback cancellation source exists.
                // Retire the next episode's transition and the source/metadata
                // operation too, so none can reopen the player after focus
                // has returned to the source list.
                RetirePlayerStarts();
                metadataCancellation?.Cancel();
                Task? opening = sourceSelectionTask;
                State.TransitionTo(PrototypePhase.Stopping, State.StatusMessage);
                SearchResultsStatusText.Text = Localized(
                    "PlaybackStopped",
                    "Playback stopped.");
                HidePlayerSurfaceAndRestoreFocus();

                if (opening is not null)
                {
                    try { await opening; }
                    catch (Exception error)
                    {
                        System.Diagnostics.Debug.WriteLine(error);
                    }
                }

                Exception? cleanupError = await CleanupPlaybackAndStreamingAsync();
                ClearContentPlaybackContext();
                if (cleanupError is not null)
                    await AppendRuntimeDiagnosticAsync("Player close cleanup failed", cleanupError);
                State.TransitionTo(
                    PrototypePhase.Idle,
                    Localized("PlaybackStopped", "Playback stopped."));
            }
            finally
            {
                playerCloseActive = false;
            }
        }

        // Close and shutdown end every start of the player still waiting on
        // an addon or the network: the stop generation moves on, the next
        // episode's transition is retired and a source still opening is
        // cancelled, so an answer that ignores its token cannot open the
        // player either. Close then waits for that source to end; shutdown
        // lets it go (ShutdownCoreAsync).
        private void RetirePlayerStarts()
        {
            playerStopGeneration++;
            nextEpisodeStart.Retire();
            sourceSelection.Cancel();
        }

        private void PlayerFullscreenButton_Click(object sender, RoutedEventArgs e)
        {
            ApplicationView view = ApplicationView.GetForCurrentView();
            if (view.IsFullScreenMode)
                view.ExitFullScreenMode();
            else
                view.TryEnterFullScreenMode();
            UpdatePlayerControls();
        }

        private bool TryExitPlaybackFullScreen()
        {
            bool exited = false;
            if (PlayerElement.IsFullWindow)
            {
                PlayerElement.IsFullWindow = false;
                exited = true;
            }

            ApplicationView view = ApplicationView.GetForCurrentView();
            if (view.IsFullScreenMode)
            {
                view.ExitFullScreenMode();
                exited = true;
            }

            return exited;
        }

        private void PlayerPlayPauseButton_Click(object sender, RoutedEventArgs e)
        {
            playbackService.TryTogglePlayPause();
            UpdatePlayerControls();
        }

        private void PlayerRestartButton_Click(object sender, RoutedEventArgs e)
        {
            playbackService.TrySeek(TimeSpan.Zero);
            ShowPlayerControls();
            UpdatePlayerControls();
        }

        private void PlayerMuteButton_Click(object sender, RoutedEventArgs e)
        {
            playbackService.TryToggleMute();
            UpdatePlayerControls();
        }

        private void PlayerTimelineSlider_ValueChanged(
            object sender,
            RangeBaseValueChangedEventArgs e)
        {
            if (updatingPlayerControls || !playbackService.HasActivePlayback)
                return;
            TimeSpan duration = playbackService.PlaybackTimeline.Duration ?? TimeSpan.Zero;
            if (duration <= TimeSpan.Zero)
                return;
            double fraction = Math.Clamp(e.NewValue / 100d, 0, 1);
            playbackService.TrySeek(TimeSpan.FromTicks((long)(duration.Ticks * fraction)));
        }

        private void PlayerVolumeSlider_ValueChanged(
            object sender,
            RangeBaseValueChangedEventArgs e)
        {
            // ValueChanged is raised while InitializeComponent assigns the XAML
            // default, before MainPage has constructed PlaybackService.
            if (playbackService is null ||
                updatingPlayerControls ||
                !playbackService.HasActivePlayback)
                return;
            double delta = (e.NewValue - playbackService.VolumePercent) / 100d;
            if (Math.Abs(delta) > 0.001)
                playbackService.TryAdjustVolume(delta);
        }

        private void PlayerSpeedButton_Click(object sender, RoutedEventArgs e) =>
            ShowPlaybackSpeedMenu();

        private void PlayerSubtitleButton_Click(object sender, RoutedEventArgs e) =>
            ShowSubtitleTrackMenu();

        private void PlayerAudioButton_Click(object sender, RoutedEventArgs e) =>
            ShowAudioTrackMenu();

        private void PlayerScaleButton_Click(object sender, RoutedEventArgs e)
        {
            CycleVideoScale();
            UpdatePlayerControls();
        }

        private void PlayerMoreButton_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not FrameworkElement anchor)
                return;

            MenuFlyout flyout = RentPlayerMenu(ShellFlyout.PlayerMore);
            var info = new MenuFlyoutItem { Text = Localized("PlaybackInfo", "Playback info") };
            info.Click += (_, _) => ShowPlaybackInfoMenu();
            flyout.Items.Add(info);
            var statistics = new MenuFlyoutItem { Text = Localized("Statistics", "Statistics") };
            statistics.Click += (_, _) => ShowPlaybackStatisticsMenu();
            flyout.Items.Add(statistics);
            var subtitles = new MenuFlyoutItem
            {
                Text = Localized("ToggleSubtitles", "Toggle subtitles"),
            };
            subtitles.Click += (_, _) =>
            {
                playbackService.TryToggleSubtitles();
                UpdatePlayerControls();
            };
            flyout.Items.Add(subtitles);
            ShowPlayerMenu(flyout, anchor);
        }

        private void PlayerSurface_PointerMoved(object sender, PointerRoutedEventArgs e)
        {
            if (!IsPointerInputActive())
                return;

            Windows.Foundation.Point position =
                e.GetCurrentPoint(PlayerSurface).Position;
            Windows.Foundation.Point? previousPosition = lastPlayerPointerPosition;
            if (!PlaybackControlsVisibilityPolicy.IsMeaningfulPointerMovement(
                    hasPreviousPosition: previousPosition.HasValue,
                    previousX: previousPosition?.X ?? 0,
                    previousY: previousPosition?.Y ?? 0,
                    currentX: position.X,
                    currentY: position.Y))
            {
                return;
            }

            lastPlayerPointerPosition = position;
            ShowPlayerControls();
        }

        private void PlayerSurface_PointerPressed(object sender, PointerRoutedEventArgs e)
        {
            if (IsPointerInputActive())
                ShowPlayerControls();
        }

        private void PlayerControlsAutoHideTimer_Tick(object? sender, object e)
        {
            StopPlayerControlsAutoHide();
            if (!CanAutoHidePlayerControls())
                return;

            if (IsDescendantOf(
                    FocusManager.GetFocusedElement() as DependencyObject,
                    PlayerControlsOverlay))
            {
                TryFocusControl(PlayerElement);
            }

            PlayerControlsOverlay.Visibility = Visibility.Collapsed;
        }

        private void ShowPlayerControls()
        {
            if (PlayerSurface.Visibility != Visibility.Visible)
                return;

            PlayerControlsOverlay.Visibility = Visibility.Visible;
            SchedulePlayerControlsAutoHide();
        }

        private void UpdatePlayerControlsVisibilityForPlaybackState()
        {
            if (PlayerSurface.Visibility != Visibility.Visible)
                return;

            if (!IsPlayerTransportActive())
            {
                ShowPlayerControls();
                return;
            }

            if (PlayerControlsOverlay.Visibility == Visibility.Visible)
                SchedulePlayerControlsAutoHide();
        }

        private void SchedulePlayerControlsAutoHide()
        {
            StopPlayerControlsAutoHide();
            if (CanAutoHidePlayerControls())
                playerControlsAutoHideTimer?.Start();
        }

        private void StopPlayerControlsAutoHide() =>
            playerControlsAutoHideTimer?.Stop();

        private bool CanAutoHidePlayerControls() =>
            PlaybackControlsVisibilityPolicy.CanAutoHide(
                isPlayerVisible: PlayerSurface.Visibility == Visibility.Visible,
                isPlaybackActive: IsPlayerTransportActive(),
                hasOpenMenu: openPlayerMenuCount > 0 || nextVideoPopupOpen || subtitleAppearanceDialogOpen,
                isControlEngaged: PlayerTimelineSlider.IsFocusEngaged || PlayerVolumeSlider.IsFocusEngaged);

        private bool IsPlayerTransportActive() => playbackService.IsPlaying;

        // Player menus are retained and reused (MainPage.Flyouts.cs), so their
        // open-menu bookkeeping is attached once per flyout, not per show.
        private MenuFlyout RentPlayerMenu(ShellFlyout kind) =>
            RentMenuFlyout(kind, AttachPlayerMenuLifetime);

        private void AttachPlayerMenuLifetime(MenuFlyout flyout)
        {
            bool isOpen = false;
            flyout.Opened += (_, _) =>
            {
                if (!isOpen)
                {
                    isOpen = true;
                    openPlayerMenuCount++;
                }
                ShowPlayerControls();
            };
            flyout.Closed += (_, _) =>
            {
                if (isOpen)
                {
                    isOpen = false;
                    openPlayerMenuCount = Math.Max(0, openPlayerMenuCount - 1);
                }
                ShowPlayerControls();
            };
        }

        private void ShowPlayerMenu(MenuFlyout flyout, FrameworkElement anchor)
        {
            // A reused menu keeps the placement of its last show.
            if (shellLayout?.IsTelevision == true)
                flyout.Placement = FlyoutPlacementMode.Top;
            else
                flyout.ClearValue(FlyoutBase.PlacementProperty);

            StopPlayerControlsAutoHide();
            flyout.ShowAt(anchor);
        }

        private void UpdatePlayerControls()
        {
            if (PlayerSurface.Visibility != Visibility.Visible)
                return;

            PlaybackTimelineSnapshot timeline = playbackService.RefreshPlaybackTimeline();
            TimeSpan duration = timeline.Duration ?? TimeSpan.Zero;
            updatingPlayerControls = true;
            try
            {
                PlayerPositionText.Text = FormatPlayerTime(timeline.Position);
                PlayerDurationText.Text = duration > TimeSpan.Zero
                    ? FormatPlayerTime(duration)
                    : "--:--";
                PlayerTimelineSlider.Value = duration > TimeSpan.Zero
                    ? Math.Clamp(timeline.Position.TotalMilliseconds /
                        duration.TotalMilliseconds * 100d, 0, 100)
                    : 0;
                PlayerVolumeSlider.Value = playbackService.VolumePercent;
                PlayerPlayIcon.Visibility = playbackService.IsPlaying
                    ? Visibility.Collapsed
                    : Visibility.Visible;
                PlayerPauseIcon.Visibility = playbackService.IsPlaying
                    ? Visibility.Visible
                    : Visibility.Collapsed;
                PlayerVolumeIcon.Visibility = playbackService.IsMuted
                    ? Visibility.Collapsed
                    : Visibility.Visible;
                PlayerMutedIcon.Visibility = playbackService.IsMuted
                    ? Visibility.Visible
                    : Visibility.Collapsed;
                PlayerSpeedText.Text = $"{playbackService.PlaybackRate:0.##}×";
                bool isFullScreen = PlayerElement.IsFullWindow ||
                    ApplicationView.GetForCurrentView().IsFullScreenMode;
                PlayerEnterFullscreenIcon.Visibility = isFullScreen
                    ? Visibility.Collapsed
                    : Visibility.Visible;
                PlayerExitFullscreenIcon.Visibility = isFullScreen
                    ? Visibility.Visible
                    : Visibility.Collapsed;
                bool waitingForPlayer = !playbackService.HasActivePlayback &&
                    State.Phase is PrototypePhase.ResolvingMetadata or PrototypePhase.Buffering;
                PlayerLoadingLogo.Visibility = playbackService.IsBuffering || waitingForPlayer
                    ? Visibility.Visible
                    : Visibility.Collapsed;
                // Keep seek/buffering status clear of captions on the video.
                // Before native playback opens, retain the label below the logo.
                PlayerTorrentStageText.Margin = playbackService.HasActivePlayback
                    ? new Thickness(32, 0, 32, 240)
                    : new Thickness(32, 240, 32, 0);
            }
            finally
            {
                updatingPlayerControls = false;
            }
        }

        private static string FormatPlayerTime(TimeSpan value) =>
            value.TotalHours >= 1
                ? value.ToString(@"h\:mm\:ss", CultureInfo.InvariantCulture)
                : value.ToString(@"m\:ss", CultureInfo.InvariantCulture);

        private void ShowSubtitleTrackMenu()
        {
            PlaybackAttachmentHandle attachmentHandle = playbackAttachmentHandle;
            // The same list LB walks; a loaded candidate is listed once.
            IReadOnlyList<PlaybackSubtitleMenuEntry> entries =
                playbackService.GetSubtitleMenu(attachmentHandle);
            MenuFlyout flyout = RentPlayerMenu(ShellFlyout.PlayerSubtitles);
            var off = new ToggleMenuFlyoutItem
            {
                Text = Localized("Off", "Off"),
                IsChecked = entries.All(entry => !entry.IsSelected),
            };
            off.Click += (_, _) =>
            {
                CancelSubtitleCycle();
                SelectSubtitleTrackFromList(attachmentHandle, null);
            };
            flyout.Items.Add(off);
            for (int entryIndex = 0; entryIndex < entries.Count; entryIndex++)
            {
                PlaybackSubtitleMenuEntry entry = entries[entryIndex];
                if (entryIndex > 0 && entries[entryIndex - 1].IsCandidate && !entry.IsCandidate)
                    flyout.Items.Add(new MenuFlyoutSeparator());
                var item = new ToggleMenuFlyoutItem
                {
                    Text = FormatSubtitleMenuEntryLabel(entry),
                    IsChecked = entry.IsSelected,
                };
                if (entry.Candidate is { } candidate)
                {
                    string candidateId = candidate.Id;
                    item.Click += async (_, _) =>
                    {
                        CancelSubtitleCycle();
                        await SelectSubtitleCandidateFromMenuAsync(
                            attachmentHandle,
                            candidateId);
                    };
                }
                else
                {
                    int index = entry.TrackIndex;
                    item.Click += (_, _) =>
                    {
                        CancelSubtitleCycle();
                        SelectSubtitleTrackFromList(attachmentHandle, index);
                    };
                }
                flyout.Items.Add(item);
            }
            if (entries.Count == 0)
            {
                flyout.Items.Add(new MenuFlyoutItem
                {
                    Text = Localized("NoSubtitleTracks", "No subtitle tracks"),
                    IsEnabled = false,
                });
            }
            flyout.Items.Add(new MenuFlyoutSeparator());
            var appearance = new MenuFlyoutItem
            {
                Text = Localized("SubtitleAppearanceTitle", "Subtitle appearance"),
            };
            appearance.Click += async (_, _) => await ShowSubtitleAppearanceAsync();
            flyout.Items.Add(appearance);
            ShowPlayerMenu(flyout, PlayerSubtitleButton);
        }

        private async Task SelectSubtitleCandidateFromMenuAsync(
            PlaybackAttachmentHandle handle,
            string candidateId)
        {
            try
            {
                PlaybackSubtitleSelectionResult result =
                    await playbackService.SelectSubtitleCandidateAsync(
                        handle,
                        candidateId);
                if (result is PlaybackSubtitleSelectionResult.Unavailable or
                    PlaybackSubtitleSelectionResult.NotFound)
                {
                    System.Diagnostics.Debug.WriteLine(
                        $"Subtitle candidate could not be selected: {result}");
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception exception)
            {
                await AppendRuntimeDiagnosticAsync(
                    "Lazy subtitle selection failed",
                    exception);
            }
        }

        private void ShowAudioTrackMenu()
        {
            IReadOnlyList<PlaybackTrackOption> tracks =
                playbackService.GetAudioTrackOptions();
            MenuFlyout flyout = RentPlayerMenu(ShellFlyout.PlayerAudio);
            foreach (PlaybackTrackOption track in tracks)
            {
                int index = track.Index;
                var item = new ToggleMenuFlyoutItem
                {
                    // Core PlaybackTrackNaming: language name, title, and a
                    // codec or number when two tracks would read the same.
                    Text = track.Label,
                    IsChecked = track.IsSelected,
                };
                item.Click += (_, _) => playbackService.TrySelectAudioTrack(index);
                flyout.Items.Add(item);
            }
            if (tracks.Count == 0)
            {
                flyout.Items.Add(new MenuFlyoutItem
                {
                    Text = Localized("NoAudioTracks", "No audio tracks"),
                    IsEnabled = false,
                });
            }
            ShowPlayerMenu(flyout, PlayerAudioButton);
        }

        private void AdjustSubtitleSize(int direction)
        {
            int[] sizes = [80, 100, 120];
            int current = Array.IndexOf(sizes, userSettings.SubtitleSizePercent);
            int next = Math.Clamp(current + direction, 0, sizes.Length - 1);
            if (current == next)
                return;
            SelectComboTag(
                SubtitleSizeCombo,
                sizes[next].ToString(CultureInfo.InvariantCulture));
            playbackService.SubtitleSizePercent = sizes[next];
        }

        private void AdjustPlaybackRate(int direction)
        {
            double[] rates = [0.5, 0.75, 1, 1.25, 1.5, 2];
            int current = Array.FindIndex(
                rates,
                rate => Math.Abs(rate - playbackService.PlaybackRate) < 0.01);
            if (current < 0)
                current = Array.IndexOf(rates, 1d);
            int next = Math.Clamp(current + direction, 0, rates.Length - 1);
            playbackService.TrySetPlaybackRate(rates[next]);
        }

        private void CycleVideoScale()
        {
            videoScaleMode = PlaybackVideoScalePolicy.Next(videoScaleMode);
            // PlayerElement stays on Stretch.Uniform: Xbox draws Fill and
            // UniformToFill as a 16:9 box inside the Fit rectangle, so Crop
            // and Stretch scale the Uniform video instead.
            ApplyVideoScale();
        }

        private void ApplyVideoScale()
        {
            PlaybackVideoScale scale = PlaybackVideoScalePolicy.Resolve(
                videoScaleMode,
                playbackService.VideoDimensions,
                PlayerElement.ActualWidth,
                PlayerElement.ActualHeight);
            if (scale == PlaybackVideoScale.Identity)
            {
                PlayerElement.RenderTransform = null;
                return;
            }
            PlayerElement.RenderTransform = new ScaleTransform
            {
                ScaleX = scale.X,
                ScaleY = scale.Y,
            };
        }

        private void PlayerElement_SizeChanged(object sender, SizeChangedEventArgs e) =>
            ApplyVideoScale();

        private string GetVideoScaleLabel() => videoScaleMode switch
        {
            PlaybackVideoScaleMode.Crop => Localized("PlayerScaleCrop", "Crop"),
            PlaybackVideoScaleMode.Stretch => Localized("PlayerScaleStretch", "Stretch"),
            _ => Localized("PlayerScaleFit", "Fit"),
        };

        private void ShowPlaybackSpeedMenu()
        {
            MenuFlyout flyout = RentPlayerMenu(ShellFlyout.PlayerSpeed);
            foreach (double rate in new[] { 0.5, 0.75, 1d, 1.25, 1.5, 2 })
            {
                double selectedRate = rate;
                var item = new ToggleMenuFlyoutItem
                {
                    Text = $"{rate:0.##}x",
                    IsChecked = Math.Abs(rate - playbackService.PlaybackRate) < 0.01,
                };
                item.Click += (_, _) =>
                    playbackService.TrySetPlaybackRate(selectedRate);
                flyout.Items.Add(item);
            }
            ShowPlayerMenu(flyout, PlayerSpeedButton);
        }

        private void ShowPlaybackInfoMenu()
        {
            MenuFlyout flyout = RentPlayerMenu(ShellFlyout.PlaybackInfo);
            flyout.Items.Add(new MenuFlyoutItem
            {
                Text = playingMediaCard?.Name ?? Localized("UnknownTitle", "Unknown title"),
                IsEnabled = false,
            });
            if (!string.IsNullOrWhiteSpace(playingVideoId))
            {
                flyout.Items.Add(new MenuFlyoutItem
                {
                    Text = playingVideoId,
                    IsEnabled = false,
                });
            }
            if (!string.IsNullOrWhiteSpace(playingAddonId))
            {
                flyout.Items.Add(new MenuFlyoutItem
                {
                    Text = Localized("ProvidedBy", "Provided by") + " " + playingAddonId,
                    IsEnabled = false,
                });
            }
            flyout.Items.Add(new MenuFlyoutItem
            {
                Text = Localized("VideoScale", "Video scale") + ": " +
                    GetVideoScaleLabel(),
                IsEnabled = false,
            });
            ShowPlayerMenu(flyout, PlayerMoreButton);
        }

        private void ShowPlaybackStatisticsMenu()
        {
            if (playbackStatisticsMenu is not null)
            {
                ClosePlaybackStatisticsMenu();
                return;
            }
            PlaybackTimelineSnapshot timeline = playbackService.PlaybackTimeline;
            PlaybackVideoDimensions dimensions = playbackService.VideoDimensions;
            MenuFlyout flyout = RentMenuFlyout(
                ShellFlyout.PlaybackStatistics,
                created =>
                {
                    // Statistics first, then the open-menu count, as before.
                    AttachPlaybackStatisticsMenuLifetime(created);
                    AttachPlayerMenuLifetime(created);
                });
            AddReadOnlyMenuItem(
                flyout,
                Localized("PlaybackPosition", "Position"),
                $"{timeline.Position:hh\\:mm\\:ss} / " +
                (timeline.Duration?.ToString("hh\\:mm\\:ss", CultureInfo.InvariantCulture)
                 ?? "--:--:--"));
            AddReadOnlyMenuItem(
                flyout,
                Localized("VideoResolution", "Resolution"),
                PlaybackVideoDimensionsFormatter.Format(dimensions));
            AddReadOnlyMenuItem(
                flyout,
                Localized("PlaybackSpeed", "Playback speed"),
                $"{playbackService.PlaybackRate:0.##}x");
            AddReadOnlyMenuItem(
                flyout,
                Localized("Volume", "Volume"),
                playbackService.IsMuted
                    ? Localized("Muted", "Muted")
                    : $"{playbackService.VolumePercent}%");
            AddReadOnlyMenuItem(
                flyout,
                Localized("Buffer", "Buffer"),
                $"{playbackService.BufferProgressPercent:0}%");
            ConfigurePlaybackStatisticsMenu(flyout);
            ShowPlayerMenu(flyout, PlayerMoreButton);
        }

        private static MenuFlyoutItem AddReadOnlyMenuItem(
            MenuFlyout flyout,
            string label,
            string value)
        {
            var item = new MenuFlyoutItem
            {
                Text = $"{label}: {value}",
                // No command or click action: values are read-only, but the
                // native menu must be able to focus and scroll these rows.
                IsEnabled = true,
            };
            flyout.Items.Add(item);
            return item;
        }

        private static string FormatSubtitleCandidateLabel(
            PlaybackSubtitleCandidate candidate) =>
            string.IsNullOrWhiteSpace(candidate.Language) ||
            candidate.Label.Contains(
                candidate.Language,
                StringComparison.OrdinalIgnoreCase)
                ? candidate.Label
                : $"{candidate.Label} ({candidate.Language})";
    }
}
