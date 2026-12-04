using System;

namespace Stremio.Navigation;

internal static class ShellInputModePolicy
{
    public static bool HasControllerActivity(
        bool hasPressedButtons,
        double leftTrigger,
        double rightTrigger,
        double leftStickX,
        double leftStickY,
        double rightStickX,
        double rightStickY) =>
        hasPressedButtons ||
        leftTrigger > 0.1 || rightTrigger > 0.1 ||
        Math.Abs(leftStickX) >= 0.2 || Math.Abs(leftStickY) >= 0.2 ||
        Math.Abs(rightStickX) >= 0.2 || Math.Abs(rightStickY) >= 0.2;

    public static bool ShouldActivatePointerInput(
        bool isWindowActive,
        int mouseDeltaX,
        int mouseDeltaY,
        TimeSpan sinceControllerInput) =>
        isWindowActive &&
        (mouseDeltaX != 0 || mouseDeltaY != 0) &&
        sinceControllerInput >= TimeSpan.FromMilliseconds(250);
}
