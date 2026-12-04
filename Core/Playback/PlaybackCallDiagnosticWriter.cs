using System;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Stremio.Diagnostics;

namespace Stremio.Playback;

// Optional QA-only sink. UI records fixed scalar data; all serialization and I/O
// run on this background task. Bounded files survive a blocked UI thread.
public sealed class PlaybackCallDiagnosticWriter : IAsyncDisposable
{
    // One snapshot per second. Playback measured ~25 KB/s on Xbox (2x256 KB
    // kept only the last ~17 s of a 237 s run); the 11 MiB that always
    // survives a switch covers 5 minutes up to ~38 KB/s. Disk use <= 12 MiB.
    public const int FileLimitBytes = 1024 * 1024;
    public const int FileCount = 12;
    private readonly PlaybackCallDiagnostics diagnostics;
    private readonly Action<Action> enqueueHeartbeat;
    private readonly string directory;
    private readonly CancellationTokenSource cancellation = new();
    private readonly Task worker;

    public PlaybackCallDiagnosticWriter(PlaybackCallDiagnostics diagnostics,
        Action<Action> enqueueHeartbeat, string directory)
    {
        this.diagnostics = diagnostics;
        this.enqueueHeartbeat = enqueueHeartbeat;
        this.directory = directory;
        worker = Task.Run(RunAsync);
    }

    public async ValueTask DisposeAsync()
    {
        diagnostics.Stop();
        cancellation.Cancel();
        await worker.ConfigureAwait(false);
        cancellation.Dispose();
    }

    private async Task RunAsync()
    {
        var files = new RotatingNdjsonFiles(directory, "calls", FileCount, FileLimitBytes);
        try
        {
            long cursor = 0;
            while (!cancellation.IsCancellationRequested)
            {
                diagnostics.RequestHeartbeat(enqueueHeartbeat);
                PlaybackCallSnapshot snapshot = diagnostics.Capture(cursor);
                byte[] bytes = Serialize(snapshot);
                // The fixed ring makes this impossible in normal operation; fail
                // closed if future schema growth would violate the disk bound.
                if (!await files.AppendAsync(bytes, cancellation.Token).ConfigureAwait(false)) return;
                await files.FlushAsync(cancellation.Token).ConfigureAwait(false);
                cursor = snapshot.LastSequence;
                await Task.Delay(TimeSpan.FromSeconds(1), cancellation.Token).ConfigureAwait(false);
            }
        }
        catch (Exception)
        {
            // Cancellation/storage failure must never fail playback or enqueue
            // unbounded retries. Missing/stopped diagnostics are not a healthy UI.
        }
        finally
        {
            try { await files.DisposeAsync().ConfigureAwait(false); } catch { }
        }
    }

    public static byte[] Serialize(PlaybackCallSnapshot snapshot)
    {
        using var buffer = new MemoryStream();
        using (var json = new Utf8JsonWriter(buffer))
        {
            json.WriteStartObject();
            json.WriteString("schema", "stremio.playback-call-diagnostics.v1");
            json.WriteString("traceId", snapshot.TraceId);
            json.WriteString("utc", snapshot.Utc);
            json.WriteNumber("timestamp", snapshot.Timestamp);
            json.WriteNumber("timestampFrequency", Stopwatch.Frequency);
            json.WriteString("exitSemantics", "scope_exit_not_success");
            json.WriteString("heartbeatSemantics", "dispatcher_callback_without_player_access");
            json.WriteNumber("lastSequence", snapshot.LastSequence);
            json.WriteNumber("earlierEventsUnavailable", snapshot.EarlierEventsUnavailable);
            json.WriteNumber("activeOverflow", snapshot.ActiveOverflow);
            json.WriteNumber("heartbeatSequence", snapshot.HeartbeatSequence);
            json.WriteNumber("heartbeatAcknowledgedTimestamp", snapshot.HeartbeatAcknowledgedTimestamp);
            json.WriteNumber("heartbeatQueuedTimestamp", snapshot.HeartbeatQueuedTimestamp);
            json.WriteNumber("heartbeatEnqueueFailures", snapshot.HeartbeatEnqueueFailures);
            json.WriteNumber("activationManagedThreadId", snapshot.ActivationManagedThreadId);
            json.WriteNumber("heartbeatManagedThreadId", snapshot.HeartbeatManagedThreadId);
            json.WriteString("surfaceProbeMode", snapshot.SurfaceProbeMode switch
            {
                PlaybackSurfaceProbeMode.SourceFirstAttached => "source-first-attached",
                PlaybackSurfaceProbeMode.SourceFirstHeadless => "source-first-headless",
                PlaybackSurfaceProbeMode.AttachFirstDirect => "attach-first-direct",
                PlaybackSurfaceProbeMode.SourceFirstLateAttach => "source-first-late-attach",
                PlaybackSurfaceProbeMode.SourceFirstLateAttachObserveSource => "source-first-late-attach-observe-source",
                PlaybackSurfaceProbeMode.SourceFirstLateAttachRestoreSource => "source-first-late-attach-restore-source",
                PlaybackSurfaceProbeMode.SourceFirstLateAttachRestoreSourceRequestedPlay => "source-first-late-attach-restore-source-requested-play",
                PlaybackSurfaceProbeMode.SourceFirstLateAttachRestoreSourceOwnedSmtc => "source-first-late-attach-restore-source-owned-smtc",
                _ => "ordinary",
            });
            json.WriteString("surfaceProbeModeSemantics", "branch_entered_not_source_or_render_success");
            if (snapshot.LateSurfaceAttachment is { } late) WriteLateSurfaceAttachment(json, late);
            if (snapshot.OwnedSourceBoundary is { } boundary) WriteOwnedSourceBoundary(json, boundary);
            if (snapshot.SourceRestoration is { } restoration) WriteSourceRestoration(json, restoration);
            if (snapshot.RequestedPlaybackIntent is { } intent) WriteRequestedIntent(json, intent,
                snapshot.SurfaceProbeMode == PlaybackSurfaceProbeMode.SourceFirstLateAttachRestoreSourceOwnedSmtc);
            if (snapshot.AutomaticRestoredPlay is { } play) WriteAutomaticRestoredPlay(json, play);
            if (snapshot.SurfaceProbeMode == PlaybackSurfaceProbeMode.SourceFirstLateAttachRestoreSourceOwnedSmtc &&
                snapshot.OwnedSystemCommands is { } owned) WriteOwnedSystemCommands(json, owned);
            WriteEvents(json, "events", snapshot.Events);
            WriteEvents(json, "activeCalls", snapshot.ActiveCalls);
            json.WriteEndObject();
        }
        return buffer.ToArray();
    }

    private static void WriteRequestedIntent(Utf8JsonWriter json, PlaybackSurfaceProbeRequestedIntentObservation value, bool owned = false)
    {
        json.WriteStartObject("requestedPlaybackIntent");
        json.WriteString("semantics", owned
            ? "managed_custom_service_and_owned_smtc_play_pause_not_all_os_commands_or_presented_frames"
            : "managed_custom_service_request_not_all_os_commands_or_presented_frames");
        json.WriteNumber("generation", value.Generation);
        json.WriteNumber("bufferObservationGeneration", value.BufferObservationGeneration);
        json.WriteNumber("timestampFrequency", value.TimestampFrequency);
        json.WriteNumber("revision", value.Revision);
        json.WriteString("request", value.Request.ToString());
        if (value.Reason is { } reason) json.WriteString("reason", reason.ToString()); else json.WriteNull("reason");
        json.WriteString("commandOutcome", value.CommandOutcome.ToString());
        WriteNullableNumber(json, "requestedTimestamp", value.RequestedTimestamp);
        WriteNullableNumber(json, "commandStartedTimestamp", value.CommandStartedTimestamp);
        WriteNullableNumber(json, "commandCompletedTimestamp", value.CommandCompletedTimestamp);
        json.WriteNumber("observedTimestamp", value.ObservedTimestamp);
        json.WriteEndObject();
    }

    private static void WriteAutomaticRestoredPlay(Utf8JsonWriter json, PlaybackSurfaceProbeAutomaticPlayObservation value)
    {
        json.WriteStartObject("automaticRestoredPlay");
        json.WriteString("semantics", "guarded_requested_play_delegate_return_not_presented_frames");
        json.WriteString("phase", value.Phase.ToString());
        json.WriteNumber("generation", value.Generation);
        json.WriteNumber("bufferObservationGeneration", value.BufferObservationGeneration);
        json.WriteNumber("timestampFrequency", value.TimestampFrequency);
        json.WriteNumber("observedTimestamp", value.ObservedTimestamp);
        json.WriteNumber("triggerSourceRestorationObservedTimestamp", value.TriggerSourceRestorationObservedTimestamp);
        WriteNullableNumber(json, "intentRevision", value.IntentRevision);
        json.WriteBoolean("attemptConsumed", value.AttemptConsumed);
        if (value.SkipReason is { } reason) json.WriteString("skipReason", reason.ToString()); else json.WriteNull("skipReason");
        json.WriteString("playOutcome", value.PlayOutcome.ToString());
        WriteNullableNumber(json, "playStartedTimestamp", value.PlayStartedTimestamp);
        WriteNullableNumber(json, "playCompletedTimestamp", value.PlayCompletedTimestamp);
        json.WriteEndObject();
    }

    private static void WriteOwnedSystemCommands(Utf8JsonWriter json, PlaybackSurfaceProbeOwnedCommandObservation value)
    {
        json.WriteStartObject("ownedSystemCommands");
        json.WriteString("semantics", "owned_command_arrival_and_actual_action_not_presented_frames");
        json.WriteNumber("generation", value.Generation);
        json.WriteNumber("bufferObservationGeneration", value.BufferObservationGeneration);
        json.WriteNumber("timestampFrequency", value.TimestampFrequency);
        json.WriteString("ownerPhase", value.Retired ? "Retired" : "Active");
        json.WriteNumber("latestArrivalOrdinal", value.LatestArrivalOrdinal);
        if (value.LatestArrivalKind is { } kind) json.WriteString("latestArrivalKind", kind.ToString()); else json.WriteNull("latestArrivalKind");
        WriteNullableNumber(json, "latestArrivalTimestamp", value.LatestArrivalTimestamp);
        json.WriteNumber("latestExecutionOrdinal", value.LatestExecutionOrdinal);
        json.WriteString("executionPhase", value.ExecutionPhase.ToString());
        WriteNullableNumber(json, "commandStartedTimestamp", value.CommandStartedTimestamp);
        WriteNullableNumber(json, "commandCompletedTimestamp", value.CommandCompletedTimestamp);
        WriteNullableNumber(json, "observedTimestamp", value.ObservedTimestamp);
        json.WriteBoolean("automaticAttemptConsumed", value.AutomaticAttemptConsumed);
        json.WriteBoolean("pendingPause", value.PendingPause);
        json.WriteNumber("outstandingDeferrals", 0);
        if (value.FailureReason is { } failure) json.WriteString("failureReason", failure.ToString()); else json.WriteNull("failureReason");
        json.WriteEndObject();
    }

    private static void WriteSourceRestoration(Utf8JsonWriter json, PlaybackSurfaceProbeSourceRestorationObservation value)
    {
        json.WriteStartObject("sourceRestoration");
        json.WriteString("semantics", "original_item_source_setter_return_not_verified_source_or_presented_frames");
        json.WriteString("phase", value.Phase.ToString());
        json.WriteNumber("generation", value.Generation);
        json.WriteNumber("bufferObservationGeneration", value.BufferObservationGeneration);
        json.WriteNumber("timestampFrequency", value.TimestampFrequency);
        json.WriteNumber("observedTimestamp", value.ObservedTimestamp);
        json.WriteNumber("triggerBoundaryObservedTimestamp", value.TriggerBoundaryObservedTimestamp);
        json.WriteBoolean("attemptConsumed", value.AttemptConsumed);
        json.WriteString("sourceOutcome", value.SourceOutcome.ToString());
        WriteNullableNumber(json, "sourceStartedTimestamp", value.SourceStartedTimestamp);
        WriteNullableNumber(json, "sourceCompletedTimestamp", value.SourceCompletedTimestamp);
        json.WriteEndObject();
    }

    private static void WriteOwnedSourceBoundary(Utf8JsonWriter json, PlaybackSurfaceProbeOwnedSourceBoundaryObservation value)
    {
        json.WriteStartObject("ownedSourceBoundary");
        json.WriteString("semantics", "owned_source_null_across_ui_attach_not_atomic_cause_or_presented_frames");
        json.WriteString("phase", value.Phase.ToString());
        json.WriteNumber("generation", value.Generation);
        json.WriteNumber("bufferObservationGeneration", value.BufferObservationGeneration);
        json.WriteNumber("timestampFrequency", value.TimestampFrequency);
        json.WriteNumber("observedTimestamp", value.ObservedTimestamp);
        json.WriteString("beforeGetterOutcome", value.BeforeGetterOutcome.ToString());
        WriteNullableNumber(json, "beforeStartedTimestamp", value.BeforeStartedTimestamp);
        WriteNullableNumber(json, "beforeCompletedTimestamp", value.BeforeCompletedTimestamp);
        json.WriteString("setterOutcome", value.SetterOutcome.ToString());
        WriteNullableNumber(json, "setterStartedTimestamp", value.SetterStartedTimestamp);
        WriteNullableNumber(json, "setterCompletedTimestamp", value.SetterCompletedTimestamp);
        json.WriteString("afterGetterOutcome", value.AfterGetterOutcome.ToString());
        WriteNullableNumber(json, "afterStartedTimestamp", value.AfterStartedTimestamp);
        WriteNullableNumber(json, "afterCompletedTimestamp", value.AfterCompletedTimestamp);
        json.WriteEndObject();
    }

    private static void WriteLateSurfaceAttachment(Utf8JsonWriter json, PlaybackSurfaceProbeLateAttachmentObservation value)
    {
        json.WriteStartObject("lateSurfaceAttachment");
        json.WriteString("phase", value.Phase.ToString());
        json.WriteString("setterOutcome", value.SetterOutcome.ToString());
        json.WriteString("semantics", "generation_bound_post_open_position_advance_not_presented_frames");
        json.WriteNumber("generation", value.Generation);
        json.WriteNumber("bufferObservationGeneration", value.BufferObservationGeneration);
        json.WriteNumber("timestampFrequency", value.TimestampFrequency);
        json.WriteNumber("observedTimestamp", value.ObservedTimestamp);
        WriteNullableNumber(json, "mediaOpenedTimestamp", value.MediaOpenedTimestamp);
        WriteNullableNumber(json, "baselineStartedTimestamp", value.BaselineStartedTimestamp);
        WriteNullableNumber(json, "baselineCompletedTimestamp", value.BaselineCompletedTimestamp);
        WriteNullableNumber(json, "baselinePositionTicks", value.BaselinePositionTicks);
        WriteNullableNumber(json, "advancedStartedTimestamp", value.AdvancedStartedTimestamp);
        WriteNullableNumber(json, "advancedCompletedTimestamp", value.AdvancedCompletedTimestamp);
        WriteNullableNumber(json, "advancedPositionTicks", value.AdvancedPositionTicks);
        json.WriteEndObject();
    }

    private static void WriteNullableNumber(Utf8JsonWriter json, string name, long? value)
    {
        if (value is { } number) json.WriteNumber(name, number);
        else json.WriteNull(name);
    }

    private static void WriteEvents(Utf8JsonWriter json, string name, PlaybackCallEvent[] events)
    {
        json.WriteStartArray(name);
        foreach (PlaybackCallEvent entry in events)
        {
            json.WriteStartObject();
            json.WriteNumber("sequence", entry.Sequence);
            json.WriteNumber("callId", entry.CallId);
            json.WriteString("kind", entry.Kind.ToString());
            json.WriteString("phase", entry.Entered ? "enter" : "exit");
            json.WriteNumber("timestamp", entry.Timestamp);
            json.WriteNumber("managedThreadId", entry.ManagedThreadId);
            json.WriteNumber("generation", entry.Generation);
            json.WriteEndObject();
        }
        json.WriteEndArray();
    }
}
