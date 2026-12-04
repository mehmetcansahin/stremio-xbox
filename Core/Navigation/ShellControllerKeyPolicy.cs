using System;

namespace Stremio.Navigation;

/// <summary>Who answers a native direction key on Xbox, where raw polling moves focus too.</summary>
public enum ShellNativeDirectionKeyOwner
{
    /// <summary>The focused control's normal key handling.</summary>
    Native,

    /// <summary>The D-pad repeat policy, which shares one press with polling.</summary>
    DPad,

    /// <summary>The analog policy: the key is consumed so native repeat cannot add moves.</summary>
    LeftStick,
}

/// <summary>
/// How controller keys and polled controller state map to focus directions,
/// and which input owns a direction while native keys and raw polling both
/// report it.
/// </summary>
internal static class ShellControllerKeyPolicy
{
    // A stick past this reports as held for native Navigation keys.
    private const double StickOwnsNavigationKeys = 0.2;

    /// <summary>Any controller key; each keeps the shell in controller mode.</summary>
    public static bool IsGamepadInputKey(ShellInputKey key) => key is
        ShellInputKey.NavigationLeft or
        ShellInputKey.NavigationRight or
        ShellInputKey.NavigationUp or
        ShellInputKey.NavigationDown or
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

    /// <summary>A or accept; over the player it first brings back hidden controls.</summary>
    public static bool IsAcceptKey(ShellInputKey key) => key is
        ShellInputKey.GamepadA or ShellInputKey.NavigationAccept;

    public static bool IsDPadDirectionKey(ShellInputKey key) => key is
        ShellInputKey.GamepadDPadLeft or ShellInputKey.GamepadDPadRight or
        ShellInputKey.GamepadDPadUp or ShellInputKey.GamepadDPadDown;

    public static bool IsLeftThumbstickDirectionKey(ShellInputKey key) => key is
        ShellInputKey.GamepadLeftThumbstickLeft or ShellInputKey.GamepadLeftThumbstickRight or
        ShellInputKey.GamepadLeftThumbstickUp or ShellInputKey.GamepadLeftThumbstickDown;

    /// <summary>The generic Navigation keys, which a D-pad, the stick or a remote can raise.</summary>
    public static bool IsNavigationDirectionKey(ShellInputKey key) => key is
        ShellInputKey.NavigationLeft or ShellInputKey.NavigationRight or
        ShellInputKey.NavigationUp or ShellInputKey.NavigationDown;

    /// <summary>The focus direction of a D-pad, left-stick, arrow or Navigation key.</summary>
    public static bool TryGetFocusDirection(ShellInputKey key, out ShellNavigationDirection direction)
    {
        ShellNavigationDirection? mapped = key switch
        {
            ShellInputKey.GamepadDPadLeft or
            ShellInputKey.GamepadLeftThumbstickLeft or
            ShellInputKey.Left or
            ShellInputKey.NavigationLeft => ShellNavigationDirection.Left,
            ShellInputKey.GamepadDPadRight or
            ShellInputKey.GamepadLeftThumbstickRight or
            ShellInputKey.Right or
            ShellInputKey.NavigationRight => ShellNavigationDirection.Right,
            ShellInputKey.GamepadDPadUp or
            ShellInputKey.GamepadLeftThumbstickUp or
            ShellInputKey.Up or
            ShellInputKey.NavigationUp => ShellNavigationDirection.Up,
            ShellInputKey.GamepadDPadDown or
            ShellInputKey.GamepadLeftThumbstickDown or
            ShellInputKey.Down or
            ShellInputKey.NavigationDown => ShellNavigationDirection.Down,
            _ => null,
        };
        direction = mapped.GetValueOrDefault();
        return mapped.HasValue;
    }

    /// <summary>
    /// The D-pad direction of a polled reading; with two held, Up wins, then
    /// Down, Left and Right. The stick is not read here: analog input has
    /// its own deadzone, hysteresis and repeat clock.
    /// </summary>
    public static ShellNavigationDirection? PolledDPadDirection(bool up, bool down, bool left, bool right)
    {
        if (up)
            return ShellNavigationDirection.Up;
        if (down)
            return ShellNavigationDirection.Down;
        if (left)
            return ShellNavigationDirection.Left;
        if (right)
            return ShellNavigationDirection.Right;
        return null;
    }

    /// <summary>
    /// Whether a native key may repeat a direction polling also sees: a
    /// D-pad or left-stick key, or a Navigation key. A, accept and ordinary
    /// keyboard keys are never touched.
    /// </summary>
    public static bool IsPolledDirectionKey(ShellInputKey key, ShellInputKey originalKey) =>
        IsLeftThumbstickDirectionKey(originalKey) || IsLeftThumbstickDirectionKey(key) ||
        IsDPadDirectionKey(originalKey) || IsDPadDirectionKey(key) ||
        IsNavigationDirectionKey(originalKey);

    /// <summary>
    /// Who owns a native direction key, given the polled controller state.
    /// A D-pad key, or a Navigation key while the D-pad is held, goes to the
    /// D-pad policy. Generic Navigation keys may also come from a remote or
    /// D-pad, so they are only claimed for the stick while it actually owns
    /// input; a left-stick key always is.
    /// </summary>
    public static ShellNativeDirectionKeyOwner ResolveNativeDirectionKey(
        ShellInputKey key,
        ShellInputKey originalKey,
        bool dpadHeld,
        bool analogActive,
        double leftStickX,
        double leftStickY)
    {
        bool explicitStickKey = IsLeftThumbstickDirectionKey(originalKey) ||
            IsLeftThumbstickDirectionKey(key);
        bool explicitDPadKey = IsDPadDirectionKey(originalKey) || IsDPadDirectionKey(key);
        bool navigationAlias = IsNavigationDirectionKey(originalKey);
        if (explicitDPadKey || (navigationAlias && dpadHeld))
            return ShellNativeDirectionKeyOwner.DPad;
        if (explicitStickKey || (!dpadHeld &&
            (analogActive ||
             Math.Max(Math.Abs(leftStickX), Math.Abs(leftStickY)) >= StickOwnsNavigationKeys)))
        {
            return ShellNativeDirectionKeyOwner.LeftStick;
        }
        return ShellNativeDirectionKeyOwner.Native;
    }

    /// <summary>The key a D-pad press takes its direction from: Key when it is a D-pad key, else OriginalKey.</summary>
    public static ShellInputKey DPadDirectionKey(ShellInputKey key, ShellInputKey originalKey) =>
        IsDPadDirectionKey(key) ? key : originalKey;

    /// <summary>
    /// The item an open drop-down selects for a polled Up or Down: one step,
    /// clamped to the list. Null for Left/Right or an empty list.
    /// </summary>
    public static int? StepDropDownSelection(int selectedIndex, int itemCount, ShellNavigationDirection direction)
    {
        if (direction is not (ShellNavigationDirection.Up or ShellNavigationDirection.Down) ||
            itemCount <= 0)
        {
            return null;
        }
        int delta = direction == ShellNavigationDirection.Up ? -1 : 1;
        return Math.Clamp(selectedIndex + delta, 0, itemCount - 1);
    }

    /// <summary>
    /// The value an engaged slider takes for a polled Left or Right: one
    /// SmallChange (1 when it has none), clamped to its range. Null for Up/Down.
    /// </summary>
    public static double? StepEngagedSlider(
        double value,
        double smallChange,
        double minimum,
        double maximum,
        ShellNavigationDirection direction)
    {
        if (direction is not (ShellNavigationDirection.Left or ShellNavigationDirection.Right))
            return null;
        double delta = smallChange > 0 ? smallChange : 1;
        return Math.Clamp(
            value + (direction == ShellNavigationDirection.Left ? -delta : delta),
            minimum,
            maximum);
    }
}
