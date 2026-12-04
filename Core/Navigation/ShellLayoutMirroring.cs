namespace Stremio.Navigation;

/// <summary>
/// The shell's own focus rules are written for the left-to-right layout:
/// Right from the rail enters the route's content, Left from an addon row
/// goes back to the rail. A right-to-left interface language mirrors that
/// layout (the rail sits on the right), so a pressed Left or Right is turned
/// back into the left-to-right direction before those rules read it.
/// </summary>
/// <remarks>
/// XY focus stays geometric in both layouts, as the official web's gamepad
/// navigation is, and LB/RB/LT/RT keep stepping the sections in rail order
/// (ShellGamepadShortcutPolicy), as official does whatever the language.
/// The player keeps the left-to-right layout, so its moves are never mirrored.
/// </remarks>
public static class ShellLayoutMirroring
{
    /// <summary>
    /// <paramref name="pressed"/> as the left-to-right layout reads it: in a
    /// mirrored layout Left and Right trade places; Up and Down never change.
    /// </summary>
    public static ShellNavigationDirection Unmirror(ShellNavigationDirection pressed, bool mirrored) =>
        !mirrored ? pressed : pressed switch
        {
            ShellNavigationDirection.Left => ShellNavigationDirection.Right,
            ShellNavigationDirection.Right => ShellNavigationDirection.Left,
            _ => pressed,
        };
}
