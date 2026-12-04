using System;
using System.Linq;
using System.Threading.Tasks;
using Stremio.Navigation;
using Windows.Devices.Input;
using Windows.Gaming.Input;
using Windows.System;
using Windows.UI.Core;
using Windows.UI.ViewManagement;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Input;

namespace Stremio
{
    public sealed partial class MainPage
    {
        private DispatcherTimer? shellGamepadNavigationTimer;
        private readonly ShellDPadNavigationPolicy<FocusNavigationDirection> shellDPadNavigation = new();
        private readonly ShellAnalogNavigationPolicy shellAnalogNavigation = new();
        private UIElement? shellAnalogFocusTarget;
        private bool shellWindowActive = true;
        private bool shellControllerPointerSwitchingEnabled;
        private bool shellUsesPointerInput;
        private MouseDevice? shellMouseDevice;
        private DateTimeOffset shellLastControllerInputAt = DateTimeOffset.MinValue;
#if DEBUG
        private bool shellGamepadDetectedLogged;
        private bool shellGamepadPollingFailureLogged;
#endif
        private bool gamepadGuideOpen;

        private void ShellMouseDevice_MouseMoved(
            MouseDevice sender,
            MouseEventArgs e)
        {
            MouseDelta delta = e.MouseDelta;
            if (delta.X == 0 && delta.Y == 0)
                return;

            if (Dispatcher.HasThreadAccess)
            {
                HandleShellMouseMovement(delta.X, delta.Y);
                return;
            }

            _ = Dispatcher.RunAsync(CoreDispatcherPriority.Normal,
                () => HandleShellMouseMovement(delta.X, delta.Y));
        }

        private void HandleShellMouseMovement(int deltaX, int deltaY)
        {
            // CoreWindow.PointerMoved can be raised for layout/cursor changes
            // and an emulated pointer. It is not evidence of physical mouse
            // activity. Use nonzero device deltas and let gamepad input settle
            // before accepting a switch away from directional focus.
            if (!shellControllerPointerSwitchingEnabled ||
                !ShellInputModePolicy.ShouldActivatePointerInput(
                    shellWindowActive, deltaX, deltaY,
                    DateTimeOffset.UtcNow - shellLastControllerInputAt))
            {
                return;
            }

            try
            {
                // A mouse callback can precede the 20 ms gamepad poll. Check
                // current input as well, so an emulated move cannot win that race.
                if (Gamepad.Gamepads.Any(gamepad =>
                        HasControllerActivity(gamepad.GetCurrentReading())))
                {
                    UseControllerInputMode();
                    return;
                }
            }
            catch (Exception)
            {
                // Keep the current mode if controller ownership is unknown.
                return;
            }

            UsePointerInputMode(Window.Current.CoreWindow);
        }

        private void UsePointerInputMode(CoreWindow coreWindow)
        {
            HideXboxPointer(coreWindow);
            if (!shellControllerPointerSwitchingEnabled || shellUsesPointerInput)
                return;

            shellUsesPointerInput = true;
            lastPlayerPointerPosition = null;
            ShowPlayerControls();
#if DEBUG
            DebugNetworkTrace.TryAppend("Input mode changed: Mouse");
#endif
        }

        private void UseControllerInputMode()
        {
            if (!shellControllerPointerSwitchingEnabled)
                return;

            shellLastControllerInputAt = DateTimeOffset.UtcNow;
            bool changed = shellUsesPointerInput;
            shellUsesPointerInput = false;
            HideXboxPointer(Window.Current.CoreWindow);
#if DEBUG
            if (changed)
                DebugNetworkTrace.TryAppend("Input mode changed: Gamepad");
#endif
        }

        private void HideXboxPointer(CoreWindow coreWindow)
        {
            // Input ownership and cursor visibility are independent. Xbox
            // keeps directional focus without a competing pointer; desktop
            // retains the system cursor and normal mouse behavior.
            if (shellControllerPointerSwitchingEnabled)
                coreWindow.PointerCursor = null;
        }

        private bool IsPointerInputActive() =>
            !shellControllerPointerSwitchingEnabled || shellUsesPointerInput;

#if DEBUG
        private void ShellCoreWindow_KeyDownDiagnostic(
            Windows.UI.Core.CoreWindow sender,
            Windows.UI.Core.KeyEventArgs e)
        {
            string message = $"CoreWindow KeyDown: {e.VirtualKey}";
            App.AppendEarlyDiagnostic(message);
            DebugNetworkTrace.TryAppend(message);
        }

        private void ShellCoreWindow_PointerPressedDiagnostic(
            Windows.UI.Core.CoreWindow sender,
            Windows.UI.Core.PointerEventArgs e)
        {
            string message =
                $"CoreWindow PointerPressed: {e.CurrentPoint.Position.X:F1},{e.CurrentPoint.Position.Y:F1}";
            App.AppendEarlyDiagnostic(message);
            DebugNetworkTrace.TryAppend(message);
        }

        private void ShellCoreWindow_PointerReleasedDiagnostic(
            Windows.UI.Core.CoreWindow sender,
            Windows.UI.Core.PointerEventArgs e)
        {
            string message =
                $"CoreWindow PointerReleased: {e.CurrentPoint.Position.X:F1},{e.CurrentPoint.Position.Y:F1}";
            App.AppendEarlyDiagnostic(message);
            DebugNetworkTrace.TryAppend(message);
        }
#endif

        private void ControllerComboBox_PreviewKeyDown(
            object sender,
            KeyRoutedEventArgs e)
        {
            ShellControllerNavigation_PreviewKeyDown(sender, e);
            if (e.Handled)
                return;
#if DEBUG
            DependencyObject? diagnosticFocus =
                FocusManager.GetFocusedElement() as DependencyObject;
            string diagnosticFocusName = diagnosticFocus is FrameworkElement focusedElement
                ? $"{focusedElement.GetType().Name}:{focusedElement.Name}"
                : diagnosticFocus?.GetType().Name ?? "<none>";
            DebugNetworkTrace.TryAppend(
                $"XAML PreviewKeyDown: Key={e.Key} OriginalKey={e.OriginalKey} " +
                $"Handled={e.Handled} Focus={diagnosticFocusName} " +
                $"Source={e.OriginalSource?.GetType().Name ?? "<none>"}");
#endif
            if (IsGamepadInputKey(e.OriginalKey) || IsGamepadInputKey(e.Key))
                UseControllerInputMode();

            if (TryHandleShellGamepadShortcut(e))
                return;

            if ((ShellControllerKeyPolicy.IsAcceptKey(ToShellInputKey(e.OriginalKey)) ||
                 ShellControllerKeyPolicy.IsAcceptKey(ToShellInputKey(e.Key))) &&
                TryRevealPlayerControlsForController())
            {
                e.Handled = true;
                return;
            }

            if (e.Handled ||
                (!TryGetGamepadFocusDirection(
                        e.OriginalKey,
                        out FocusNavigationDirection direction) &&
                 !TryGetGamepadFocusDirection(e.Key, out direction)))
            {
                return;
            }

            if ((IsGamepadInputKey(e.OriginalKey) || IsGamepadInputKey(e.Key)) &&
                TryHandlePlayerNavigation(direction))
            {
                e.Handled = true;
                return;
            }

            if (FindVisualAncestor<Button>(e.OriginalSource as DependencyObject) is Button railButton &&
                IsDescendantOf(railButton, NavigationRailGrid) &&
                TryHandleNavigationRailDirection(railButton, direction))
            {
                // PreviewKeyDown reaches the shell before Button/ListView class
                // handling, so the same D-pad press cannot be swallowed or
                // redirected to an invisible item container.
                e.Handled = true;
                return;
            }

            if (TryMoveSettingsRowFocus(e.OriginalSource as DependencyObject, direction))
            {
                // Before SettingsScrollViewer and the ComboBox class handling
                // see the key, so it neither scrolls nor changes a selection.
                e.Handled = true;
                return;
            }

            if (TryMoveAddonRowFocus(e.OriginalSource as DependencyObject, direction))
            {
                e.Handled = true;
                return;
            }

            if (TryMoveHomeCatalogRowFocus(e.OriginalSource as DependencyObject, direction))
            {
                e.Handled = true;
                return;
            }

            if (TryMoveCalendarFocus(e.OriginalSource as DependencyObject, direction))
            {
                // Before the GridView's class handling and XY focus see Up.
                e.Handled = true;
                return;
            }

            if (TryMovePosterGridRowFocus(e.OriginalSource as DependencyObject, direction))
            {
                // Before the GridView's class handling, which scrolls on its own.
                e.Handled = true;
                return;
            }

            if (FindVisualAncestor<ComboBox>(e.OriginalSource as DependencyObject) is not ComboBox combo ||
                combo.IsDropDownOpen)
            {
                return;
            }

            // D-pad input is mapped to arrow keys before it reaches a closed
            // ComboBox. Intercept the raw controller key during tunneling so
            // moving through filters never changes a selection accidentally.
            // Once A opens the drop-down, its normal item navigation remains.
            e.Handled = true;
            FocusManager.TryMoveFocus(direction);
        }

        private void ShellGamepadNavigationTimer_Tick(object? sender, object e)
        {
            if (!shellWindowActive)
            {
                ResetPolledGamepadDirection();
                return;
            }

            FocusNavigationDirection? direction;
            GamepadReading reading;
            try
            {
                Gamepad? gamepad = Gamepad.Gamepads.FirstOrDefault();
                if (gamepad is null)
                {
                    ResetPolledGamepadDirection();
                    return;
                }

#if DEBUG
                if (!shellGamepadDetectedLogged)
                {
                    shellGamepadDetectedLogged = true;
                    DebugNetworkTrace.TryAppend("Direct Gamepad polling detected a controller");
                }
#endif
                reading = gamepad.GetCurrentReading();
                if (HasControllerActivity(reading))
                    UseControllerInputMode();
                direction = GetPolledGamepadDirection(reading);
            }
            catch (Exception exception)
            {
                _ = exception;
                ResetPolledGamepadDirection();
#if DEBUG
                if (!shellGamepadPollingFailureLogged)
                {
                    shellGamepadPollingFailureLogged = true;
                    DebugNetworkTrace.TryAppend(
                        $"Direct Gamepad polling failed: {exception.GetType().Name}: {exception.Message}");
                }
#endif
                return;
            }

            TimeSpan now = TimeSpan.FromMilliseconds(Environment.TickCount64);
            bool moveDPad = shellDPadNavigation.OnPolledDirection(direction, now);
            ShellNavigationDirection? analogDirection = shellAnalogNavigation.Update(
                reading.LeftThumbstickX, reading.LeftThumbstickY,
                now,
                dpadPressed: direction.HasValue);
            if (direction is null)
            {
                if (analogDirection.HasValue)
                {
                    FocusNavigationDirection analogFocusDirection = ToFocusDirection(analogDirection.Value);
                    HandlePolledGamepadDirection(analogFocusDirection, navigateOnly: true);
                }
                return;
            }

            if (moveDPad)
                HandlePolledGamepadDirection(direction.Value);
        }

        private static FocusNavigationDirection? GetPolledGamepadDirection(
            GamepadReading reading)
        {
            ShellNavigationDirection? direction = ShellControllerKeyPolicy.PolledDPadDirection(
                up: (reading.Buttons & GamepadButtons.DPadUp) != 0,
                down: (reading.Buttons & GamepadButtons.DPadDown) != 0,
                left: (reading.Buttons & GamepadButtons.DPadLeft) != 0,
                right: (reading.Buttons & GamepadButtons.DPadRight) != 0);
            return direction is null ? null : ToFocusDirection(direction.Value);
        }

        private void HandlePolledGamepadDirection(
            FocusNavigationDirection direction,
            bool navigateOnly = false)
        {
            UseControllerInputMode();
#if DEBUG
            DependencyObject? diagnosticFocus =
                FocusManager.GetFocusedElement() as DependencyObject;
            string diagnosticFocusName = diagnosticFocus is FrameworkElement focusedElement
                ? $"{focusedElement.GetType().Name}:{focusedElement.Name}"
                : diagnosticFocus?.GetType().Name ?? "<none>";
            DebugNetworkTrace.TryAppend(
                $"Direct Gamepad direction: {direction} Focus={diagnosticFocusName}");
#endif
            if (TryHandlePlayerNavigation(direction))
                return;

            DependencyObject? focused =
                FocusManager.GetFocusedElement() as DependencyObject;
            if (focused is null)
            {
                if (PlayerSurface.Visibility != Visibility.Visible)
                    TryFocusControl(DefaultFocusControl(currentShellView));
                return;
            }

            Button? railButton = focused as Button ?? FindVisualAncestor<Button>(focused);
            if (railButton is not null &&
                IsDescendantOf(railButton, NavigationRailGrid) &&
                TryHandleNavigationRailDirection(railButton, direction))
            {
                return;
            }

            ComboBox? combo = focused as ComboBox ?? FindVisualAncestor<ComboBox>(focused);
            if (combo is { IsDropDownOpen: true } &&
                ToShellDirection(direction) is ShellNavigationDirection listDirection &&
                ShellControllerKeyPolicy.StepDropDownSelection(
                    combo.SelectedIndex, combo.Items.Count, listDirection) is int selection)
            {
                combo.SelectedIndex = selection;
                return;
            }

            // A mirrored slider has its minimum on the right. The player's
            // sliders keep the left-to-right layout.
            if (focused is Slider { IsFocusEngaged: true } slider &&
                ToShellDirection(direction) is ShellNavigationDirection sliderDirection &&
                ShellControllerKeyPolicy.StepEngagedSlider(
                    slider.Value, slider.SmallChange, slider.Minimum, slider.Maximum,
                    ShellLayoutMirroring.Unmirror(
                        sliderDirection,
                        mirrored: slider.FlowDirection == FlowDirection.RightToLeft)) is double value)
            {
                slider.Value = value;
                return;
            }

            if (TryMoveSettingsRowFocus(focused, direction))
                return;

            if (TryMoveAddonRowFocus(focused, direction))
                return;

            if (TryMoveHomeCatalogRowFocus(focused, direction))
                return;

            if (TryMoveCalendarFocus(focused, direction))
                return;

            if (TryMovePosterGridRowFocus(focused, direction))
                return;

            if (!FocusManager.TryMoveFocus(direction) && !navigateOnly &&
                PlayerSurface.Visibility != Visibility.Visible)
                TryFocusControl(DefaultFocusControl(currentShellView));
        }

        private void ResetPolledGamepadDirection()
        {
            shellDPadNavigation.Reset();
            shellAnalogNavigation.Reset();
        }

        private void ShellAnalogFocus_GotFocus(object? sender, FocusManagerGotFocusEventArgs e)
        {
            if (!shellControllerPointerSwitchingEnabled)
                return;
            // Popups are outside ApplicationShell's event route. Filter their
            // focused control too, so native repeat cannot bypass the policy.
            SetAnalogFocusTarget(FocusManager.GetFocusedElement() as UIElement);
        }

        private void SetAnalogFocusTarget(UIElement? target)
        {
            if (ReferenceEquals(shellAnalogFocusTarget, target))
                return;
            if (shellAnalogFocusTarget is not null)
                shellAnalogFocusTarget.PreviewKeyDown -= ShellControllerNavigation_PreviewKeyDown;
            shellAnalogFocusTarget = target;
            if (shellAnalogFocusTarget is not null)
                shellAnalogFocusTarget.PreviewKeyDown += ShellControllerNavigation_PreviewKeyDown;
        }

        private void ShellControllerNavigation_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
        {
            if (e.Handled || !shellControllerPointerSwitchingEnabled)
                return;

            ShellInputKey key = ToShellInputKey(e.Key);
            ShellInputKey originalKey = ToShellInputKey(e.OriginalKey);
            if (!ShellControllerKeyPolicy.IsPolledDirectionKey(key, originalKey))
                return;

            try
            {
                Gamepad? gamepad = Gamepad.Gamepads.FirstOrDefault();
                if (gamepad is null)
                    return;
                GamepadReading reading = gamepad.GetCurrentReading();
                ShellNativeDirectionKeyOwner owner = ShellControllerKeyPolicy.ResolveNativeDirectionKey(
                    key,
                    originalKey,
                    dpadHeld: GetPolledGamepadDirection(reading).HasValue,
                    analogActive: shellAnalogNavigation.IsActive,
                    reading.LeftThumbstickX,
                    reading.LeftThumbstickY);
                if (owner == ShellNativeDirectionKeyOwner.DPad)
                {
                    if (ShellControllerKeyPolicy.TryGetFocusDirection(
                            ShellControllerKeyPolicy.DPadDirectionKey(key, originalKey),
                            out ShellNavigationDirection dpadDirection))
                    {
                        UseControllerInputMode();
                        e.Handled = !shellDPadNavigation.OnNativeKey(
                            ToFocusDirection(dpadDirection), e.KeyStatus.WasKeyDown,
                            TimeSpan.FromMilliseconds(Environment.TickCount64), e);
                    }
                    return;
                }
                if (owner == ShellNativeDirectionKeyOwner.LeftStick)
                {
                    UseControllerInputMode();
                    e.Handled = true;
                }
            }
            catch (Exception)
            {
                // Preserve native navigation if raw gamepad input is unavailable.
            }
        }

        private static bool HasControllerActivity(GamepadReading reading) =>
            ShellInputModePolicy.HasControllerActivity(
                reading.Buttons != GamepadButtons.None,
                reading.LeftTrigger, reading.RightTrigger,
                reading.LeftThumbstickX, reading.LeftThumbstickY,
                reading.RightThumbstickX, reading.RightThumbstickY);

        private static bool IsGamepadInputKey(VirtualKey key) =>
            ShellControllerKeyPolicy.IsGamepadInputKey(ToShellInputKey(key));

        private static bool TryGetGamepadFocusDirection(
            VirtualKey originalKey,
            out FocusNavigationDirection direction)
        {
            bool mapped = ShellControllerKeyPolicy.TryGetFocusDirection(
                ToShellInputKey(originalKey),
                out ShellNavigationDirection shellDirection);
            direction = mapped ? ToFocusDirection(shellDirection) : FocusNavigationDirection.Next;
            return mapped;
        }

        // ShellInputKey carries the VirtualKey values (pinned by a unit test).
        private static ShellInputKey ToShellInputKey(VirtualKey key) => (ShellInputKey)key;

        private static FocusNavigationDirection ToFocusDirection(ShellNavigationDirection direction) =>
            direction switch
            {
                ShellNavigationDirection.Left => FocusNavigationDirection.Left,
                ShellNavigationDirection.Right => FocusNavigationDirection.Right,
                ShellNavigationDirection.Up => FocusNavigationDirection.Up,
                _ => FocusNavigationDirection.Down,
            };

        private static ShellNavigationDirection? ToShellDirection(FocusNavigationDirection direction) =>
            direction switch
            {
                FocusNavigationDirection.Left => ShellNavigationDirection.Left,
                FocusNavigationDirection.Right => ShellNavigationDirection.Right,
                FocusNavigationDirection.Up => ShellNavigationDirection.Up,
                FocusNavigationDirection.Down => ShellNavigationDirection.Down,
                _ => null,
            };

        // The shell's own rules about the rail's side are written for the
        // left-to-right layout; App.InterfaceFlowDirection mirrors the page
        // for a right-to-left language. XY focus itself stays geometric.
        private FocusNavigationDirection Unmirror(FocusNavigationDirection direction) =>
            ToShellDirection(direction) is ShellNavigationDirection pressed
                ? ToFocusDirection(ShellLayoutMirroring.Unmirror(
                    pressed,
                    mirrored: FlowDirection == FlowDirection.RightToLeft))
                : direction;

        private bool TryHandleNavigationRailDirection(
            object sender,
            FocusNavigationDirection direction)
        {
            ShellRailMove move = ToShellDirection(Unmirror(direction)) is ShellNavigationDirection railDirection
                ? ShellSectionNavigationPolicy.ResolveRailMove(railDirection)
                : ShellRailMove.None;
            if (move is ShellRailMove.PreviousItem or ShellRailMove.NextItem)
            {
                // Xbox XY focus chooses the geometrically nearest element;
                // on Board that can be a poster to the lower-right instead of
                // the next rail item. Keep vertical movement inside the rail
                // and defer focus so this same key cannot continue into content.
                Control target = AdjacentNavigationRailControl(
                    sender,
                    move == ShellRailMove.NextItem ? 1 : -1);
                _ = Dispatcher.RunAsync(
                    Windows.UI.Core.CoreDispatcherPriority.Low,
                    () => TryFocusControl(target));
                return true;
            }

            if (move != ShellRailMove.EnterContent)
                return false;

            // A closed ComboBox changes its selection when it receives Right.
            // Xbox spatial focus can otherwise move the same D-pad event from
            // the rail into the first filter and immediately advance it. Own
            // the rail boundary, consume the key first, then focus content on
            // the next UI turn so arriving at a filter never mutates its value.
            _ = Dispatcher.RunAsync(
                Windows.UI.Core.CoreDispatcherPriority.Low,
                () => TryFocusControl(FirstContentFocusControl(currentShellView)));
            return true;
        }

        private void NavigationRailButton_KeyDown(object sender, KeyRoutedEventArgs e)
        {
#if DEBUG
            DebugNetworkTrace.TryAppend(
                $"Rail KeyDown: Key={e.Key} OriginalKey={e.OriginalKey} Handled={e.Handled}");
#endif
            if (e.Handled ||
                (!TryGetGamepadFocusDirection(
                        e.OriginalKey,
                        out FocusNavigationDirection direction) &&
                 !TryGetGamepadFocusDirection(e.Key, out direction)) ||
                !TryHandleNavigationRailDirection(sender, direction))
            {
                return;
            }

            e.Handled = true;
        }

        private Control AdjacentNavigationRailControl(
            object sender,
            int direction)
        {
            Button[] buttons =
            [
                HomeNavButton,
                DiscoverNavButton,
                LibraryNavButton,
                CalendarNavButton,
                AddonsNavButton,
                SettingsNavButton,
            ];
            buttons = buttons
                .Where(button =>
                    IsEffectivelyVisibleWithin(button, this) &&
                    button.IsEnabled)
                .ToArray();
            int currentIndex = sender is Button current
                ? Array.IndexOf(buttons, current)
                : -1;
            if (currentIndex < 0)
                return HomeNavButton;

            int targetIndex = Math.Clamp(
                currentIndex + Math.Sign(direction),
                0,
                buttons.Length - 1);
            return buttons[targetIndex];
        }

        private Control FirstContentFocusControl(ShellView view) => view switch
        {
            ShellView.Home when
                HomeCatalogRetryButton.Visibility == Visibility.Visible &&
                HomeCatalogRetryButton.IsEnabled => HomeCatalogRetryButton,
            ShellView.Home =>
                FirstHomeContentFocusControl() ??
                SearchTextBox,
            ShellView.Discover => DiscoverTypeCombo,
            ShellView.Library => LibraryTypeCombo,
            // The cell focused last, else Previous month: GridView focus
            // picked a cell below the screen after a rebuilt month (wave 27).
            ShellView.Calendar => DefaultFocusControl(view),
            ShellView.Addons => InstalledAddonsButton,
            ShellView.Settings => GeneralSettingsNavButton,
            _ => DefaultFocusControl(view),
        };

        private void MainPage_KeyDown(object sender, KeyRoutedEventArgs e)
        {
            if (e.Handled)
                return;

            ShellKeyContext context = new(
                PlayerPopupOpen: openPlayerMenuCount > 0 || nextVideoPopupOpen || subtitleAppearanceDialogOpen,
                PlayerSurfaceVisible: PlayerSurface.Visibility == Visibility.Visible,
                OverlayVisible: ErrorDetailsOverlay.Visibility == Visibility.Visible ||
                    MediaDetailsOverlay.Visibility == Visibility.Visible,
                TextInputFocused: e.OriginalSource is TextBox,
                PlaybackActive: playbackService.HasActivePlayback,
                ControlDown: IsKeyDown(VirtualKey.Control),
                ShiftDown: IsKeyDown(VirtualKey.Shift),
                EscapeExitsFullScreen: userSettings.EscapeExitsFullScreen);
            if (!ShellKeyRoutingPolicy.ReachesShell(context))
                return;

            if (context.PlayerSurfaceVisible)
                ShowPlayerControls();

            // The player and Details/Error details are modal: Core swallows
            // the shell shortcuts under them, and leaves text box keys alone.
            // Xbox raises A as Space; OriginalKey keeps an A a focused player
            // slider left unhandled from playing or pausing.
            if (RunShellKeyCommand(ShellKeyRoutingPolicy.Resolve(
                    ToShellInputKey(e.Key),
                    ToShellInputKey(e.OriginalKey),
                    context)))
                e.Handled = true;
        }

        // False leaves the key unhandled.
        private bool RunShellKeyCommand(ShellKeyCommand command)
        {
            switch (command)
            {
                case ShellKeyCommand.Swallow:
                    break;
                case ShellKeyCommand.OpenBoard:
                    NavigateToShellView(ShellView.Home);
                    break;
                case ShellKeyCommand.OpenDiscover:
                    NavigateToShellView(ShellView.Discover);
                    _ = LoadDiscoverAsync();
                    break;
                case ShellKeyCommand.OpenLibrary:
                    ApplyLibraryFilter();
                    NavigateToShellView(ShellView.Library);
                    break;
                case ShellKeyCommand.OpenCalendar:
                    // The current month and its releases, as from the rail.
                    CalendarNavButton_Click(CalendarNavButton, new RoutedEventArgs());
                    break;
                case ShellKeyCommand.OpenAddons:
                    NavigateToShellView(ShellView.Addons);
                    break;
                case ShellKeyCommand.OpenSettings:
                    NavigateToShellView(ShellView.Settings);
                    break;
                case ShellKeyCommand.FocusSearch:
                    SearchTextBox.Focus(FocusState.Keyboard);
                    break;
                case ShellKeyCommand.Back:
                    NavigateShellBack();
                    break;
                case ShellKeyCommand.PreviousSection:
                    NavigateShellRoute(-1);
                    break;
                case ShellKeyCommand.NextSection:
                    NavigateShellRoute(1);
                    break;
                case ShellKeyCommand.TogglePlayPause:
                    playbackService.TryTogglePlayPause();
                    break;
                case ShellKeyCommand.CycleVideoScale:
                    CycleVideoScale();
                    break;
                case ShellKeyCommand.CycleSubtitles:
                    CycleSubtitles();
                    ShowPlayerTrackStatus(subtitles: true);
                    break;
                case ShellKeyCommand.CycleAudioTrack:
                    playbackService.TryCycleAudioTrack();
                    ShowPlayerTrackStatus(subtitles: false);
                    break;
                case ShellKeyCommand.ShowSpeedMenu:
                    ShowPlaybackSpeedMenu();
                    break;
                case ShellKeyCommand.SeekBackward:
                    playbackService.TrySeekRelative(
                        TimeSpan.FromSeconds(-GetActiveSeekSeconds()));
                    break;
                case ShellKeyCommand.SeekForward:
                    playbackService.TrySeekRelative(
                        TimeSpan.FromSeconds(GetActiveSeekSeconds()));
                    break;
                case ShellKeyCommand.VolumeUp:
                    playbackService.TryAdjustVolume(0.05);
                    break;
                case ShellKeyCommand.VolumeDown:
                    playbackService.TryAdjustVolume(-0.05);
                    break;
                case ShellKeyCommand.TogglePlayerFullScreen:
                    PlayerFullscreenButton_Click(PlayerFullscreenButton, new RoutedEventArgs());
                    break;
                case ShellKeyCommand.ToggleFullScreen:
                    FullScreenShellButton_Click(this, new RoutedEventArgs());
                    break;
                case ShellKeyCommand.ShowShortcuts:
                    NavigateToShellView(ShellView.Settings);
                    ShortcutsSettingsSection.StartBringIntoView();
                    break;
                case ShellKeyCommand.ShowGamepadGuide:
                    _ = ShowGamepadGuideAsync();
                    break;
                case ShellKeyCommand.ExitFullScreen:
                    if (PlayerElement.IsFullWindow)
                    {
                        PlayerElement.IsFullWindow = false;
                        break;
                    }
                    if (ApplicationView.GetForCurrentView().IsFullScreenMode)
                    {
                        ApplicationView.GetForCurrentView().ExitFullScreenMode();
                        break;
                    }
                    return false;
                case ShellKeyCommand.ToggleMute:
                    playbackService.TryToggleMute();
                    break;
                case ShellKeyCommand.ToggleSubtitles:
                    playbackService.TryToggleSubtitles();
                    break;
                case ShellKeyCommand.ShowSubtitleMenu:
                    ShowSubtitleTrackMenu();
                    break;
                case ShellKeyCommand.ShowAudioMenu:
                    ShowAudioTrackMenu();
                    break;
                case ShellKeyCommand.SubtitleDelayEarlier:
                    playbackService.TryAdjustSubtitleDelay(TimeSpan.FromMilliseconds(-250));
                    break;
                case ShellKeyCommand.SubtitleDelayLater:
                    playbackService.TryAdjustSubtitleDelay(TimeSpan.FromMilliseconds(250));
                    break;
                case ShellKeyCommand.SubtitleSmaller:
                    AdjustSubtitleSize(-1);
                    break;
                case ShellKeyCommand.SubtitleLarger:
                    AdjustSubtitleSize(1);
                    break;
                case ShellKeyCommand.PlaybackSlower:
                    AdjustPlaybackRate(-1);
                    break;
                case ShellKeyCommand.PlaybackFaster:
                    AdjustPlaybackRate(1);
                    break;
                case ShellKeyCommand.ShowPlaybackInfo:
                    ShowPlaybackInfoMenu();
                    break;
                case ShellKeyCommand.ShowPlaybackStatistics:
                    ShowPlaybackStatisticsMenu();
                    break;
                case ShellKeyCommand.PlayNextEpisode:
                    if (playingMediaCard is not null &&
                        playingMetaDetails is not null &&
                        !string.IsNullOrWhiteSpace(playingVideoId) &&
                        shellCancellation is { IsCancellationRequested: false })
                    {
                        nextVideoContentDialog?.Hide();
                        _ = TryStartNextEpisodeAsync(
                            playingMediaCard,
                            playingMetaDetails,
                            playingVideoId,
                            shellCancellation.Token);
                    }
                    break;
                default:
                    return false;
            }
            return true;
        }

        // Board rows, grids and ScrollViewers page on LT/RT while the key
        // bubbles, so from a card the route shortcut never reached
        // MainPage_KeyDown and the Board scrolled instead. Claim the shell's
        // controller shortcuts while tunneling: LB/RB and LT/RT change the
        // section and X opens the guide, as in stremio-web. Overlays, the
        // player, text boxes and open drop-downs keep these buttons.
        private bool TryHandleShellGamepadShortcut(KeyRoutedEventArgs e)
        {
            ShellGamepadButton button = ShellGamepadShortcutPolicy.ToButton(
                ToShellInputKey(e.Key),
                ToShellInputKey(e.OriginalKey));
            if (button == ShellGamepadButton.Other)
                return false;

            ShellGamepadShortcut shortcut = ShellGamepadShortcutPolicy.Resolve(
                button,
                new ShellGamepadShortcutContext(
                    PlaybackActive: playbackService.HasActivePlayback,
                    PlayerPopupOpen: openPlayerMenuCount > 0 || nextVideoPopupOpen || subtitleAppearanceDialogOpen,
                    TextInputFocused: e.OriginalSource is TextBox,
                    DropDownOpen: FocusManager.GetFocusedElement() is ComboBoxItem,
                    InShellContent: IsDescendantOf(e.OriginalSource as DependencyObject, ShellSafeContent),
                    Repeat: e.KeyStatus.WasKeyDown));
            if (shortcut == ShellGamepadShortcut.None)
                return false;

            // A held button is still claimed (Held) but runs nothing.
            e.Handled = true;
            if (shortcut == ShellGamepadShortcut.ShowGuide)
                _ = ShowGamepadGuideAsync();
            else if (shortcut != ShellGamepadShortcut.Held)
                NavigateShellRoute(shortcut == ShellGamepadShortcut.PreviousSection ? -1 : 1);
            return true;
        }

        private void NavigateShellRoute(int direction)
        {
            if (ShellSectionNavigationPolicy.Step(
                    ToNavigationDestination(currentShellView),
                    direction) is not ShellNavigationDestination next ||
                !TryMapNavigationDestination(next, out ShellView view))
            {
                return;
            }

            switch (view)
            {
                case ShellView.Home:
                    HomeNavButton_Click(HomeNavButton, new RoutedEventArgs());
                    break;
                case ShellView.Discover:
                    DiscoverNavButton_Click(DiscoverNavButton, new RoutedEventArgs());
                    break;
                case ShellView.Library:
                    LibraryNavButton_Click(LibraryNavButton, new RoutedEventArgs());
                    break;
                case ShellView.Calendar:
                    CalendarNavButton_Click(CalendarNavButton, new RoutedEventArgs());
                    break;
                case ShellView.Addons:
                    AddonsNavButton_Click(AddonsNavButton, new RoutedEventArgs());
                    break;
                case ShellView.Settings:
                    SettingsNavButton_Click(SettingsNavButton, new RoutedEventArgs());
                    break;
            }
        }

        private int GetActiveSeekSeconds()
        {
            return IsKeyDown(VirtualKey.Shift)
                ? userSettings.ShiftSeekSeconds
                : userSettings.SeekSeconds;
        }

        private bool NavigateShellBack()
        {
            if (ErrorDetailsOverlay.Visibility == Visibility.Visible)
            {
                CloseErrorDetailsOverlay(restoreFocus: true);
                return true;
            }

            if (TryCancelOpeningSource())
                return true;

            if (TryExitPlaybackFullScreen())
                return true;

            if (PlayerSurface.Visibility == Visibility.Visible)
            {
                _ = ClosePlayerSurfaceAsync();
                return true;
            }

            if (MediaDetailsOverlay.Visibility == Visibility.Visible)
            {
                if (TryCloseEpisodeDetails())
                    return true;

                CloseMediaDetailsOverlay(restoreFocus: true);
                return true;
            }

            ShellNavigationTransition transition = shellNavigationHistory.GoBack();
            if (transition.Kind != ShellNavigationTransitionKind.Popped ||
                transition.Current is null ||
                !TryMapNavigationDestination(transition.Current.Destination, out ShellView view))
            {
                return false;
            }

            ShowShellView(view);
            RestoreShellFocus(transition.FocusRestoreKey);
            return true;
        }

        private async Task ShowGamepadGuideAsync()
        {
            // Ctrl+G can follow X before the dialog takes focus.
            if (gamepadGuideOpen)
                return;
            gamepadGuideOpen = true;
            // B closes the guide; focus goes back to the card or button that
            // had it when X was pressed.
            Control? opener = FocusManager.GetFocusedElement() as Control;
            string? openerKey = ShellFocusKey(opener);
            var guide = new ContentDialog
            {
                Title = Localized("GamepadGuideTitle", "Gamepad controls"),
                Content = Localized(
                    "GamepadGuideBody",
                    "Left stick / D-pad: Navigate\nA: Select\nB: Go back\nX: Gamepad guide\n" +
                    "LB / RB, LT / RT: Change section\n\nIn the player:\nX / Menu: Play / Pause\n" +
                    "Y: Video scale\nLB / RB: Subtitles / Audio\nView: Playback speed\nRight stick: Seek / Volume"),
                CloseButtonText = Localized("Close", "Close"),
                FlowDirection = App.InterfaceFlowDirection,
            };
            bool shown = false;
            try
            {
                await guide.ShowAsync();
                shown = true;
            }
            catch (Exception exception) when (IsDialogAlreadyOpen(exception))
            {
                System.Diagnostics.Debug.WriteLine(exception);
            }
            finally
            {
                gamepadGuideOpen = false;
            }
            if (shown && opener is not null)
                RestoreGamepadGuideOpenerFocus(opener, openerKey);
        }

        private void RestoreGamepadGuideOpenerFocus(Control opener, string? openerKey)
        {
            // After the dialog's own close handling, which may pick another control.
            _ = Dispatcher.RunAsync(Windows.UI.Core.CoreDispatcherPriority.Low, () =>
            {
                if (ReferenceEquals(FocusManager.GetFocusedElement(), opener))
                    return;
                // A recycled card container may show another title by now; the
                // key then finds the card the same way Back does.
                if (ShellFocusMemory.ReturnsToOpener(
                        IsEffectivelyVisibleWithin(opener, this),
                        ShellFocusKey(opener),
                        openerKey) &&
                    TryFocusControl(opener))
                {
                    return;
                }
                if (openerKey is not null)
                    RestoreShellFocus(openerKey);
            });
        }

        private static bool IsKeyDown(VirtualKey key)
        {
            Windows.UI.Core.CoreVirtualKeyStates state =
                Window.Current.CoreWindow.GetKeyState(key);
            return (state & Windows.UI.Core.CoreVirtualKeyStates.Down) != 0;
        }
    }
}
