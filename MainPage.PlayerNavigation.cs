using System;
using System.Linq;
using Stremio.Playback;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Input;

namespace Stremio;

public sealed partial class MainPage
{
    private readonly PlaybackNavigationPolicy playerNavigation = new();

    private void PlayerSlider_FocusDisengaged(Control sender, FocusDisengagedEventArgs args) =>
        ShowPlayerControls();

    private bool TryRevealPlayerControlsForController()
    {
        if (PlayerSurface.Visibility != Visibility.Visible ||
            ErrorDetailsOverlay.Visibility == Visibility.Visible ||
            openPlayerMenuCount > 0 || nextVideoPopupOpen)
            return false;
        DependencyObject? focused = FocusManager.GetFocusedElement() as DependencyObject;
        if (focused is not null && !IsDescendantOf(focused, this))
            return false;
        if (PlayerControlsOverlay.Visibility == Visibility.Visible &&
            IsDescendantOf(focused, PlayerControlsOverlay))
            return false;
        ShowPlayerControls();
        TryFocusControl(GetPlayerRestoreFocusControl());
        return true;
    }

    private (PlaybackFocusTarget Target, Control Control)[] PlayerFocusControls() =>
    [
        (PlaybackFocusTarget.Back, PlayerBackButton),
        (PlaybackFocusTarget.Fullscreen, PlayerFullscreenButton),
        (PlaybackFocusTarget.Timeline, PlayerTimelineSlider),
        (PlaybackFocusTarget.PlayPause, PlayerPlayPauseButton),
        (PlaybackFocusTarget.Restart, PlayerRestartButton),
        (PlaybackFocusTarget.Mute, PlayerMuteButton),
        (PlaybackFocusTarget.Volume, PlayerVolumeSlider),
        (PlaybackFocusTarget.Speed, PlayerSpeedButton),
        (PlaybackFocusTarget.Subtitles, PlayerSubtitleButton),
        (PlaybackFocusTarget.Audio, PlayerAudioButton),
        (PlaybackFocusTarget.Scale, PlayerScaleButton),
        (PlaybackFocusTarget.More, PlayerMoreButton),
    ];

    private Control GetPlayerRestoreFocusControl()
    {
        var controls = PlayerFocusControls()
            .Where(item => item.Control.IsEnabled &&
                IsEffectivelyVisibleWithin(item.Control, PlayerControlsOverlay)).ToArray();
        if (controls.Length == 0)
            return PlayerElement;
        PlaybackFocusTarget target = playerNavigation.RestoreTarget(
            controls.Select(item => item.Target).ToArray());
        return controls.First(item => item.Target == target).Control;
    }

    private void PlayerControlsOverlay_GotFocus(object sender, RoutedEventArgs e)
    {
        DependencyObject? focused = FocusManager.GetFocusedElement() as DependencyObject;
        foreach (var item in PlayerFocusControls())
        {
            if (IsDescendantOf(focused, item.Control))
            {
                playerNavigation.RememberFocus(item.Target);
                ShowPlayerControls();
                return;
            }
        }
    }

    private bool TryHandlePlayerNavigation(FocusNavigationDirection direction)
    {
        if (PlayerSurface.Visibility != Visibility.Visible ||
            ErrorDetailsOverlay.Visibility == Visibility.Visible ||
            openPlayerMenuCount > 0 || nextVideoPopupOpen)
            return false;

        DependencyObject? focused = FocusManager.GetFocusedElement() as DependencyObject;
        // Flyouts and dialogs own their own navigation, including polling fallback.
        if (focused is not null && !IsDescendantOf(focused, this))
            return false;

        bool controlsVisible = PlayerControlsOverlay.Visibility == Visibility.Visible;
        ShowPlayerControls();
        var controls = PlayerFocusControls()
            .Where(item => item.Control.IsEnabled &&
                IsEffectivelyVisibleWithin(item.Control, PlayerControlsOverlay)).ToArray();
        if (controls.Length == 0)
            return true;
        PlaybackFocusTarget? current = null;
        Slider? slider = null;
        foreach (var item in controls)
        {
            if (!IsDescendantOf(focused, item.Control))
                continue;
            current = item.Target;
            slider = item.Control as Slider;
            break;
        }
        PlaybackNavigationDirection navigationDirection = direction switch
        {
            FocusNavigationDirection.Left => PlaybackNavigationDirection.Left,
            FocusNavigationDirection.Right => PlaybackNavigationDirection.Right,
            FocusNavigationDirection.Up => PlaybackNavigationDirection.Up,
            _ => PlaybackNavigationDirection.Down,
        };
        PlaybackNavigationAction action = playerNavigation.Resolve(
            navigationDirection, current, controls.Select(item => item.Target).ToArray(),
            controlsVisible, slider?.IsFocusEngaged == true,
            secondaryControlsWrapped: Grid.GetRow(PlayerSecondaryControls) > 0);

        if (action.Adjustment != 0)
        {
            if (action.Target == PlaybackFocusTarget.Timeline)
                playbackService.TrySeekRelative(TimeSpan.FromSeconds(action.Adjustment * GetActiveSeekSeconds()));
            else
                playbackService.TryAdjustVolume(action.Adjustment * 0.05);
            UpdatePlayerControls();
            return true;
        }

        // Up/down always leaves adjustment mode, so sliders cannot trap focus.
        if (slider?.IsFocusEngaged == true &&
            direction is FocusNavigationDirection.Up or FocusNavigationDirection.Down)
            slider.IsFocusEngaged = false;
        Control target = controls.First(item => item.Target == action.Target).Control;
        if (!ReferenceEquals(focused, target))
            TryFocusControl(target);
        return true;
    }
}
