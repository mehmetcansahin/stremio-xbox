#if STREMIO_QA_CHANNEL
using System;
using Stremio.Diagnostics;
using Windows.UI.Xaml;

namespace Stremio
{
    public sealed partial class MainPage
    {
        private readonly QaPlaybackSampler qaPlaybackSampler = new();
        private DispatcherTimer? qaPlaybackSampleTimer;

        // Called from Loaded, so launch, browse and every playback kind are
        // covered, not only playback after the torrent engine starts.
        private void InitializeQaDiagnostics()
        {
            if (qaPlaybackSampleTimer is not null)
                return;
            _ = EnableFreezeTraceIfRequestedAsync();
            _ = EnableQaFlyoutGcIfRequestedAsync();
            qaPlaybackSampleTimer = new DispatcherTimer
            {
                Interval = QaPlaybackSampler.Interval,
            };
            qaPlaybackSampleTimer.Tick += QaPlaybackSampleTimer_Tick;
            qaPlaybackSampleTimer.Start();
        }

        // HTTP/HLS playback has no torrent sampler. Capture runs here on the UI
        // thread like the torrent tick's; serialization and I/O happen on the
        // QA log's background writer.
        private void QaPlaybackSampleTimer_Tick(object? sender, object e)
        {
            try
            {
                (long Generation, Uri Source)? playback = playbackService.QaUriPlayback;
                QaDiagnostics.Record(qaPlaybackSampler.Track(
                    playback?.Generation,
                    playback?.Source));
                if (qaPlaybackSampler.IsActive)
                {
                    QaDiagnostics.Record(qaPlaybackSampler.Sample(
                        playbackService.CaptureDiagnosticObservation(qaPlaybackSampler.Stalls)));
                }
            }
            catch (Exception error)
            {
                _ = AppendRuntimeDiagnosticAsync("QA playback sample failed", error);
            }
        }
    }
}
#endif
