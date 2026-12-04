namespace Stremio.Diagnostics;

public readonly record struct FocusWarningObservation(
    bool HasRetainedWarning,
    bool WasRetainedWarningPresentAtSnapshotStart,
    bool IsPageLoaded,
    bool IsShutdownPending,
    bool HasFocusedControl,
    bool IsWithinPage,
    bool IsEnabled,
    bool HasFocus,
    bool IsEffectivelyVisible,
    bool IsInClosedOverlay);

public static class FocusWarningReconciliationPolicy
{
    public static bool ShouldClear(FocusWarningObservation observation) =>
        observation.HasRetainedWarning &&
        observation.WasRetainedWarningPresentAtSnapshotStart &&
        observation.IsPageLoaded &&
        !observation.IsShutdownPending &&
        observation.HasFocusedControl &&
        observation.IsWithinPage &&
        observation.IsEnabled &&
        observation.HasFocus &&
        observation.IsEffectivelyVisible &&
        !observation.IsInClosedOverlay;
}
