using System;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;

namespace Stremio;

/// <summary>
/// Initializes the NativeAOT WinRT reference-tracker callback before the first
/// collection can invoke it. The callback is required to be allocation-free
/// while the GC is running, so its singleton must not be constructed lazily
/// from inside the GC callback.
/// </summary>
internal static class NativeAotRuntimeWarmup
{
    private const string CallbackTypeName =
        "System.Runtime.InteropServices.FindReferenceTargetsCallback";

    [DynamicDependency(
        DynamicallyAccessedMemberTypes.All,
        CallbackTypeName,
        "System.Private.CoreLib")]
    internal static void EnsureWinRtReferenceTrackingReady()
    {
        Type? callbackType = Type.GetType(
            $"{CallbackTypeName}, System.Private.CoreLib",
            throwOnError: false);
        if (callbackType is null)
        {
            // The Visual Studio desktop-development target runs on CoreCLR,
            // where the NativeAOT-only callback type is intentionally absent.
            // Keep the strict guard for packaged NativeAOT builds while allowing
            // the debugger-hosted development profile to start normally.
            if (RuntimeFeature.IsDynamicCodeSupported)
                return;

            throw new PlatformNotSupportedException(
                "The NativeAOT WinRT reference-tracker callback type was unavailable.");
        }

        RuntimeHelpers.RunClassConstructor(callbackType.TypeHandle);
    }
}
