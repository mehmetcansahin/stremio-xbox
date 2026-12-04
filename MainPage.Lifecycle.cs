using System;
using System.Threading.Tasks;
using Stremio.Lifecycle;
using Stremio.State;
#if STREMIO_QA_CHANNEL
using Stremio.Diagnostics;
#endif
using Windows.UI.Xaml;

namespace Stremio
{
    // Background release and restore. A shutdown made while the app is in the
    // background (suspend, or the window being hidden) is a release: it stops
    // playback, frees the torrent engine and trims memory. Only
    // LeavingBackground undoes it, never Resuming: the Xbox guide's media
    // panel resumes a suspended app without showing it and suspends it again
    // about 10 s later. The torrent engine then starts on the next torrent
    // play, as after a cold start.
    public sealed partial class MainPage
    {
        private readonly AppBackgroundState backgroundState = new();

        /// <summary>App.EnteredBackground: release early once the window is hidden.</summary>
        internal void EnterBackground()
        {
            backgroundState.EnterBackground();
            // The guide overlays a visible app; that must not stop playback.
            if (Window.Current?.Visible != false)
                return;

            _ = ObserveBackgroundReleaseAsync(ShutdownAsync());
        }

        /// <summary>App.LeavingBackground: undo the background release, if any.</summary>
        internal async void LeaveBackground()
        {
            try
            {
                backgroundState.LeaveBackground();
                ReleaseIdleMediaSession("leaving-background");
                long? generation = backgroundState.BeginRestore();
                if (generation is null)
                    return;

#if STREMIO_QA_CHANNEL
                QaDiagnostics.RecordLifecycle("restore-start", QaDiagnostics.DescribeWindow());
#endif
                Task? pendingShutdown = shutdownOperation.Current;
                if (pendingShutdown is not null)
                {
                    try
                    {
                        await pendingShutdown;
                    }
                    catch (Exception error)
                    {
                        // ShutdownCoreAsync reports its own cleanup failures.
                        System.Diagnostics.Debug.WriteLine(error);
                    }
                }

                // A suspend or hide that began while the shutdown finished owns
                // the released state now.
                if (!backgroundState.TryCompleteRestore(generation.Value))
                {
#if STREMIO_QA_CHANNEL
                    QaDiagnostics.RecordLifecycle("restore-superseded");
#endif
                    return;
                }

                if (pendingShutdown is not null)
                    shutdownOperation.TryReset(pendingShutdown);
                // The state a cold start has: diagnostics ticking, no engine.
                diagnosticsTimer.Start();
                // Clear the released session's phase or error, as the old
                // resume's engine start did, unless a play (e.g. a protocol
                // activation) already began during the wait.
                if (playbackCancellation is null && metadataCancellation is null)
                {
                    State.TransitionTo(
                        PrototypePhase.Idle,
                        Localized("PlatformReadyStatus", "Ready."));
                }
#if STREMIO_QA_CHANNEL
                QaDiagnostics.RecordLifecycle("restore-end");
#endif
            }
            catch (Exception error)
            {
                await AppendRuntimeDiagnosticAsync("Background restore failed", error);
            }
        }

#if STREMIO_QA_CHANNEL
        // The Xbox guide shows a Stremio media panel even after a cold start.
        // Each live MediaPlayer is an SMTC session; this shows whether the
        // app holds one. Read only; it avoids GetForCurrentView, which could
        // itself change what the shell sees.
        internal string DescribeMediaSession()
        {
            try
            {
                Windows.Media.Playback.MediaPlayer? player = PlayerElement.MediaPlayer;
                if (player is null)
                    return $"player=none activePlayback={playbackService.HasActivePlayback}";

                return $"player=attached commands={player.CommandManager.IsEnabled} " +
                    $"state={player.PlaybackSession?.PlaybackState} " +
                    $"source={player.Source is not null} " +
                    $"activePlayback={playbackService.HasActivePlayback}";
            }
            catch (Exception error)
            {
                return "player=" + error.GetType().Name;
            }
        }
#endif

        // MediaPlayerElement's own idle player is a system media session; the
        // Xbox guide turns it into a Stremio media panel that resumes the
        // suspended app hidden. See PlaybackService.ReleaseIdleElementPlayer.
        private void ReleaseIdleMediaSession(string reason)
        {
            try
            {
                if (!playbackService.ReleaseIdleElementPlayer())
                    return;
#if STREMIO_QA_CHANNEL
                QaDiagnostics.RecordLifecycle("idle-player-released", reason);
#endif
            }
            catch (Exception error)
            {
                _ = AppendRuntimeDiagnosticAsync(
                    $"Idle media player release failed ({reason})",
                    error);
            }
        }

        private async Task ObserveBackgroundReleaseAsync(Task shutdown)
        {
            try
            {
                await shutdown;
            }
            catch (Exception error)
            {
                await AppendRuntimeDiagnosticAsync("Background release failed", error);
            }
        }

        // Last step of a background shutdown, on the UI thread while the
        // released pages are still resident: drop cached artwork and give the
        // freed managed heap back to the OS before the app is suspended.
        private void TrimMemoryForBackground()
        {
#if STREMIO_QA_CHANNEL
            long started = System.Diagnostics.Stopwatch.GetTimestamp();
            QaDiagnostics.RecordLifecycle("trim-start");
#endif
            remoteImagePipeline.ClearCache();
            ReleaseIdleMediaSession("background-trim");
            GC.Collect(
                GC.MaxGeneration,
                GCCollectionMode.Aggressive,
                blocking: true,
                compacting: true);
#if STREMIO_QA_CHANNEL
            QaDiagnostics.Record(new QaLifecycleRecord("trim-end", QaDiagnostics.CaptureMemory())
            {
                ElapsedMilliseconds =
                    System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds,
            });
#endif
        }
    }
}
