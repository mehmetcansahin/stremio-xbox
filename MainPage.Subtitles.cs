using System;
using Stremio.Playback;
using Stremio.Presentation;
using Stremio.Settings;
using Windows.Foundation;
using Windows.UI.Core;
using Windows.UI.Xaml;

namespace Stremio;

public sealed partial class MainPage
{
    private SubtitleOverlayPresenter? subtitleOverlayPresenter;
    private bool subtitleOverlayLayoutQueued;
    private long subtitleOverlayGeneration;
    private long subtitleControlsVisibilityToken;
    private long subtitleSurfaceVisibilityToken;

    private void InitializeSubtitleOverlay()
    {
        if (subtitleOverlayPresenter is not null)
            return;

        subtitleOverlayGeneration++;
        subtitleOverlayPresenter = new SubtitleOverlayPresenter(SubtitleOverlayLayer);
        subtitleOverlayPresenter.TopCuesSizeChanged += SubtitleOverlay_TopCuesSizeChanged;
        playbackService.SubtitlePresentationChanged += PlaybackService_SubtitlePresentationChanged;
        SubtitleOverlayLayer.SizeChanged += SubtitleOverlay_SizeChanged;
        PlayerControlsContent.SizeChanged += SubtitleOverlay_SizeChanged;
        // Also catches padding and safe-area changes that move controls without
        // changing their measured size. The presenter ignores unchanged layouts.
        PlayerControlsContent.LayoutUpdated += SubtitleControls_LayoutUpdated;
        subtitleControlsVisibilityToken = PlayerControlsOverlay.RegisterPropertyChangedCallback(
            VisibilityProperty, SubtitleVisibility_Changed);
        subtitleSurfaceVisibilityToken = PlayerSurface.RegisterPropertyChangedCallback(
            VisibilityProperty, SubtitleVisibility_Changed);
        UpdateSubtitleOverlay();
    }

    private void ShutdownSubtitleOverlay()
    {
        subtitleOverlayGeneration++;
        subtitleOverlayLayoutQueued = false;
        if (subtitleOverlayPresenter is null)
            return;

        playbackService.SubtitlePresentationChanged -= PlaybackService_SubtitlePresentationChanged;
        SubtitleOverlayLayer.SizeChanged -= SubtitleOverlay_SizeChanged;
        PlayerControlsContent.SizeChanged -= SubtitleOverlay_SizeChanged;
        PlayerControlsContent.LayoutUpdated -= SubtitleControls_LayoutUpdated;
        PlayerControlsOverlay.UnregisterPropertyChangedCallback(
            VisibilityProperty, subtitleControlsVisibilityToken);
        PlayerSurface.UnregisterPropertyChangedCallback(
            VisibilityProperty, subtitleSurfaceVisibilityToken);
        subtitleOverlayPresenter.TopCuesSizeChanged -= SubtitleOverlay_TopCuesSizeChanged;
        subtitleOverlayPresenter.Dispose();
        subtitleOverlayPresenter = null;
    }

    private void PlaybackService_SubtitlePresentationChanged(object? sender, EventArgs e) =>
        UpdateSubtitleOverlay();

    private void SubtitleOverlay_SizeChanged(object sender, SizeChangedEventArgs e) =>
        QueueSubtitleOverlayLayout();

    private void SubtitleOverlay_TopCuesSizeChanged(object? sender, EventArgs e) =>
        PlacePlayerTrackStatus();

    private void SubtitleControls_LayoutUpdated(object? sender, object e) =>
        UpdateSubtitleOverlay();

    private void SubtitleVisibility_Changed(DependencyObject sender, DependencyProperty property)
    {
        UpdateSubtitleOverlay();
        QueueSubtitleOverlayLayout();
    }

    private void QueueSubtitleOverlayLayout()
    {
        if (subtitleOverlayPresenter is null || subtitleOverlayLayoutQueued)
            return;
        subtitleOverlayLayoutQueued = true;
        long generation = subtitleOverlayGeneration;
        _ = Dispatcher.RunAsync(CoreDispatcherPriority.Normal, () =>
        {
            if (generation != subtitleOverlayGeneration)
                return;
            subtitleOverlayLayoutQueued = false;
            UpdateSubtitleOverlay();
        });
    }

    private void UpdateSubtitleOverlay()
    {
        if (subtitleOverlayPresenter is null)
            return;
        if (PlayerSurface.Visibility != Visibility.Visible)
        {
            subtitleOverlayPresenter.Clear();
            PlacePlayerTrackStatus();
            return;
        }

        double? controlsTop = null;
        if (PlayerControlsOverlay.Visibility == Visibility.Visible &&
            PlayerControlsContent.ActualHeight > 0)
        {
            controlsTop = PlayerControlsContent.TransformToVisual(SubtitleOverlayLayer)
                .TransformPoint(new Point(0, 0)).Y;
        }

        var context = new SubtitleLayoutContext(
            SubtitleOverlayLayer.ActualWidth,
            SubtitleOverlayLayer.ActualHeight,
            shellLayout?.PlayerSafeInsets ?? default,
            playbackService.SubtitleSizePercent,
            shellLayout?.TextScaleFactor ?? 1,
            controlsTop);
        if (!SubtitleLayoutPolicy.TryResolve(context, out SubtitleLayoutMetrics? layout) || layout is null)
        {
            subtitleOverlayPresenter.Clear();
            PlacePlayerTrackStatus();
            return;
        }

        StremioSubtitleAppearance appearance = StremioSubtitleStyle.Resolve(userSettings);
        subtitleOverlayPresenter.Update(playbackService.SubtitlePresentation, layout,
            appearance.Foreground, appearance.Background, appearance.Outline,
            appearance.ShadowEnabled, appearance.OutlineEnabled, userSettings.SubtitleBold);
        // A new top inset moves top cues without resizing them.
        PlacePlayerTrackStatus();
    }
}
