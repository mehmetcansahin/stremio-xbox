using System;
using System.Runtime.InteropServices;

namespace Stremio.Lifecycle;

/// <summary>
/// Decides whether a XAML unhandled error raised while the app is being
/// suspended is marked handled instead of ending the app.
/// </summary>
/// <remarks>
/// QA 436 and 466 (dump Stremio.exe.1028.dmp): a Device Portal stop raises
/// Suspending, and while the UI thread waits for the deferral the window is
/// deactivated. Every XAML Popup handles Window.Activated for its whole
/// lifetime and, on deactivation, hides its flyout even when that flyout is
/// already closed. When the managed wrapper of a closed MenuFlyout created in
/// code (in 466 the playback statistics menu) has been collected, XAML cannot rebuild the
/// flyout's peer and fails with E_FAIL inside that handler, with no frame of
/// ours on the stack. Left unhandled, XAML fails fast and the Xbox writes a
/// crash dump for an app that was only being suspended.
/// Only that shape is continued: a COMException with E_FAIL that was never
/// thrown by managed code (no managed stack trace), while suspending.
/// </remarks>
internal static class SuspensionXamlErrorPolicy
{
    public const int UnspecifiedFailure = unchecked((int)0x80004005);

    public static bool CanContinue(bool suspending, Exception? exception) =>
        exception is COMException &&
        CanContinue(
            suspending,
            exception.HResult,
            hasManagedStackTrace: !string.IsNullOrWhiteSpace(exception.StackTrace));

    public static bool CanContinue(bool suspending, int hresult, bool hasManagedStackTrace) =>
        suspending && hresult == UnspecifiedFailure && !hasManagedStackTrace;
}
