using System;
using Stremio.Diagnostics;
using Windows.Media.Playback;
using Windows.UI.Core;

namespace Stremio.Playback;

public sealed partial class PlaybackService
{
    private PlaybackCallDiagnostics? freezeDiagnostics;
    private PlaybackCallDiagnosticWriter? freezeDiagnosticWriter;
    private IPlaybackTimelineReader<MediaPlaybackSession>? freezeTimelineReader;

    // Explicit QA activation only. The caller checks the local opt-in marker.
    // Never called by ordinary playback startup; no global watch/recovery action.
    public void EnableFreezeDiagnostics(string diagnosticDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(diagnosticDirectory);
        if (freezeDiagnostics is not null) return;
        // Capture this on the activating UI thread. The background heartbeat must
        // not re-enter a DependencyObject getter just to obtain its dispatcher.
        CoreDispatcher dispatcher = playerElement.Dispatcher;
        var recorder = new PlaybackCallDiagnostics();
        freezeDiagnostics = recorder;
        freezeTimelineReader = new DiagnosticTimelineReader(this);
        freezeDiagnosticWriter = new PlaybackCallDiagnosticWriter(
            recorder, callback => _ = dispatcher.RunAsync(
                CoreDispatcherPriority.Normal, () => callback()), diagnosticDirectory);
    }

    private PlaybackCallDiagnostics.Scope TraceCall(PlaybackCallKind kind) =>
        freezeDiagnostics?.Begin(kind, activeSession?.Generation ?? 0) ?? default;

    private MediaPlaybackSession ReadControlPlaybackSession(MediaPlayer player)
    {
        using var trace = TraceCall(PlaybackCallKind.GetSession);
        return player.PlaybackSession;
    }

    private MediaPlaybackState? ReadControlPlaybackState()
    {
        MediaPlayer? player = mediaPlayer;
        return player is null ? null : ReadPlaybackState(ReadControlPlaybackSession(player));
    }

    private MediaPlaybackState ReadPlaybackState(MediaPlaybackSession session)
    {
        using var trace = TraceCall(PlaybackCallKind.GetState);
        return session.PlaybackState;
    }

    // Keep the ordinary singleton reader when tracing is disabled. The opt-in
    // wrapper preserves the capture helper's checks, getter order and catches.
    private sealed class DiagnosticTimelineReader(PlaybackService owner) :
        IPlaybackTimelineReader<MediaPlaybackSession>
    {
        public TimeSpan GetPosition(MediaPlaybackSession session)
        {
            using var trace = owner.TraceCall(PlaybackCallKind.GetPosition);
            return session.Position;
        }

        public TimeSpan GetNaturalDuration(MediaPlaybackSession session)
        {
            using var trace = owner.TraceCall(PlaybackCallKind.GetDuration);
            return session.NaturalDuration;
        }
    }

    private PlaybackStallSnapshot CaptureDiagnosticStalls(PlaybackStallDiagnostics stalls,
        MediaPlaybackSession session, double position, bool expected, bool seeking)
    {
        double rate;
        using (TraceCall(PlaybackCallKind.GetRate)) rate = session.PlaybackRate;
        return stalls.Observe(position, rate, expected, seeking);
    }
}
