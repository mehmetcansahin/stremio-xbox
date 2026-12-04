using System;
using Stremio.Lifecycle;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Controls.Primitives;
#if STREMIO_QA_CHANNEL
using System.Threading.Tasks;
using Windows.Storage;
using Windows.UI.Core;
#endif

namespace Stremio;

// Every flyout this page makes in code comes from here, lives as long as the
// page, and is lent again once closed. XAML's Popup of a closed flyout still
// handles window deactivation (the guide, a system dialog, a suspend) and
// hides that flyout again. Once the flyout's managed wrapper has been
// collected, XAML cannot rebuild it and ends the app (QA 436/466, dump
// Stremio.exe.1028.dmp). verify-retained-flyouts forbids any other
// `new MenuFlyout()` or `new Flyout()` in app code.
public sealed partial class MainPage
{
    private enum ShellFlyout
    {
        Profile,
        MediaCard,
        InstalledAddons,
        AddonTypes,
        PlayerMore,
        PlayerSubtitles,
        PlayerAudio,
        PlayerSpeed,
        PlaybackInfo,
        PlaybackStatistics,
        CalendarDay,
    }

    private readonly RetainingPool<ShellFlyout, FlyoutBase> retainedFlyouts = new();

    /// <summary>
    /// A closed menu of <paramref name="kind"/> without items.
    /// <paramref name="initialize"/> runs once, when a new flyout is made, so
    /// flyout-level handlers are attached once and not on every show.
    /// </summary>
    private MenuFlyout RentMenuFlyout(ShellFlyout kind, Action<MenuFlyout>? initialize = null)
    {
        var flyout = (MenuFlyout)retainedFlyouts.Rent(
            kind,
            () => CreateRetainedFlyout(new MenuFlyout(), initialize),
            out bool created);
        if (!created)
            flyout.Items.Clear();
        return flyout;
    }

    /// <summary>
    /// A closed flyout of <paramref name="kind"/>; the caller replaces its content.
    /// <paramref name="initialize"/> runs once, when a new flyout is made.
    /// </summary>
    private Flyout RentFlyout(ShellFlyout kind, Action<Flyout>? initialize = null) =>
        (Flyout)retainedFlyouts.Rent(
            kind,
            () => CreateRetainedFlyout(new Flyout(), initialize),
            out _);

    private TFlyout CreateRetainedFlyout<TFlyout>(TFlyout flyout, Action<TFlyout>? initialize)
        where TFlyout : FlyoutBase
    {
        // Attached first, so a Closed handler below that reopens the same
        // menu already gets this flyout back.
        flyout.Closed += (_, _) =>
        {
            retainedFlyouts.Return(flyout);
#if STREMIO_QA_CHANNEL
            ScheduleQaFlyoutGc();
#endif
        };
        initialize?.Invoke(flyout);
        return flyout;
    }

#if STREMIO_QA_CHANNEL
    private const string QaFlyoutGcMarkerFileName = "qa-flyout-gc.enabled";
    private bool qaFlyoutGcEnabled;

    // QA only. With LocalState\qa-flyout-gc.enabled, a full blocking GC runs
    // after every closed code flyout, so anything a closed flyout left
    // collectable is collected before the next window deactivation.
    private async Task EnableQaFlyoutGcIfRequestedAsync()
    {
        try
        {
            if (await ApplicationData.Current.LocalFolder.TryGetItemAsync(
                    QaFlyoutGcMarkerFileName) is IStorageFile)
            {
                qaFlyoutGcEnabled = true;
                QaDiagnostics.RecordLifecycle("qa-flyout-gc-enabled");
            }
        }
        catch (Exception error)
        {
            App.AppendEarlyDiagnostic($"QA flyout GC unavailable: {error.GetType().Name}");
        }
    }

    private void ScheduleQaFlyoutGc()
    {
        if (!qaFlyoutGcEnabled)
            return;

        // After the close finishes, not inside XAML's Closed dispatch.
        _ = Dispatcher.RunAsync(CoreDispatcherPriority.Low, () =>
        {
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true);
            QaDiagnostics.RecordLifecycle(
                "qa-flyout-gc",
                $"retained={retainedFlyouts.TotalCreated}");
        });
    }
#endif
}
