using System;
using System.Threading;

namespace Stremio.Playback;

public enum PlaybackSurfaceProbeLateAttachmentPhase
{
    WaitingForMediaOpened, WaitingForAdvance, Attempted, Returned, Failed, Invalidated,
}

public enum PlaybackSurfaceProbeLateAttachmentSetterOutcome
{
    NotAttempted, Pending, Returned, Failed,
}

public readonly record struct PlaybackSurfaceProbeLateAttachmentObservation(
    PlaybackSurfaceProbeLateAttachmentPhase Phase, PlaybackSurfaceProbeLateAttachmentSetterOutcome SetterOutcome, long Generation,
    long BufferObservationGeneration, long TimestampFrequency, long ObservedTimestamp,
    long? MediaOpenedTimestamp, long? BaselineStartedTimestamp, long? BaselineCompletedTimestamp,
    long? BaselinePositionTicks, long? AdvancedStartedTimestamp, long? AdvancedCompletedTimestamp,
    long? AdvancedPositionTicks);

internal readonly record struct PlaybackSurfaceProbeLateAttachmentContext<TPlayer, TSession>(
    TPlayer? Player, TSession? Session, long Generation, long BufferObservationGeneration,
    bool IsCurrent, bool IsSeeking, bool IsInitialResumePending)
    where TPlayer : class where TSession : class;

public enum PlaybackSurfaceProbeOwnedSourceBoundaryPhase { Waiting, BeforeGetter, Setter, AfterGetter, Completed, Invalidated }
public enum PlaybackSurfaceProbeOwnedSourceGetterOutcome { NotRead, Pending, Null, NonNull, Unavailable }
public readonly record struct PlaybackSurfaceProbeOwnedSourceBoundaryObservation(
    PlaybackSurfaceProbeOwnedSourceBoundaryPhase Phase, long Generation, long BufferObservationGeneration,
    long TimestampFrequency, long ObservedTimestamp,
    PlaybackSurfaceProbeOwnedSourceGetterOutcome BeforeGetterOutcome, long? BeforeStartedTimestamp, long? BeforeCompletedTimestamp,
    PlaybackSurfaceProbeLateAttachmentSetterOutcome SetterOutcome, long? SetterStartedTimestamp, long? SetterCompletedTimestamp,
    PlaybackSurfaceProbeOwnedSourceGetterOutcome AfterGetterOutcome, long? AfterStartedTimestamp, long? AfterCompletedTimestamp);

public enum PlaybackSurfaceProbeSourceRestorationPhase { Waiting, SourceSet, Completed, Failed, Invalidated }
public readonly record struct PlaybackSurfaceProbeSourceRestorationObservation(
    PlaybackSurfaceProbeSourceRestorationPhase Phase, long Generation, long BufferObservationGeneration,
    long TimestampFrequency, long ObservedTimestamp, long TriggerBoundaryObservedTimestamp, bool AttemptConsumed,
    PlaybackSurfaceProbeLateAttachmentSetterOutcome SourceOutcome, long? SourceStartedTimestamp, long? SourceCompletedTimestamp);

public enum PlaybackSurfaceProbeRequestedPlayback { Unknown, Play, Pause }
public enum PlaybackSurfaceProbeRequestReason { InitialPlay, Toggle, Pause, SystemPlay, SystemPause }
public enum PlaybackSurfaceProbeCommandOutcome { NotInvoked, Pending, Returned, Failed, Invalidated }
public readonly record struct PlaybackSurfaceProbeRequestedIntentObservation(
    long Generation, long BufferObservationGeneration, long TimestampFrequency, long Revision,
    PlaybackSurfaceProbeRequestedPlayback Request, PlaybackSurfaceProbeRequestReason? Reason,
    PlaybackSurfaceProbeCommandOutcome CommandOutcome, long? RequestedTimestamp,
    long? CommandStartedTimestamp, long? CommandCompletedTimestamp, long ObservedTimestamp);
public enum PlaybackSurfaceProbeAutomaticPlayPhase { Waiting, Play, Completed, Skipped, Failed, Invalidated }
public enum PlaybackSurfaceProbeAutomaticPlaySkipReason { NoReturnedPlayRequest, CurrentOwnerOrRevisionChanged, UnsafeClock }
public readonly record struct PlaybackSurfaceProbeAutomaticPlayObservation(
    PlaybackSurfaceProbeAutomaticPlayPhase Phase, long Generation, long BufferObservationGeneration,
    long TimestampFrequency, long ObservedTimestamp, long TriggerSourceRestorationObservedTimestamp,
    long? IntentRevision, bool AttemptConsumed, PlaybackSurfaceProbeAutomaticPlaySkipReason? SkipReason,
    PlaybackSurfaceProbeLateAttachmentSetterOutcome PlayOutcome, long? PlayStartedTimestamp, long? PlayCompletedTimestamp);

// One explicit QA lease. Only managed values copied by existing UI reads enter
// this gate; there is no timer, getter, dispatch, elapsed trigger or native poll.
internal sealed class PlaybackSurfaceProbeLateAttachment<TPlayer, TSession>
    where TPlayer : class where TSession : class
{
    private readonly TPlayer player;
    private readonly TSession session;
    private readonly PlaybackSurfaceProbeLease<TPlayer> lease;
    private readonly CancellationToken cancellationToken;
    private PlaybackSurfaceProbeLateAttachmentObservation observation;
    private bool eligible;
    private PlaybackSurfaceProbeOwnedSourceBoundaryObservation? ownedSourceBoundary;
    private PlaybackSurfaceProbeSourceRestorationObservation? sourceRestoration;
    private bool restorationAttemptConsumed;
    private PlaybackSurfaceProbeRequestedIntentObservation? requestedIntent;
    private PlaybackSurfaceProbeAutomaticPlayObservation? automaticPlay;
    private bool automaticPlayAttemptConsumed;

    public PlaybackSurfaceProbeLateAttachment(TPlayer player, TSession session,
        PlaybackSurfaceProbeLease<TPlayer> lease, long generation,
        long bufferObservationGeneration, long timestampFrequency, long timestamp,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(player);
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(lease);
        if (generation <= 0 || bufferObservationGeneration < 0 || timestampFrequency <= 0 || timestamp < 0)
            throw new ArgumentOutOfRangeException(nameof(generation));
        this.player = player;
        this.session = session;
        this.lease = lease;
        this.cancellationToken = cancellationToken;
        observation = new(PlaybackSurfaceProbeLateAttachmentPhase.WaitingForMediaOpened,
            PlaybackSurfaceProbeLateAttachmentSetterOutcome.NotAttempted,
            generation, bufferObservationGeneration, timestampFrequency, timestamp,
            null, null, null, null, null, null, null);
    }

    public PlaybackSurfaceProbeLateAttachmentObservation Observation => observation;
    public long? MediaOpenedTimestamp => observation.MediaOpenedTimestamp;
    public PlaybackSurfaceProbeOwnedSourceBoundaryObservation? OwnedSourceBoundary => ownedSourceBoundary;
    public PlaybackSurfaceProbeSourceRestorationObservation? SourceRestoration => sourceRestoration;
    public PlaybackSurfaceProbeRequestedIntentObservation? RequestedIntent => requestedIntent;
    public PlaybackSurfaceProbeAutomaticPlayObservation? AutomaticPlay => automaticPlay;
    public long RequestedIntentRevision => requestedIntent?.Revision ?? 0;
    private bool IsTerminal => observation.Phase is PlaybackSurfaceProbeLateAttachmentPhase.Attempted or
        PlaybackSurfaceProbeLateAttachmentPhase.Returned or PlaybackSurfaceProbeLateAttachmentPhase.Failed or
        PlaybackSurfaceProbeLateAttachmentPhase.Invalidated;

    private bool MatchesOwner(PlaybackSurfaceProbeLateAttachmentContext<TPlayer, TSession> context) =>
        context.IsCurrent && ReferenceEquals(context.Player, player) && ReferenceEquals(context.Session, session) &&
        context.Generation == observation.Generation && context.BufferObservationGeneration >= 0 && lease.IsOwner(player);

    public bool PublishIfCurrent(PlaybackSurfaceProbeLateAttachment<TPlayer, TSession>? current,
        PlaybackSurfaceProbeLateAttachmentContext<TPlayer, TSession> context,
        Action<PlaybackSurfaceProbeLateAttachmentObservation> publish)
    {
        ArgumentNullException.ThrowIfNull(publish);
        if (!ReferenceEquals(current, this) || !MatchesOwner(context) ||
            context.BufferObservationGeneration != observation.BufferObservationGeneration) return false;
        publish(observation);
        return true;
    }

    public void Invalidate()
    {
        eligible = false;
        observation = observation with { Phase = PlaybackSurfaceProbeLateAttachmentPhase.Invalidated };
        if (ownedSourceBoundary is { } boundary)
            ownedSourceBoundary = boundary with { Phase = PlaybackSurfaceProbeOwnedSourceBoundaryPhase.Invalidated };
        if (sourceRestoration is { } restoration)
            sourceRestoration = restoration with { Phase = PlaybackSurfaceProbeSourceRestorationPhase.Invalidated };
        if (requestedIntent is { } intent)
            requestedIntent = intent with { CommandOutcome = PlaybackSurfaceProbeCommandOutcome.Invalidated };
        if (automaticPlay is { } play)
            automaticPlay = play with { Phase = PlaybackSurfaceProbeAutomaticPlayPhase.Invalidated };
    }

    private void ResetBaseline()
    {
        eligible = false;
        observation = observation with
        {
            Phase = observation.MediaOpenedTimestamp is null
                ? PlaybackSurfaceProbeLateAttachmentPhase.WaitingForMediaOpened
                : PlaybackSurfaceProbeLateAttachmentPhase.WaitingForAdvance,
            BaselineStartedTimestamp = null, BaselineCompletedTimestamp = null, BaselinePositionTicks = null,
            AdvancedStartedTimestamp = null, AdvancedCompletedTimestamp = null, AdvancedPositionTicks = null,
        };
    }

    private bool CheckOwner(PlaybackSurfaceProbeLateAttachmentContext<TPlayer, TSession> context)
    {
        if (IsTerminal) return false;
        if (cancellationToken.IsCancellationRequested || !MatchesOwner(context))
        {
            Invalidate();
            return false;
        }
        if (context.BufferObservationGeneration != observation.BufferObservationGeneration)
        {
            if (context.BufferObservationGeneration < observation.BufferObservationGeneration)
            {
                Invalidate();
                return false;
            }
            observation = observation with { BufferObservationGeneration = context.BufferObservationGeneration };
            ResetBaseline();
        }
        return true;
    }

    public void MarkMediaOpened(PlaybackSurfaceProbeLateAttachmentContext<TPlayer, TSession> context, long timestamp)
    {
        if (!CheckOwner(context) || observation.MediaOpenedTimestamp is not null) return;
        if (timestamp < observation.ObservedTimestamp) { Invalidate(); return; }
        observation = observation with { MediaOpenedTimestamp = timestamp, ObservedTimestamp = timestamp };
        ResetBaseline();
    }

    public void RejectSample(PlaybackSurfaceProbeLateAttachmentContext<TPlayer, TSession> context, long timestamp)
    {
        if (!CheckOwner(context)) return;
        if (timestamp >= observation.ObservedTimestamp)
            observation = observation with { ObservedTimestamp = timestamp };
        ResetBaseline();
    }

    public bool Observe(PlaybackSurfaceProbeLateAttachmentContext<TPlayer, TSession> before,
        PlaybackSurfaceProbeLateAttachmentContext<TPlayer, TSession> after,
        long? mediaOpenedBeforeReads, long startedTimestamp, long completedTimestamp,
        bool playing, TimeSpan position, double rate)
    {
        if (!CheckOwner(after)) return false;
        eligible = false;
        if (!MatchesOwner(before) || before.BufferObservationGeneration != after.BufferObservationGeneration ||
            before.IsSeeking || after.IsSeeking || before.IsInitialResumePending || after.IsInitialResumePending ||
            mediaOpenedBeforeReads is null || mediaOpenedBeforeReads != observation.MediaOpenedTimestamp ||
            startedTimestamp < mediaOpenedBeforeReads || completedTimestamp < startedTimestamp ||
            startedTimestamp < observation.ObservedTimestamp || position.Ticks < 0 ||
            !double.IsFinite(rate) || rate <= 0 || !playing)
        {
            RejectSample(after, completedTimestamp);
            return false;
        }
        observation = observation with { ObservedTimestamp = completedTimestamp };
        if (observation.BaselineCompletedTimestamp is { } previousTimestamp &&
            (startedTimestamp <= previousTimestamp || position.Ticks < observation.BaselinePositionTicks))
        {
            ResetBaseline();
            return false;
        }
        if (observation.BaselinePositionTicks is { } baseline && position.Ticks > baseline)
        {
            observation = observation with { AdvancedStartedTimestamp = startedTimestamp,
                AdvancedCompletedTimestamp = completedTimestamp, AdvancedPositionTicks = position.Ticks };
            eligible = true;
            return true;
        }
        // A repeated position becomes the latest baseline: only consecutive
        // fresh eligible observations may supply the positive difference.
        observation = observation with { BaselineStartedTimestamp = startedTimestamp,
            BaselineCompletedTimestamp = completedTimestamp, BaselinePositionTicks = position.Ticks,
            AdvancedStartedTimestamp = null, AdvancedCompletedTimestamp = null, AdvancedPositionTicks = null };
        return false;
    }

    public Exception? TryAttach(Func<PlaybackSurfaceProbeLateAttachmentContext<TPlayer, TSession>> captureContext,
        Action<TPlayer> attachSurface, Action publish)
    {
        ArgumentNullException.ThrowIfNull(captureContext);
        ArgumentNullException.ThrowIfNull(attachSurface);
        ArgumentNullException.ThrowIfNull(publish);
        var before = captureContext();
        if (!CheckOwner(before)) { publish(); return null; }
        if (before.IsSeeking || before.IsInitialResumePending) { ResetBaseline(); publish(); return null; }
        if (!eligible) { publish(); return null; }
        eligible = false;
        observation = observation with { Phase = PlaybackSurfaceProbeLateAttachmentPhase.Attempted,
            SetterOutcome = PlaybackSurfaceProbeLateAttachmentSetterOutcome.Pending };
        publish();
        Exception? error = null;
        try
        {
            if (!lease.TryAttachRetained(player, attachSurface)) { Invalidate(); publish(); return null; }
        }
        catch (Exception failure) { error = failure; }
        var after = captureContext();
        if (observation.Phase != PlaybackSurfaceProbeLateAttachmentPhase.Attempted ||
            cancellationToken.IsCancellationRequested || !MatchesOwner(after) ||
            after.BufferObservationGeneration != observation.BufferObservationGeneration ||
            after.IsSeeking || after.IsInitialResumePending)
        {
            Invalidate();
            publish();
            return null;
        }
        observation = observation with { Phase = error is null
            ? PlaybackSurfaceProbeLateAttachmentPhase.Returned : PlaybackSurfaceProbeLateAttachmentPhase.Failed,
            SetterOutcome = error is null ? PlaybackSurfaceProbeLateAttachmentSetterOutcome.Returned
                : PlaybackSurfaceProbeLateAttachmentSetterOutcome.Failed };
        publish();
        return error;
    }

    // Separate explicit observational arm. The accepted TryAttach above stays
    // unchanged; getter callbacks return only a null bit, never a source object.
    public Exception? TryAttachWithSourceObservation(
        Func<PlaybackSurfaceProbeLateAttachmentContext<TPlayer, TSession>> captureContext,
        Func<PlaybackSurfaceProbeLateAttachment<TPlayer, TSession>?> captureReadiness,
        Func<TPlayer, bool, bool> sourceIsNull, Action<TPlayer> attachSurface, Action publish, Func<long> timestamp)
    {
        ArgumentNullException.ThrowIfNull(captureContext);
        ArgumentNullException.ThrowIfNull(captureReadiness);
        ArgumentNullException.ThrowIfNull(sourceIsNull);
        ArgumentNullException.ThrowIfNull(attachSurface);
        ArgumentNullException.ThrowIfNull(publish);
        ArgumentNullException.ThrowIfNull(timestamp);
        var initial = captureContext();
        if (!ReferenceEquals(captureReadiness(), this)) { Invalidate(); publish(); return null; }
        if (!CheckOwner(initial)) { publish(); return null; }
        if (initial.IsSeeking || initial.IsInitialResumePending) { ResetBaseline(); publish(); return null; }
        if (!eligible) { publish(); return null; }
        eligible = false;
        observation = observation with { Phase = PlaybackSurfaceProbeLateAttachmentPhase.Attempted,
            SetterOutcome = PlaybackSurfaceProbeLateAttachmentSetterOutcome.Pending };
        ownedSourceBoundary = new(PlaybackSurfaceProbeOwnedSourceBoundaryPhase.Waiting, observation.Generation,
            observation.BufferObservationGeneration, observation.TimestampFrequency, observation.ObservedTimestamp,
            PlaybackSurfaceProbeOwnedSourceGetterOutcome.NotRead, null, null,
            PlaybackSurfaceProbeLateAttachmentSetterOutcome.NotAttempted, null, null,
            PlaybackSurfaceProbeOwnedSourceGetterOutcome.NotRead, null, null);
        bool setterInvoked = false;
        Exception? setterError = null;

        bool Current()
        {
            var context = captureContext();
            if (ReferenceEquals(captureReadiness(), this) &&
                observation.Phase == PlaybackSurfaceProbeLateAttachmentPhase.Attempted &&
                !cancellationToken.IsCancellationRequested && MatchesOwner(context) &&
                context.BufferObservationGeneration == observation.BufferObservationGeneration &&
                !context.IsSeeking && !context.IsInitialResumePending) return true;
            Invalidate(); publish(); return false;
        }
        long? Stamp()
        {
            if (!Current()) return null;
            long clock = timestamp();
            if (!Current()) return null;
            if (clock < ownedSourceBoundary!.Value.ObservedTimestamp)
            { Invalidate(); publish(); return null; }
            return clock;
        }
        bool ReadSource(bool before)
        {
            if (Stamp() is not { } started) return false;
            var boundary = ownedSourceBoundary!.Value;
            ownedSourceBoundary = before ? boundary with
            { Phase = PlaybackSurfaceProbeOwnedSourceBoundaryPhase.BeforeGetter,
                ObservedTimestamp = started, BeforeGetterOutcome = PlaybackSurfaceProbeOwnedSourceGetterOutcome.Pending,
                BeforeStartedTimestamp = started } : boundary with
            { Phase = PlaybackSurfaceProbeOwnedSourceBoundaryPhase.AfterGetter,
                ObservedTimestamp = started, AfterGetterOutcome = PlaybackSurfaceProbeOwnedSourceGetterOutcome.Pending,
                AfterStartedTimestamp = started };
            publish();
            if (!Current()) return false;
            PlaybackSurfaceProbeOwnedSourceGetterOutcome result;
            try { result = sourceIsNull(player, before) ? PlaybackSurfaceProbeOwnedSourceGetterOutcome.Null
                : PlaybackSurfaceProbeOwnedSourceGetterOutcome.NonNull; }
            catch (Exception) { result = PlaybackSurfaceProbeOwnedSourceGetterOutcome.Unavailable; }
            if (Stamp() is not { } completed) return false;
            boundary = ownedSourceBoundary!.Value;
            ownedSourceBoundary = before ? boundary with { ObservedTimestamp = completed,
                BeforeGetterOutcome = result, BeforeCompletedTimestamp = completed } : boundary with
            { ObservedTimestamp = completed, AfterGetterOutcome = result, AfterCompletedTimestamp = completed };
            publish(); return Current();
        }

        // Lease consumes attachmentAttempted before entering this callback, so
        // partial/aborted diagnostics still belong to ordinary lease cleanup.
        if (!lease.TryAttachRetained(player, _ =>
        {
            publish();
            if (!Current() || !ReadSource(before: true) || Stamp() is not { } started) return;
            ownedSourceBoundary = ownedSourceBoundary!.Value with
            { Phase = PlaybackSurfaceProbeOwnedSourceBoundaryPhase.Setter, ObservedTimestamp = started,
                SetterOutcome = PlaybackSurfaceProbeLateAttachmentSetterOutcome.Pending, SetterStartedTimestamp = started };
            publish();
            if (!Current()) return;
            setterInvoked = true;
            try { attachSurface(player); }
            catch (Exception failure) { setterError = failure; }
            if (Stamp() is not { } completed) return;
            ownedSourceBoundary = ownedSourceBoundary!.Value with { ObservedTimestamp = completed,
                SetterOutcome = setterError is null ? PlaybackSurfaceProbeLateAttachmentSetterOutcome.Returned
                    : PlaybackSurfaceProbeLateAttachmentSetterOutcome.Failed, SetterCompletedTimestamp = completed };
            publish();
            if (!Current()) return;
            if (setterError is null && !ReadSource(before: false)) return;
            ownedSourceBoundary = ownedSourceBoundary!.Value with { Phase = PlaybackSurfaceProbeOwnedSourceBoundaryPhase.Completed };
            publish();
        })) { Invalidate(); publish(); return null; }
        if (!Current() || !setterInvoked) { Invalidate(); publish(); return null; }
        observation = observation with { Phase = setterError is null
            ? PlaybackSurfaceProbeLateAttachmentPhase.Returned : PlaybackSurfaceProbeLateAttachmentPhase.Failed,
            SetterOutcome = setterError is null ? PlaybackSurfaceProbeLateAttachmentSetterOutcome.Returned
                : PlaybackSurfaceProbeLateAttachmentSetterOutcome.Failed };
        publish();
        // Publication can reenter retirement; never fault a replacement session.
        var final = captureContext();
        return ReferenceEquals(captureReadiness(), this) && !final.IsSeeking && !final.IsInitialResumePending &&
            CanNotifyFailure(this, final) ? setterError : null;
    }

    // SOURCE-ONLY QA arm: a distinct attempt, not another attachment/Play or a
    // verified post-write Source getter. The accepted attachment methods stay intact.
    public Exception? TryRestoreOwnedSource(
        Func<PlaybackSurfaceProbeLateAttachmentContext<TPlayer, TSession>> captureContext,
        Func<PlaybackSurfaceProbeLateAttachment<TPlayer, TSession>?> captureReadiness,
        Func<bool> originalItemCurrent, Action<TPlayer> restoreSource, Action publish, Func<long> timestamp)
    {
        ArgumentNullException.ThrowIfNull(captureContext);
        ArgumentNullException.ThrowIfNull(captureReadiness);
        ArgumentNullException.ThrowIfNull(originalItemCurrent);
        ArgumentNullException.ThrowIfNull(restoreSource);
        ArgumentNullException.ThrowIfNull(publish);
        ArgumentNullException.ThrowIfNull(timestamp);
        if (restorationAttemptConsumed || observation.Phase != PlaybackSurfaceProbeLateAttachmentPhase.Returned ||
            observation.SetterOutcome != PlaybackSurfaceProbeLateAttachmentSetterOutcome.Returned ||
            ownedSourceBoundary is not { Phase: PlaybackSurfaceProbeOwnedSourceBoundaryPhase.Completed,
                BeforeGetterOutcome: PlaybackSurfaceProbeOwnedSourceGetterOutcome.NonNull,
                SetterOutcome: PlaybackSurfaceProbeLateAttachmentSetterOutcome.Returned,
                AfterGetterOutcome: PlaybackSurfaceProbeOwnedSourceGetterOutcome.Null } trigger ||
            trigger.Generation != observation.Generation || trigger.BufferObservationGeneration != observation.BufferObservationGeneration ||
            trigger.TimestampFrequency != observation.TimestampFrequency) return null;
        // Consume from local immutable proof before even capture/clock/publication
        // delegates: a nested first eligible callback cannot write twice.
        restorationAttemptConsumed = true;
        sourceRestoration = new(PlaybackSurfaceProbeSourceRestorationPhase.Waiting, trigger.Generation,
            trigger.BufferObservationGeneration, trigger.TimestampFrequency, trigger.ObservedTimestamp,
            trigger.ObservedTimestamp, true, PlaybackSurfaceProbeLateAttachmentSetterOutcome.NotAttempted, null, null);
        bool Current()
        {
            var before = captureContext();
            var readyBefore = captureReadiness();
            bool itemBefore = originalItemCurrent();
            var after = captureContext();
            var readyAfter = captureReadiness();
            // These identity predicates are pure managed in the Platform arm.
            // Recheck the pair/item after the later context/readiness captures.
            bool itemAfter = originalItemCurrent();
            if (ReferenceEquals(readyBefore, this) && ReferenceEquals(readyAfter, this) && itemBefore && itemAfter &&
                MatchesRestorationContext(before) && MatchesRestorationContext(after) &&
                sourceRestoration?.Phase != PlaybackSurfaceProbeSourceRestorationPhase.Invalidated && ownedSourceBoundary == trigger)
                return true;
            Invalidate(); publish(); return false;
        }
        long? Stamp()
        {
            if (!Current()) return null;
            long value = timestamp();
            if (!Current()) return null;
            if (value < sourceRestoration!.Value.ObservedTimestamp) { Invalidate(); publish(); return null; }
            return value;
        }
        if (!Current()) return null;
        publish();
        if (Stamp() is not { } started) return null;
        sourceRestoration = sourceRestoration!.Value with { Phase = PlaybackSurfaceProbeSourceRestorationPhase.SourceSet,
            SourceOutcome = PlaybackSurfaceProbeLateAttachmentSetterOutcome.Pending, SourceStartedTimestamp = started,
            ObservedTimestamp = started };
        publish();
        if (!Current()) return null;
        Exception? failure = null;
        try { restoreSource(player); }
        catch (Exception error) { failure = error; }
        if (Stamp() is not { } completed) return null;
        sourceRestoration = sourceRestoration!.Value with { Phase = failure is null
            ? PlaybackSurfaceProbeSourceRestorationPhase.Completed : PlaybackSurfaceProbeSourceRestorationPhase.Failed,
            SourceOutcome = failure is null ? PlaybackSurfaceProbeLateAttachmentSetterOutcome.Returned
                : PlaybackSurfaceProbeLateAttachmentSetterOutcome.Failed,
            SourceCompletedTimestamp = completed, ObservedTimestamp = completed };
        publish();
        if (!Current()) return null;
        var final = captureContext();
        return Current() && CanNotifySourceRestorationFailure(this, final) ? failure : null;
    }

    private bool MatchesRestorationContext(PlaybackSurfaceProbeLateAttachmentContext<TPlayer, TSession> context) =>
        observation.Phase == PlaybackSurfaceProbeLateAttachmentPhase.Returned &&
        observation.SetterOutcome == PlaybackSurfaceProbeLateAttachmentSetterOutcome.Returned &&
        !cancellationToken.IsCancellationRequested && MatchesOwner(context) &&
        context.BufferObservationGeneration == observation.BufferObservationGeneration &&
        !context.IsSeeking && !context.IsInitialResumePending;

    public void EnableRequestedPlaybackIntent()
    {
        requestedIntent ??= new(observation.Generation, observation.BufferObservationGeneration,
            observation.TimestampFrequency, 0, PlaybackSurfaceProbeRequestedPlayback.Unknown, null,
            PlaybackSurfaceProbeCommandOutcome.NotInvoked, null, null, null, observation.ObservedTimestamp);
    }

    public bool CanRequestPlayback(PlaybackSurfaceProbeLateAttachment<TPlayer, TSession>? current,
        PlaybackSurfaceProbeLateAttachmentContext<TPlayer, TSession> context, long revision) =>
        ReferenceEquals(current, this) && requestedIntent is { } intent && intent.Revision == revision &&
        observation.Phase != PlaybackSurfaceProbeLateAttachmentPhase.Invalidated &&
        !cancellationToken.IsCancellationRequested && MatchesOwner(context) &&
        context.BufferObservationGeneration == observation.BufferObservationGeneration &&
        !context.IsSeeking && !context.IsInitialResumePending;

    // Actual selected managed commands only. An automatic replay is not another
    // request revision. A failed Pause still records Pause and suppresses replay.
    public bool TryRunRequestedCommand(PlaybackSurfaceProbeRequestedPlayback request,
        PlaybackSurfaceProbeRequestReason reason, long expectedRevision,
        Func<PlaybackSurfaceProbeLateAttachmentContext<TPlayer, TSession>> captureContext,
        Func<PlaybackSurfaceProbeLateAttachment<TPlayer, TSession>?> captureReadiness,
        Func<bool> originalItemCurrent, Action<TPlayer> command, Action publish, Func<long> timestamp)
    {
        if (requestedIntent is not { } previous || previous.Revision != expectedRevision ||
            request == PlaybackSurfaceProbeRequestedPlayback.Unknown) return false;
        if (previous.Revision == long.MaxValue)
        {
            // Consume retirement before every outward identity/publication call.
            // A nested overflow sees Invalidated and cannot publish recursively.
            var retired = previous with { CommandOutcome = PlaybackSurfaceProbeCommandOutcome.Invalidated };
            requestedIntent = retired;
            if (previous.CommandOutcome == PlaybackSurfaceProbeCommandOutcome.Invalidated) return false;
            try
            {
                var before = captureContext(); var readyBefore = captureReadiness(); bool itemBefore = originalItemCurrent();
                var after = captureContext(); var readyAfter = captureReadiness(); bool itemAfter = originalItemCurrent();
                if (itemBefore && itemAfter && CanRequestPlayback(readyBefore, before, previous.Revision) &&
                    CanRequestPlayback(readyAfter, after, previous.Revision) && requestedIntent == retired) publish();
            }
            catch (Exception) { /* Best effort only; no command or fabricated return. */ }
            return false;
        }
        // Before the first outward predicate, publication or clock.
        long revision = previous.Revision + 1;
        requestedIntent = previous with { Revision = revision, Request = request, Reason = reason,
            CommandOutcome = PlaybackSurfaceProbeCommandOutcome.NotInvoked, RequestedTimestamp = null,
            CommandStartedTimestamp = null, CommandCompletedTimestamp = null };
        bool Current()
        {
            var before = captureContext(); var readyBefore = captureReadiness(); bool itemBefore = originalItemCurrent();
            var after = captureContext(); var readyAfter = captureReadiness(); bool itemAfter = originalItemCurrent();
            return itemBefore && itemAfter && CanRequestPlayback(readyBefore, before, revision) &&
                CanRequestPlayback(readyAfter, after, revision);
        }
        void RetireRequest()
        {
            if (requestedIntent?.Revision == revision)
                requestedIntent = requestedIntent.Value with { CommandOutcome = PlaybackSurfaceProbeCommandOutcome.Invalidated };
        }
        long? Stamp()
        {
            if (!Current()) return null;
            long value = timestamp();
            return Current() && value >= requestedIntent!.Value.ObservedTimestamp ? value : null;
        }
        try
        {
            if (!Current()) { RetireRequest(); publish(); return false; }
            publish();
            if (Stamp() is not { } started) { RetireRequest(); publish(); return false; }
            requestedIntent = requestedIntent!.Value with { CommandOutcome = PlaybackSurfaceProbeCommandOutcome.Pending,
                RequestedTimestamp = started, CommandStartedTimestamp = started, ObservedTimestamp = started };
            publish();
            if (!Current()) { RetireRequest(); publish(); return false; }
            Exception? failure = null;
            try { command(player); } catch (Exception error) { failure = error; }
            if (Stamp() is not { } completed) { RetireRequest(); publish(); return false; }
            requestedIntent = requestedIntent!.Value with { CommandOutcome = failure is null
                ? PlaybackSurfaceProbeCommandOutcome.Returned : PlaybackSurfaceProbeCommandOutcome.Failed,
                CommandCompletedTimestamp = completed, ObservedTimestamp = completed };
            publish();
            return failure is null && Current();
        }
        catch (Exception)
        {
            RetireRequest(); // Publication/setup failure never fabricates command success.
            return false;
        }
    }

    public Exception? TryPlayRestoredSource(
        Func<PlaybackSurfaceProbeLateAttachmentContext<TPlayer, TSession>> captureContext,
        Func<PlaybackSurfaceProbeLateAttachment<TPlayer, TSession>?> captureReadiness,
        Func<bool> originalItemCurrent, Action<TPlayer> play, Action publish, Func<long> timestamp)
    {
        if (automaticPlayAttemptConsumed || requestedIntent is null ||
            sourceRestoration is not { Phase: PlaybackSurfaceProbeSourceRestorationPhase.Completed,
                SourceOutcome: PlaybackSurfaceProbeLateAttachmentSetterOutcome.Returned } trigger ||
            trigger.Generation != observation.Generation || trigger.BufferObservationGeneration != observation.BufferObservationGeneration ||
            trigger.TimestampFrequency != observation.TimestampFrequency) return null;
        automaticPlayAttemptConsumed = true;
        var intent = requestedIntent.Value;
        automaticPlay = new(PlaybackSurfaceProbeAutomaticPlayPhase.Waiting, trigger.Generation,
            trigger.BufferObservationGeneration, trigger.TimestampFrequency, trigger.ObservedTimestamp,
            trigger.ObservedTimestamp, intent.Revision, true, null,
            PlaybackSurfaceProbeLateAttachmentSetterOutcome.NotAttempted, null, null);
        bool PairCurrent()
        {
            var before = captureContext(); var readyBefore = captureReadiness(); bool itemBefore = originalItemCurrent();
            var after = captureContext(); var readyAfter = captureReadiness(); bool itemAfter = originalItemCurrent();
            return itemBefore && itemAfter && ReferenceEquals(readyBefore, this) && ReferenceEquals(readyAfter, this) &&
                MatchesRestorationContext(before) && MatchesRestorationContext(after) && sourceRestoration == trigger &&
                requestedIntent == intent && automaticPlay?.Phase != PlaybackSurfaceProbeAutomaticPlayPhase.Invalidated;
        }
        void Invalidated(PlaybackSurfaceProbeAutomaticPlaySkipReason reason)
        {
            automaticPlay = automaticPlay!.Value with { Phase = PlaybackSurfaceProbeAutomaticPlayPhase.Invalidated, SkipReason = reason };
        }
        bool Current()
        {
            if (PairCurrent()) return true;
            Invalidated(PlaybackSurfaceProbeAutomaticPlaySkipReason.CurrentOwnerOrRevisionChanged); publish(); return false;
        }
        long? Stamp()
        {
            if (!Current()) return null;
            long value = timestamp();
            if (!Current()) return null;
            if (value < automaticPlay!.Value.ObservedTimestamp)
            { Invalidated(PlaybackSurfaceProbeAutomaticPlaySkipReason.UnsafeClock); publish(); return null; }
            return value;
        }
        try
        {
            if (!Current()) return null;
            if (intent.Request != PlaybackSurfaceProbeRequestedPlayback.Play || intent.CommandOutcome != PlaybackSurfaceProbeCommandOutcome.Returned)
            {
                automaticPlay = automaticPlay!.Value with { Phase = PlaybackSurfaceProbeAutomaticPlayPhase.Skipped,
                    SkipReason = PlaybackSurfaceProbeAutomaticPlaySkipReason.NoReturnedPlayRequest };
                publish(); return null;
            }
            publish();
            if (Stamp() is not { } started) return null;
            automaticPlay = automaticPlay!.Value with { Phase = PlaybackSurfaceProbeAutomaticPlayPhase.Play,
                PlayOutcome = PlaybackSurfaceProbeLateAttachmentSetterOutcome.Pending, PlayStartedTimestamp = started, ObservedTimestamp = started };
            publish();
            if (!Current()) return null;
            bool invoked = true;
            Exception? failure = null;
            try { play(player); } catch (Exception error) { failure = error; }
            if (Stamp() is not { } completed || !invoked) return null;
            automaticPlay = automaticPlay!.Value with { Phase = failure is null
                ? PlaybackSurfaceProbeAutomaticPlayPhase.Completed : PlaybackSurfaceProbeAutomaticPlayPhase.Failed,
                PlayOutcome = failure is null ? PlaybackSurfaceProbeLateAttachmentSetterOutcome.Returned : PlaybackSurfaceProbeLateAttachmentSetterOutcome.Failed,
                PlayCompletedTimestamp = completed, ObservedTimestamp = completed };
            publish();
            return Current() ? failure : null;
        }
        catch (Exception)
        {
            Invalidated(PlaybackSurfaceProbeAutomaticPlaySkipReason.CurrentOwnerOrRevisionChanged);
            return null;
        }
    }

    public bool CanNotifyAutomaticPlayFailure(PlaybackSurfaceProbeLateAttachment<TPlayer, TSession>? current,
        PlaybackSurfaceProbeLateAttachmentContext<TPlayer, TSession> context) =>
        ReferenceEquals(current, this) && MatchesRestorationContext(context) &&
        automaticPlay is { Phase: PlaybackSurfaceProbeAutomaticPlayPhase.Failed, PlayOutcome: PlaybackSurfaceProbeLateAttachmentSetterOutcome.Failed } play &&
        requestedIntent is { Request: PlaybackSurfaceProbeRequestedPlayback.Play, CommandOutcome: PlaybackSurfaceProbeCommandOutcome.Returned } intent &&
        intent.Revision == play.IntentRevision;

    public bool CanNotifySourceRestorationFailure(PlaybackSurfaceProbeLateAttachment<TPlayer, TSession>? current,
        PlaybackSurfaceProbeLateAttachmentContext<TPlayer, TSession> context) =>
        ReferenceEquals(current, this) && MatchesRestorationContext(context) &&
        sourceRestoration is { Phase: PlaybackSurfaceProbeSourceRestorationPhase.Failed,
            SourceOutcome: PlaybackSurfaceProbeLateAttachmentSetterOutcome.Failed };

    public bool CanNotifyFailure(PlaybackSurfaceProbeLateAttachment<TPlayer, TSession>? current,
        PlaybackSurfaceProbeLateAttachmentContext<TPlayer, TSession> context) =>
        ReferenceEquals(current, this) && observation.Phase == PlaybackSurfaceProbeLateAttachmentPhase.Failed &&
        !cancellationToken.IsCancellationRequested && MatchesOwner(context) &&
        context.BufferObservationGeneration == observation.BufferObservationGeneration;
}
