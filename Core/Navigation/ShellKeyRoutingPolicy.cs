namespace Stremio.Navigation;

/// <summary>What a key that reaches the page's bubbling KeyDown does.</summary>
public enum ShellKeyCommand
{
    /// <summary>Not a shell key here: it stays unhandled.</summary>
    None,

    /// <summary>Consumed without an action, so it never reaches the shell under a modal surface.</summary>
    Swallow,

    OpenBoard,
    OpenDiscover,
    OpenLibrary,
    OpenCalendar,
    OpenAddons,
    OpenSettings,
    FocusSearch,
    Back,
    PreviousSection,
    NextSection,
    TogglePlayPause,
    CycleVideoScale,
    CycleSubtitles,
    CycleAudioTrack,
    ShowSpeedMenu,
    SeekBackward,
    SeekForward,
    VolumeUp,
    VolumeDown,
    TogglePlayerFullScreen,
    ToggleFullScreen,
    ShowShortcuts,
    ShowGamepadGuide,

    /// <summary>Leaves player or app full screen; with neither, the key stays unhandled.</summary>
    ExitFullScreen,

    ToggleMute,
    ToggleSubtitles,
    ShowSubtitleMenu,
    ShowAudioMenu,
    SubtitleDelayEarlier,
    SubtitleDelayLater,
    SubtitleSmaller,
    SubtitleLarger,
    PlaybackSlower,
    PlaybackFaster,
    ShowPlaybackInfo,
    ShowPlaybackStatistics,
    PlayNextEpisode,
}

/// <summary>Where a key that reaches the page lands.</summary>
/// <param name="PlayerPopupOpen">A player menu, the next-video popup or the subtitle appearance dialog is open.</param>
/// <param name="PlayerSurfaceVisible">The player covers the shell.</param>
/// <param name="OverlayVisible">Details or Error details covers the shell.</param>
/// <param name="TextInputFocused">The key comes from a text box.</param>
/// <param name="PlaybackActive">Media is playing.</param>
/// <param name="ControlDown">Ctrl is held.</param>
/// <param name="ShiftDown">Shift is held.</param>
/// <param name="EscapeExitsFullScreen">The "Escape exits full screen" setting.</param>
internal readonly record struct ShellKeyContext(
    bool PlayerPopupOpen,
    bool PlayerSurfaceVisible,
    bool OverlayVisible,
    bool TextInputFocused,
    bool PlaybackActive,
    bool ControlDown,
    bool ShiftDown,
    bool EscapeExitsFullScreen);

/// <summary>
/// The keyboard and controller keys the page handles once no control took
/// them: route numbers, Back, the player keys and the global shortcuts.
/// LB/RB, LT/RT and X outside the player are claimed earlier, while
/// tunneling (<see cref="ShellGamepadShortcutPolicy"/>); LT/RT here are the
/// bubbling fallback.
/// </summary>
internal static class ShellKeyRoutingPolicy
{
    /// <summary>
    /// Whether a key reaches the shell at all. An open player popup owns
    /// every key; otherwise a key over the player also shows its controls.
    /// </summary>
    public static bool ReachesShell(ShellKeyContext context) => !context.PlayerPopupOpen;

    /// <summary>
    /// The key the page routes for a key event. Xbox raises the controller
    /// A as Key = Space with OriginalKey = GamepadA, and Space is the
    /// keyboard play/pause key. A button takes its A, but a focused player
    /// slider engages on A and leaves the key unhandled, so routing Key
    /// alone made A on the paused timeline resume playback. A routes as
    /// itself, which is never a shell command ("A: Select" in the gamepad
    /// guide; X and Menu play and pause). Every other key routes as Key.
    /// </summary>
    public static ShellInputKey RoutedKey(ShellInputKey key, ShellInputKey originalKey) =>
        originalKey == ShellInputKey.GamepadA ? ShellInputKey.GamepadA : key;

    /// <summary>A key event, by its Key and OriginalKey (<see cref="RoutedKey"/>).</summary>
    public static ShellKeyCommand Resolve(ShellInputKey key, ShellInputKey originalKey, ShellKeyContext context) =>
        Resolve(RoutedKey(key, originalKey), context);

    public static ShellKeyCommand Resolve(ShellInputKey key, ShellKeyContext context)
    {
        if (!ReachesShell(context))
            return ShellKeyCommand.None;

        // Playback is a top-level modal surface. Route/search shortcuts
        // must never mutate the obscured shell, regardless of which
        // control owned focus before the player opened. Only keys that
        // belong to playback, focus navigation, or Back may continue.
        if (context.PlayerSurfaceVisible && !IsPlayerSurfaceShortcut(key))
            return ShellKeyCommand.Swallow;

        // Details and error details are modal over the shell. Let their
        // controls keep normal focus-navigation input, but consume every
        // global route/guide/fullscreen shortcut before it can dismiss the
        // overlay and mutate the obscured route.
        if (context.OverlayVisible && IsShellShortcutBlockedByOverlay(key, context.ControlDown))
            return ShellKeyCommand.Swallow;

        // Text editing owns ordinary keys (including Backspace), but the
        // dedicated system/gamepad Back commands must keep working even
        // when a search or numeric field currently has focus.
        if (context.TextInputFocused &&
            key != ShellInputKey.GoBack &&
            key != ShellInputKey.GamepadB &&
            key != ShellInputKey.Escape)
        {
            return ShellKeyCommand.None;
        }

        // B is never a case: Xbox raises BackRequested for an unhandled B.
        return key switch
        {
            ShellInputKey.Number1 => ShellKeyCommand.OpenBoard,
            ShellInputKey.Number2 => ShellKeyCommand.OpenDiscover,
            ShellInputKey.Number3 => ShellKeyCommand.OpenLibrary,
            ShellInputKey.Number4 => ShellKeyCommand.OpenCalendar,
            ShellInputKey.Number5 => ShellKeyCommand.OpenAddons,
            ShellInputKey.Number6 => ShellKeyCommand.OpenSettings,
            ShellInputKey.Number0 => ShellKeyCommand.FocusSearch,
            ShellInputKey.GoBack or ShellInputKey.Back => ShellKeyCommand.Back,
            ShellInputKey.GamepadLeftTrigger when !context.PlaybackActive => ShellKeyCommand.PreviousSection,
            ShellInputKey.GamepadRightTrigger when !context.PlaybackActive => ShellKeyCommand.NextSection,
            ShellInputKey.GamepadX when context.PlaybackActive => ShellKeyCommand.TogglePlayPause,
            ShellInputKey.GamepadMenu when context.PlaybackActive => ShellKeyCommand.TogglePlayPause,
            ShellInputKey.GamepadY when context.PlaybackActive => ShellKeyCommand.CycleVideoScale,
            ShellInputKey.GamepadLeftShoulder when context.PlaybackActive => ShellKeyCommand.CycleSubtitles,
            ShellInputKey.GamepadRightShoulder when context.PlaybackActive => ShellKeyCommand.CycleAudioTrack,
            ShellInputKey.GamepadView when context.PlaybackActive => ShellKeyCommand.ShowSpeedMenu,
            ShellInputKey.GamepadRightThumbstickLeft when context.PlaybackActive => ShellKeyCommand.SeekBackward,
            ShellInputKey.GamepadRightThumbstickRight when context.PlaybackActive => ShellKeyCommand.SeekForward,
            ShellInputKey.GamepadRightThumbstickUp when context.PlaybackActive => ShellKeyCommand.VolumeUp,
            ShellInputKey.GamepadRightThumbstickDown when context.PlaybackActive => ShellKeyCommand.VolumeDown,
            ShellInputKey.F when context.PlaybackActive => ShellKeyCommand.TogglePlayerFullScreen,
            ShellInputKey.F or ShellInputKey.F11 => ShellKeyCommand.ToggleFullScreen,
            ShellInputKey.OemQuestion when context.ControlDown => ShellKeyCommand.ShowShortcuts,
            ShellInputKey.G when context.ControlDown => ShellKeyCommand.ShowGamepadGuide,
            ShellInputKey.Escape when context.EscapeExitsFullScreen => ShellKeyCommand.ExitFullScreen,
            ShellInputKey.Left when context.PlaybackActive => ShellKeyCommand.SeekBackward,
            ShellInputKey.Right when context.PlaybackActive => ShellKeyCommand.SeekForward,
            ShellInputKey.Space when context.PlaybackActive => ShellKeyCommand.TogglePlayPause,
            ShellInputKey.Up when context.PlaybackActive => ShellKeyCommand.VolumeUp,
            ShellInputKey.Down when context.PlaybackActive => ShellKeyCommand.VolumeDown,
            ShellInputKey.M when context.PlaybackActive => ShellKeyCommand.ToggleMute,
            ShellInputKey.C when context.PlaybackActive => ShellKeyCommand.ToggleSubtitles,
            ShellInputKey.S when context.PlaybackActive => ShellKeyCommand.ShowSubtitleMenu,
            ShellInputKey.A when context.PlaybackActive => ShellKeyCommand.ShowAudioMenu,
            ShellInputKey.G when context.PlaybackActive => ShellKeyCommand.SubtitleDelayEarlier,
            ShellInputKey.H when context.PlaybackActive => ShellKeyCommand.SubtitleDelayLater,
            ShellInputKey.OemMinus when context.PlaybackActive => ShellKeyCommand.SubtitleSmaller,
            ShellInputKey.OemPlus when context.PlaybackActive => ShellKeyCommand.SubtitleLarger,
            ShellInputKey.OemOpenBracket when context.PlaybackActive => ShellKeyCommand.PlaybackSlower,
            ShellInputKey.OemCloseBracket when context.PlaybackActive => ShellKeyCommand.PlaybackFaster,
            ShellInputKey.I when context.PlaybackActive => ShellKeyCommand.ShowPlaybackInfo,
            ShellInputKey.R when context.PlaybackActive => ShellKeyCommand.ShowSpeedMenu,
            ShellInputKey.V when context.PlaybackActive => ShellKeyCommand.CycleVideoScale,
            ShellInputKey.D when context.PlaybackActive => ShellKeyCommand.ShowPlaybackStatistics,
            ShellInputKey.N when context.PlaybackActive && context.ShiftDown => ShellKeyCommand.PlayNextEpisode,
            _ => ShellKeyCommand.None,
        };
    }

    /// <summary>
    /// The global shortcuts Details and Error details consume: route
    /// numbers, full screen, LT/RT and Ctrl+/ and Ctrl+G. LB/RB and X are
    /// not here: Details stays visible under a player opened from it, where
    /// they are the player's subtitle, audio and play/pause keys.
    /// </summary>
    public static bool IsShellShortcutBlockedByOverlay(ShellInputKey key, bool controlDown)
    {
        return key is ShellInputKey.Number0 or
            ShellInputKey.Number1 or
            ShellInputKey.Number2 or
            ShellInputKey.Number3 or
            ShellInputKey.Number4 or
            ShellInputKey.Number5 or
            ShellInputKey.Number6 or
            ShellInputKey.F or
            ShellInputKey.F11 or
            ShellInputKey.GamepadLeftTrigger or
            ShellInputKey.GamepadRightTrigger ||
            (key == ShellInputKey.OemQuestion && controlDown) ||
            (key == ShellInputKey.G && controlDown);
    }

    /// <summary>The keys that pass the player surface: playback, focus navigation and Back.</summary>
    public static bool IsPlayerSurfaceShortcut(ShellInputKey key) => key is
        ShellInputKey.GoBack or
        ShellInputKey.Back or
        ShellInputKey.Escape or
        ShellInputKey.Tab or
        ShellInputKey.F or
        ShellInputKey.F11 or
        ShellInputKey.Left or
        ShellInputKey.Right or
        ShellInputKey.Up or
        ShellInputKey.Down or
        ShellInputKey.Space or
        ShellInputKey.M or
        ShellInputKey.C or
        ShellInputKey.S or
        ShellInputKey.A or
        ShellInputKey.G or
        ShellInputKey.H or
        ShellInputKey.I or
        ShellInputKey.R or
        ShellInputKey.V or
        ShellInputKey.D or
        ShellInputKey.N or
        ShellInputKey.OemPlus or
        ShellInputKey.OemMinus or
        ShellInputKey.OemOpenBracket or
        ShellInputKey.OemCloseBracket or
        ShellInputKey.GamepadA or
        ShellInputKey.GamepadB or
        ShellInputKey.GamepadX or
        ShellInputKey.GamepadY or
        ShellInputKey.GamepadMenu or
        ShellInputKey.GamepadView or
        ShellInputKey.GamepadLeftShoulder or
        ShellInputKey.GamepadRightShoulder or
        ShellInputKey.GamepadLeftTrigger or
        ShellInputKey.GamepadRightTrigger or
        ShellInputKey.GamepadDPadLeft or
        ShellInputKey.GamepadDPadRight or
        ShellInputKey.GamepadDPadUp or
        ShellInputKey.GamepadDPadDown or
        ShellInputKey.GamepadLeftThumbstickLeft or
        ShellInputKey.GamepadLeftThumbstickRight or
        ShellInputKey.GamepadLeftThumbstickUp or
        ShellInputKey.GamepadLeftThumbstickDown or
        ShellInputKey.GamepadRightThumbstickLeft or
        ShellInputKey.GamepadRightThumbstickRight or
        ShellInputKey.GamepadRightThumbstickUp or
        ShellInputKey.GamepadRightThumbstickDown;
}
