using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace Stremio.Playback;

// Fixed names deliberately exclude titles, URLs, paths and arbitrary exception text.
public enum PlaybackCallKind
{
    Observation, FastTimeline, GetSession, GetPosition, GetState, GetRanges,
    ReadRanges, GetDuration, GetRate, VideoMetadata, DisplayMetadata,
    SourceCreate, SurfaceAttach, SurfaceDetach, Play, MediaOpenedCallback,
    MediaOpenedUi, AudioSelection, SubtitleSelection,
    PlaybackStateCallback, StopOwnership, EventsDetach, PlayerDispose, SourceDispose,
    PlaybackStateUi, RefreshTimeline, GetVolume, GetMuted,
    AttachedSourceAssign, HeadlessSourceAssign, ProbeSourceClear,
    OwnedSourceBeforeGet, OwnedSourceAfterGet,
    RestoreOwnedSource,
    RequestedPlay, RequestedPause, AutomaticRestoredPlay,
    OwnedCommandArrival, OwnedCommandDisposition, OwnedCommandDispatch, OwnedCommandAction,
    TorrentBufferPrepare, TorrentBufferCaptureInvoke, TorrentBufferApply,
}

public readonly record struct PlaybackCallEvent(long Sequence, long CallId,
    PlaybackCallKind Kind, bool Entered, long Timestamp, int ManagedThreadId,
    long Generation);

public sealed record PlaybackCallSnapshot(string TraceId, long Timestamp, DateTimeOffset Utc,
    long LastSequence, long EarlierEventsUnavailable, long ActiveOverflow,
    long HeartbeatSequence, long HeartbeatAcknowledgedTimestamp,
    long HeartbeatQueuedTimestamp, long HeartbeatEnqueueFailures,
    int ActivationManagedThreadId, int HeartbeatManagedThreadId,
    PlaybackSurfaceProbeMode SurfaceProbeMode,
    PlaybackSurfaceProbeLateAttachmentObservation? LateSurfaceAttachment,
    PlaybackSurfaceProbeOwnedSourceBoundaryObservation? OwnedSourceBoundary,
    PlaybackSurfaceProbeSourceRestorationObservation? SourceRestoration,
    PlaybackSurfaceProbeRequestedIntentObservation? RequestedPlaybackIntent,
    PlaybackSurfaceProbeAutomaticPlayObservation? AutomaticRestoredPlay,
    PlaybackCallEvent[] Events, PlaybackCallEvent[] ActiveCalls,
    PlaybackSurfaceProbeOwnedCommandObservation? OwnedSystemCommands = null);

public sealed class PlaybackCallDiagnostics
{
    // Retain more outer UI scopes alongside nested getters between background
    // flushes. Overwrite remains bounded and explicitly reported.
    public const int EventCapacity = 512;
    public const int ActiveCapacity = 16;
    private readonly object gate = new();
    private readonly string traceId = Guid.NewGuid().ToString("N");
    private readonly int activationManagedThreadId = Environment.CurrentManagedThreadId;
    private readonly PlaybackCallEvent[] events = new PlaybackCallEvent[EventCapacity];
    private readonly PlaybackCallEvent?[] active = new PlaybackCallEvent?[ActiveCapacity];
    private long sequence, nextCallId, activeOverflow, heartbeatSequence;
    private long heartbeatAcknowledged, heartbeatQueued, heartbeatEnqueueFailures;
    private int heartbeatManagedThreadId;
    private PlaybackSurfaceProbeMode surfaceProbeMode;
    private PlaybackSurfaceProbeLateAttachmentObservation? lateSurfaceAttachment;
    private PlaybackSurfaceProbeOwnedSourceBoundaryObservation? ownedSourceBoundary;
    private PlaybackSurfaceProbeSourceRestorationObservation? sourceRestoration;
    private PlaybackSurfaceProbeRequestedIntentObservation? requestedPlaybackIntent;
    private PlaybackSurfaceProbeAutomaticPlayObservation? automaticRestoredPlay;
    private PlaybackSurfaceProbeOwnedCommandObservation? ownedSystemCommands;
    private bool stopped;

    internal void RecordSurfaceProbeStart(PlaybackSurfaceProbeMode mode)
    {
        lock (gate)
        {
            if (!stopped && (mode is PlaybackSurfaceProbeMode.SourceFirstAttached or
                PlaybackSurfaceProbeMode.SourceFirstHeadless or PlaybackSurfaceProbeMode.AttachFirstDirect or
                PlaybackSurfaceProbeMode.SourceFirstLateAttach or PlaybackSurfaceProbeMode.SourceFirstLateAttachObserveSource or
                PlaybackSurfaceProbeMode.SourceFirstLateAttachRestoreSource or PlaybackSurfaceProbeMode.SourceFirstLateAttachRestoreSourceRequestedPlay or
                PlaybackSurfaceProbeMode.SourceFirstLateAttachRestoreSourceOwnedSmtc))
                surfaceProbeMode = mode;
        }
    }

    internal void RecordLateSurfaceAttachment(PlaybackSurfaceProbeLateAttachmentObservation observation)
    {
        lock (gate)
        {
            if (stopped || surfaceProbeMode is not PlaybackSurfaceProbeMode.SourceFirstLateAttach and
                not PlaybackSurfaceProbeMode.SourceFirstLateAttachObserveSource and
                not PlaybackSurfaceProbeMode.SourceFirstLateAttachRestoreSource and
                not PlaybackSurfaceProbeMode.SourceFirstLateAttachRestoreSourceRequestedPlay and
                not PlaybackSurfaceProbeMode.SourceFirstLateAttachRestoreSourceOwnedSmtc) return;
            lateSurfaceAttachment = observation;
        }
    }

    internal void RecordOwnedSourceBoundary(PlaybackSurfaceProbeOwnedSourceBoundaryObservation? observation)
    {
        lock (gate)
        {
            if (stopped || surfaceProbeMode is not PlaybackSurfaceProbeMode.SourceFirstLateAttachObserveSource and
                not PlaybackSurfaceProbeMode.SourceFirstLateAttachRestoreSource and
                not PlaybackSurfaceProbeMode.SourceFirstLateAttachRestoreSourceRequestedPlay and
                not PlaybackSurfaceProbeMode.SourceFirstLateAttachRestoreSourceOwnedSmtc) return;
            ownedSourceBoundary = observation;
        }
    }

    internal void RecordSourceRestoration(PlaybackSurfaceProbeSourceRestorationObservation? observation)
    {
        lock (gate)
        {
            if (stopped || surfaceProbeMode is not PlaybackSurfaceProbeMode.SourceFirstLateAttachRestoreSource and
                not PlaybackSurfaceProbeMode.SourceFirstLateAttachRestoreSourceRequestedPlay and
                not PlaybackSurfaceProbeMode.SourceFirstLateAttachRestoreSourceOwnedSmtc) return;
            sourceRestoration = observation;
        }
    }

    internal void RecordRequestedPlaybackIntent(PlaybackSurfaceProbeRequestedIntentObservation? observation)
    {
        lock (gate)
        {
            if (stopped || surfaceProbeMode is not PlaybackSurfaceProbeMode.SourceFirstLateAttachRestoreSourceRequestedPlay and
                not PlaybackSurfaceProbeMode.SourceFirstLateAttachRestoreSourceOwnedSmtc) return;
            requestedPlaybackIntent = observation;
        }
    }

    internal void RecordAutomaticRestoredPlay(PlaybackSurfaceProbeAutomaticPlayObservation? observation)
    {
        lock (gate)
        {
            if (stopped || surfaceProbeMode is not PlaybackSurfaceProbeMode.SourceFirstLateAttachRestoreSourceRequestedPlay and
                not PlaybackSurfaceProbeMode.SourceFirstLateAttachRestoreSourceOwnedSmtc) return;
            automaticRestoredPlay = observation;
        }
    }

    public Scope Begin(PlaybackCallKind kind, long generation = 0)
    {
        lock (gate)
        {
            if (stopped) return default;
            long id = ++nextCallId;
            var entry = Record(id, kind, true, generation);
            int slot = Array.FindIndex(active, item => item is null);
            if (slot >= 0) active[slot] = entry;
            else activeOverflow++;
            return new Scope(this, id, kind, generation);
        }
    }

    internal void RecordOwnedSystemCommands(PlaybackSurfaceProbeOwnedCommandObservation? observation)
    {
        lock (gate)
        {
            if (stopped || surfaceProbeMode != PlaybackSurfaceProbeMode.SourceFirstLateAttachRestoreSourceOwnedSmtc) return;
            ownedSystemCommands = observation;
        }
    }

    private PlaybackCallEvent Record(long id, PlaybackCallKind kind, bool entered, long generation)
    {
        var entry = new PlaybackCallEvent(++sequence, id, kind, entered,
            Stopwatch.GetTimestamp(), Environment.CurrentManagedThreadId, generation);
        events[(sequence - 1) % EventCapacity] = entry;
        return entry;
    }

    private void End(long id, PlaybackCallKind kind, long generation)
    {
        lock (gate)
        {
            if (stopped) return;
            // Exit means control returned through finally, not COM success.
            Record(id, kind, false, generation);
            for (int i = 0; i < active.Length; i++)
                if (active[i]?.CallId == id) { active[i] = null; break; }
        }
    }

    public void RequestHeartbeat(Action<Action> enqueue)
    {
        long queued;
        lock (gate)
        {
            if (stopped || heartbeatQueued != 0) return;
            queued = heartbeatQueued = Stopwatch.GetTimestamp();
        }
        // Never hold the recorder lock across a dispatcher or a callback.
        try { enqueue(() => AcknowledgeHeartbeat(queued)); }
        catch
        {
            lock (gate)
            {
                if (heartbeatQueued == queued) heartbeatQueued = 0;
                heartbeatEnqueueFailures++;
            }
        }
    }

    private void AcknowledgeHeartbeat(long queued)
    {
        lock (gate)
        {
            if (stopped || heartbeatQueued != queued) return;
            heartbeatAcknowledged = Stopwatch.GetTimestamp();
            heartbeatManagedThreadId = Environment.CurrentManagedThreadId;
            heartbeatQueued = 0;
            heartbeatSequence++;
        }
    }

    public PlaybackCallSnapshot Capture(long afterSequence = 0)
    {
        lock (gate)
        {
            long firstRetained = Math.Max(1, sequence - EventCapacity + 1);
            long first = Math.Max(firstRetained, afterSequence + 1);
            var copied = new List<PlaybackCallEvent>();
            for (long s = first; s <= sequence; s++) copied.Add(events[(s - 1) % EventCapacity]);
            var activeCopy = new List<PlaybackCallEvent>();
            foreach (var item in active) if (item is { } entry) activeCopy.Add(entry);
            return new(traceId, Stopwatch.GetTimestamp(), DateTimeOffset.UtcNow, sequence,
                Math.Max(0, firstRetained - (afterSequence + 1)), activeOverflow,
                heartbeatSequence, heartbeatAcknowledged, heartbeatQueued,
                heartbeatEnqueueFailures, activationManagedThreadId, heartbeatManagedThreadId,
                surfaceProbeMode, lateSurfaceAttachment, ownedSourceBoundary, sourceRestoration,
                requestedPlaybackIntent, automaticRestoredPlay,
                copied.ToArray(), activeCopy.ToArray(), ownedSystemCommands);
        }
    }

    public void Stop() { lock (gate) stopped = true; }

    public readonly struct Scope : IDisposable
    {
        private readonly PlaybackCallDiagnostics? owner;
        private readonly long id, generation;
        private readonly PlaybackCallKind kind;
        internal Scope(PlaybackCallDiagnostics owner, long id, PlaybackCallKind kind, long generation)
            => (this.owner, this.id, this.kind, this.generation) = (owner, id, kind, generation);
        public void Dispose() => owner?.End(id, kind, generation);
    }
}
