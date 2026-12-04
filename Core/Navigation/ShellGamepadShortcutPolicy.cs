namespace Stremio.Navigation;

/// <summary>The controller buttons the shell turns into shortcuts.</summary>
public enum ShellGamepadButton
{
    Other,
    LeftShoulder,
    RightShoulder,
    LeftTrigger,
    RightTrigger,
    X,
}

public enum ShellGamepadShortcut
{
    None,
    PreviousSection,
    NextSection,
    ShowGuide,

    /// <summary>
    /// A KeyDown repeat of a held shortcut button: the shell keeps the key
    /// and runs nothing, so one press moves one section.
    /// </summary>
    Held,
}

/// <summary>Where a controller button press lands.</summary>
/// <param name="PlaybackActive">Media is playing; the player owns LB/RB and X.</param>
/// <param name="PlayerPopupOpen">A player menu, the next-video popup or the subtitle appearance dialog is open.</param>
/// <param name="TextInputFocused">The press comes from a text box.</param>
/// <param name="DropDownOpen">An open ComboBox drop-down has focus.</param>
/// <param name="InShellContent">The press comes from the rail, the header or a route's content, not from the player, Details, Error details or a dialog.</param>
/// <param name="Repeat">The KeyDown repeats a button that is still held.</param>
internal readonly record struct ShellGamepadShortcutContext(
    bool PlaybackActive,
    bool PlayerPopupOpen,
    bool TextInputFocused,
    bool DropDownOpen,
    bool InShellContent,
    bool Repeat = false);

/// <summary>
/// The official stremio-web gamepad model outside the player: LB/RB change
/// the section and X opens the gamepad guide. LT/RT also change the section,
/// as they did here before. In the player LB/RB stay subtitles/audio and X
/// stays play/pause, so none of these is a shell shortcut during playback.
/// </summary>
internal static class ShellGamepadShortcutPolicy
{
    public static ShellGamepadButton ToButton(ShellInputKey key) => key switch
    {
        ShellInputKey.GamepadLeftShoulder => ShellGamepadButton.LeftShoulder,
        ShellInputKey.GamepadRightShoulder => ShellGamepadButton.RightShoulder,
        ShellInputKey.GamepadLeftTrigger => ShellGamepadButton.LeftTrigger,
        ShellInputKey.GamepadRightTrigger => ShellGamepadButton.RightTrigger,
        ShellInputKey.GamepadX => ShellGamepadButton.X,
        _ => ShellGamepadButton.Other,
    };

    /// <summary>The button a KeyDown names: its Key, else its OriginalKey.</summary>
    public static ShellGamepadButton ToButton(ShellInputKey key, ShellInputKey originalKey)
    {
        ShellGamepadButton button = ToButton(key);
        return button == ShellGamepadButton.Other ? ToButton(originalKey) : button;
    }

    public static ShellGamepadShortcut Resolve(
        ShellGamepadButton button,
        ShellGamepadShortcutContext context)
    {
        ShellGamepadShortcut shortcut = button switch
        {
            ShellGamepadButton.LeftShoulder or
            ShellGamepadButton.LeftTrigger => ShellGamepadShortcut.PreviousSection,
            ShellGamepadButton.RightShoulder or
            ShellGamepadButton.RightTrigger => ShellGamepadShortcut.NextSection,
            ShellGamepadButton.X => ShellGamepadShortcut.ShowGuide,
            _ => ShellGamepadShortcut.None,
        };
        // Overlays, the player, text boxes and open drop-downs keep the button.
        if (context.PlaybackActive ||
            context.PlayerPopupOpen ||
            context.TextInputFocused ||
            context.DropDownOpen ||
            !context.InShellContent)
        {
            return ShellGamepadShortcut.None;
        }
        // A held button repeats KeyDown; one press moves one section.
        return context.Repeat && shortcut != ShellGamepadShortcut.None
            ? ShellGamepadShortcut.Held
            : shortcut;
    }
}
