#if STREMIO_QA_CHANNEL || STREMIO_XBOX_TORRENT_COMPATIBILITY_STARTUP
using System;
using System.Diagnostics;
using System.Threading;
using Windows.Media.Playback;
using Stremio.Torrents;

namespace Stremio.Playback;

public sealed partial class PlaybackService
{
    private PlaybackSurfaceProbeMode surfaceProbeMode;
    private bool compatibilityStartupSelected;
    private XboxTorrentCompatibilityStartup? compatibilityStartup;
    private PlaybackSurfaceProbeMode EffectiveSurfaceProbeMode => compatibilityStartupSelected
        ? PlaybackSurfaceProbeMode.SourceFirstLateAttachRestoreSourceOwnedSmtc : surfaceProbeMode;
    private PlaybackSurfaceProbeLease<MediaPlayer>? surfaceProbeLease;
    private PlaybackSurfaceProbeLateAttachment<MediaPlayer, PlaybackSessionContext<MediaPlayer>>? lateSurfaceProbe;
    private sealed record LateProbeOriginalSource(
        PlaybackSurfaceProbeLateAttachment<MediaPlayer, PlaybackSessionContext<MediaPlayer>> Readiness,
        MediaPlaybackItem Item);
    private LateProbeOriginalSource? lateProbeOriginalSource;

    private readonly record struct LateSurfaceProbeSample(
        PlaybackSurfaceProbeLateAttachment<MediaPlayer, PlaybackSessionContext<MediaPlayer>>? Readiness,
        PlaybackSurfaceProbeLateAttachmentContext<MediaPlayer, PlaybackSessionContext<MediaPlayer>> Context,
        long? MediaOpenedBeforeReads, long StartedTimestamp);

    private void SelectCompatibilityStartup(TimeSpan? initialPosition)
    {
        compatibilityStartupSelected = XboxTorrentCompatibilityStartupSelection.IsEligible(
            XboxTorrentCompatibilityStartupSelection.BuildEnabled, deviceFamily,
            TorrentExperimentBuildSelection.Preset, torrentBufferSource is not null, initialPosition,
            surfaceProbeMode);
    }

    private bool BlocksCompatibilitySeek(MediaPlayer? player) =>
        compatibilityStartupSelected && player is not null && ReferenceEquals(mediaPlayer, player) &&
        (compatibilityStartup is null || activeSession is { } session &&
            compatibilityStartup.BlocksSeek(player, session.Generation, torrentBufferObservationGeneration));

    private void RetireCompatibilityStartup()
    {
        compatibilityStartup?.Retire();
        compatibilityStartup = null;
        compatibilityStartupSelected = false;
    }

    private bool CompatibilityIdentityCurrent(OwnedProbeCommands owner, XboxTorrentCompatibilityStartup startup, long epoch) =>
        compatibilityStartupSelected && ReferenceEquals(compatibilityStartup, startup) &&
        ReferenceEquals(ownedProbeCommands, owner) && ReferenceEquals(mediaPlayer, owner.Player) &&
        ReferenceEquals(activeSession, owner.Session) && playbackSessions.IsCurrent(owner.Session, owner.Player) &&
        ReferenceEquals(lateSurfaceProbe, owner.Readiness) && IsCurrentOriginalProbeSource(owner.Original, owner.Readiness) &&
        torrentBufferObservationGeneration == epoch;

    private bool HandleCompatibilityStartupFailure(
        PlaybackSurfaceProbeLateAttachment<MediaPlayer, PlaybackSessionContext<MediaPlayer>> readiness, Exception error)
    {
        if (!compatibilityStartupSelected) return false;
        if (ownedProbeCommands is { } owner && ReferenceEquals(owner.Readiness, readiness) && compatibilityStartup is { } startup)
            FailCompatibilityStartup(owner, startup, torrentBufferObservationGeneration, error);
        return true; // A stale candidate must never fall through to a QA failure notification.
    }

    private void FailCompatibilityStartup(OwnedProbeCommands owner, XboxTorrentCompatibilityStartup startup, long epoch, Exception error)
    {
        if (!CompatibilityIdentityCurrent(owner, startup, epoch) ||
            !startup.TryFail(owner.Player, owner.Session.Generation, epoch, error)) return;
        owner.Readiness.Invalidate();
        owner.Coordinator.Retire(PlaybackSurfaceProbeOwnedCommandFailure.ActionFailed);
        PublishLateSurfaceProbe(owner.Readiness);
        PublishOwnedProbeCommands(owner);
        if (!CompatibilityIdentityCurrent(owner, startup, epoch)) return;
        playbackSessions.TryMarkFailed(owner.Session, owner.Player, error);
        // This routine runs on UI. Cleanup reacquires the existing operation gate
        // and rechecks this exact owner, so it cannot stop a replacement session.
        _ = CleanupFailedCompatibilityStartupAsync(owner, startup, epoch);
        if (!CompatibilityIdentityCurrent(owner, startup, epoch)) return;
        try { PlaybackFailed?.Invoke(this, new PlaybackFailureEventArgs("Playback could not start.")); }
        catch (Exception) { /* Cleanup remains scheduled if a subscriber fails. */ }
    }

    private bool DrainCompatibilityCommandFailure()
    {
        if (!compatibilityStartupSelected || ownedProbeCommands is not { } owner ||
            compatibilityStartup is not { } startup) return false;
        long epoch = torrentBufferObservationGeneration;
        if (!CompatibilityIdentityCurrent(owner, startup, epoch) ||
            !startup.HasPendingCommandFailure(owner.Player, owner.Session.Generation, epoch)) return false;
        FailCompatibilityStartup(owner, startup, epoch, new InvalidOperationException("Playback command unavailable."));
        return true;
    }

    private async System.Threading.Tasks.Task CleanupFailedCompatibilityStartupAsync(
        OwnedProbeCommands owner, XboxTorrentCompatibilityStartup startup, long epoch)
    {
        // Unwind the current source/command lease before entering COM cleanup.
        await System.Threading.Tasks.Task.Yield();
        await operationGate.WaitAsync();
        try
        {
            if (CompatibilityIdentityCurrent(owner, startup, epoch)) await StopCoreAsync();
        }
        catch (Exception error) { diagnostic?.Invoke($"Playback cleanup failed: {error.GetType().Name}"); }
        finally { operationGate.Release(); }
    }

    private void CompleteCompatibilityStartup(OwnedProbeCommands owner)
    {
        if (!compatibilityStartupSelected || compatibilityStartup is not { } startup ||
            !startup.IsPending(owner.Player, owner.Session.Generation, owner.Coordinator.Epoch) ||
            !OwnedProbeBaseCurrent(owner, owner.Coordinator.Epoch) ||
            owner.Readiness.Observation.Phase != PlaybackSurfaceProbeLateAttachmentPhase.Returned) return;
        long epoch = owner.Coordinator.Epoch;
        var boundary = owner.Readiness.OwnedSourceBoundary;
        if (boundary is not { Phase: PlaybackSurfaceProbeOwnedSourceBoundaryPhase.Completed,
            BeforeGetterOutcome: PlaybackSurfaceProbeOwnedSourceGetterOutcome.NonNull,
            SetterOutcome: PlaybackSurfaceProbeLateAttachmentSetterOutcome.Returned } ||
            boundary.Value.AfterGetterOutcome is not (PlaybackSurfaceProbeOwnedSourceGetterOutcome.NonNull or
                PlaybackSurfaceProbeOwnedSourceGetterOutcome.Null))
        {
            FailCompatibilityStartup(owner, startup, epoch, new InvalidOperationException("Playback source observation unavailable."));
            return;
        }
        if (boundary.Value.AfterGetterOutcome == PlaybackSurfaceProbeOwnedSourceGetterOutcome.Null)
        {
            if (owner.Readiness.SourceRestoration is not { Phase: PlaybackSurfaceProbeSourceRestorationPhase.Completed,
                SourceOutcome: PlaybackSurfaceProbeLateAttachmentSetterOutcome.Returned } restoration) return;
            var intent = owner.Readiness.RequestedIntent;
            bool returnedPause = intent is { Request: PlaybackSurfaceProbeRequestedPlayback.Pause,
                CommandOutcome: PlaybackSurfaceProbeCommandOutcome.Returned };
            bool returnedReplay = owner.Readiness.AutomaticPlay is { Phase: PlaybackSurfaceProbeAutomaticPlayPhase.Completed,
                PlayOutcome: PlaybackSurfaceProbeLateAttachmentSetterOutcome.Returned } replay &&
                intent is { Request: PlaybackSurfaceProbeRequestedPlayback.Play,
                    CommandOutcome: PlaybackSurfaceProbeCommandOutcome.Returned } && intent.Value.Revision == replay.IntentRevision;
            bool explicitPlayAfterRestore = intent is { Request: PlaybackSurfaceProbeRequestedPlayback.Play,
                CommandOutcome: PlaybackSurfaceProbeCommandOutcome.Returned } &&
                intent.Value.CommandStartedTimestamp is { } started && restoration.SourceCompletedTimestamp is { } restored && started >= restored;
            if (!returnedPause && !returnedReplay && !explicitPlayAfterRestore)
            {
                if (owner.Readiness.CanNotifyAutomaticPlayFailure(lateSurfaceProbe, CaptureLateSurfaceProbeContext()))
                    FailCompatibilityStartup(owner, startup, epoch, new InvalidOperationException("Playback could not start."));
                return;
            }
        }
        if (OwnedProbeBaseCurrent(owner, epoch) && CompatibilityIdentityCurrent(owner, startup, epoch))
            startup.TryComplete(owner.Player, owner.Session.Generation, epoch);
    }

    internal void ConfigureSurfaceProbe(PlaybackSurfaceProbeMode mode)
    {
        if (mediaPlayer is not null)
            throw new InvalidOperationException("The surface probe must be configured before playback.");
        surfaceProbeMode = mode;
    }

    private bool TryPrepareSurfaceProbe(MediaPlayer player, MediaPlaybackItem item, CancellationToken cancellationToken)
    {
        if (EffectiveSurfaceProbeMode == PlaybackSurfaceProbeMode.Ordinary) return false;
        bool attach = EffectiveSurfaceProbeMode is PlaybackSurfaceProbeMode.SourceFirstAttached or
            PlaybackSurfaceProbeMode.AttachFirstDirect;
        freezeDiagnostics?.RecordSurfaceProbeStart(EffectiveSurfaceProbeMode);
        surfaceProbeLease ??= new PlaybackSurfaceProbeLease<MediaPlayer>();
        if ((EffectiveSurfaceProbeMode is PlaybackSurfaceProbeMode.SourceFirstLateAttach or
            PlaybackSurfaceProbeMode.SourceFirstLateAttachObserveSource or
            PlaybackSurfaceProbeMode.SourceFirstLateAttachRestoreSource or
            PlaybackSurfaceProbeMode.SourceFirstLateAttachRestoreSourceRequestedPlay or
            PlaybackSurfaceProbeMode.SourceFirstLateAttachRestoreSourceOwnedSmtc) && activeSession is { } session)
        {
            if (compatibilityStartupSelected)
                compatibilityStartup = new(player, session.Generation, torrentBufferObservationGeneration);
            lateSurfaceProbe = new(player, session, surfaceProbeLease, session.Generation,
                torrentBufferObservationGeneration, Stopwatch.Frequency, Stopwatch.GetTimestamp(), cancellationToken);
            if (EffectiveSurfaceProbeMode is PlaybackSurfaceProbeMode.SourceFirstLateAttachRestoreSource or
                PlaybackSurfaceProbeMode.SourceFirstLateAttachRestoreSourceRequestedPlay or
                PlaybackSurfaceProbeMode.SourceFirstLateAttachRestoreSourceOwnedSmtc)
                lateProbeOriginalSource = new(lateSurfaceProbe, item);
            if (UsesRequestedProbePlay) lateSurfaceProbe.EnableRequestedPlaybackIntent();
            if (UsesOwnedProbeCommands) lateSurfaceProbe.EnableRequestedPlaybackIntent();
        }
        void PrepareSource(OwnedProbeCommands? ownedBoundary, long capturedEpoch)
        {
        RequireOwnedProbeBoundary(ownedBoundary, capturedEpoch, player);
        surfaceProbeLease.Prepare(player, attach,
            owner =>
            {
                RequireOwnedProbeBoundary(ownedBoundary, capturedEpoch, owner);
                if (lateSurfaceProbe is { } readiness) PublishLateSurfaceProbe(readiness);
                RequireOwnedProbeBoundary(ownedBoundary, capturedEpoch, owner);
                using var trace = TraceCall(attach ? PlaybackCallKind.AttachedSourceAssign
                    : PlaybackCallKind.HeadlessSourceAssign);
                RequireOwnedProbeBoundary(ownedBoundary, capturedEpoch, owner);
                owner.Source = item;
            },
            owner =>
            {
                using var trace = TraceCall(PlaybackCallKind.SurfaceAttach);
                RequireOwnedProbeBoundary(ownedBoundary, capturedEpoch, owner);
                playerElement.SetMediaPlayer(owner);
            }, EffectiveSurfaceProbeMode == PlaybackSurfaceProbeMode.AttachFirstDirect
                ? PlaybackSurfaceProbeOrder.AttachFirst
                : PlaybackSurfaceProbeOrder.SourceFirst);
        }
        if (UsesOwnedProbeCommands) PrepareOwnedProbeCommands(player, cancellationToken, PrepareSource);
        else PrepareSource(null, 0);
        return true;
    }

    private bool TryReleaseSurfaceProbe()
    {
        RetireLateSurfaceProbe();
        if (surfaceProbeLease is null) return false;
        return surfaceProbeLease.Release(
            owner =>
            {
                using var trace = TraceCall(PlaybackCallKind.ProbeSourceClear);
                owner.Source = null;
            },
            () => PlaybackCleanupCoordinator.ThrowIfFailed(PlaybackCleanupCoordinator.Cleanup(
                () => playerElement.SetMediaPlayer(null),
                () => playerElement.IsFullWindow = false)));
    }

    private PlaybackSurfaceProbeLateAttachmentContext<MediaPlayer, PlaybackSessionContext<MediaPlayer>> CaptureLateSurfaceProbeContext()
    {
        MediaPlayer? player = mediaPlayer;
        PlaybackSessionContext<MediaPlayer>? session = activeSession;
        return new(player, session, session?.Generation ?? 0, torrentBufferObservationGeneration,
            player is not null && session is not null && playbackSessions.IsCurrent(session, player),
            IsSeeking, IsInitialResumePending);
    }

    private LateSurfaceProbeSample BeginLateSurfaceProbeSample(MediaPlayer player)
    {
        var readiness = lateSurfaceProbe;
        if (readiness is null) return default;
        var context = CaptureLateSurfaceProbeContext();
        if (!ReferenceEquals(context.Player, player)) return default;
        // Capture all managed ownership/epoch/marker data before existing COM
        // reads. A MediaOpened raised inside a getter cannot supply this marker.
        return new(readiness, context, readiness.MediaOpenedTimestamp, Stopwatch.GetTimestamp());
    }

    private void MarkLateSurfaceProbeMediaOpened(LateSurfaceProbeSample candidate,
        PlaybackSessionContext<MediaPlayer> session, MediaPlayer player)
    {
        var readiness = candidate.Readiness;
        if (readiness is null || !ReferenceEquals(readiness, lateSurfaceProbe)) return;
        var after = CaptureLateSurfaceProbeContext();
        if (!candidate.Context.IsCurrent || !ReferenceEquals(candidate.Context.Session, session) ||
            !ReferenceEquals(candidate.Context.Player, player) || !ReferenceEquals(after.Session, session) ||
            !ReferenceEquals(after.Player, player) || candidate.Context.Generation != after.Generation ||
            candidate.Context.BufferObservationGeneration != after.BufferObservationGeneration) return;
        readiness.MarkMediaOpened(after, Stopwatch.GetTimestamp());
        PublishLateSurfaceProbe(readiness);
    }

    private void CompleteLateSurfaceProbeSample(LateSurfaceProbeSample candidate, bool available,
        MediaPlaybackState state, TimeSpan position, double rate)
    {
        if (UsesOwnedProbeCommands)
            RunOwnedProbeBoundary((owner, epoch) => CompleteLateSurfaceProbeSampleCore(candidate, available, state, position, rate, owner, epoch));
        else CompleteLateSurfaceProbeSampleCore(candidate, available, state, position, rate);
    }

    private void CompleteLateSurfaceProbeSampleCore(LateSurfaceProbeSample candidate, bool available,
        MediaPlaybackState state, TimeSpan position, double rate, OwnedProbeCommands? ownedBoundary = null, long capturedEpoch = 0)
    {
        var readiness = candidate.Readiness;
        if (readiness is null) return;
        if (!ReferenceEquals(readiness, lateSurfaceProbe)) { readiness.Invalidate(); return; }
        var after = CaptureLateSurfaceProbeContext();
        long completed = Stopwatch.GetTimestamp();
        if (!available)
        {
            readiness.RejectSample(after, completed);
            PublishLateSurfaceProbe(readiness);
            if (compatibilityStartupSelected && ownedBoundary is { } owned &&
                compatibilityStartup is { } startup && candidate.Context.IsCurrent && after.IsCurrent &&
                ReferenceEquals(candidate.Context.Player, owned.Player) && ReferenceEquals(after.Player, owned.Player) &&
                ReferenceEquals(candidate.Context.Session, owned.Session) && ReferenceEquals(after.Session, owned.Session) &&
                candidate.Context.Generation == after.Generation &&
                candidate.Context.BufferObservationGeneration == after.BufferObservationGeneration &&
                candidate.Context.BufferObservationGeneration == capturedEpoch &&
                startup.RequiresProgressObservation(owned.Player, owned.Session.Generation, capturedEpoch,
                    candidate.MediaOpenedBeforeReads is not null))
                FailCompatibilityStartup(owned, startup, capturedEpoch,
                    new InvalidOperationException("Playback progress unavailable."));
            return;
        }
        bool eligible = readiness.Observe(candidate.Context, after, candidate.MediaOpenedBeforeReads,
            candidate.StartedTimestamp, completed, state == MediaPlaybackState.Playing, position, rate);
        PublishLateSurfaceProbe(readiness);
        if (!eligible) return;
        void Attach(MediaPlayer owner)
        {
            using var trace = TraceCall(PlaybackCallKind.SurfaceAttach);
            RequireOwnedProbeBoundary(ownedBoundary, capturedEpoch, owner);
            playerElement.SetMediaPlayer(owner);
        }
        Exception? failure = EffectiveSurfaceProbeMode is PlaybackSurfaceProbeMode.SourceFirstLateAttachObserveSource or
            PlaybackSurfaceProbeMode.SourceFirstLateAttachRestoreSource or
            PlaybackSurfaceProbeMode.SourceFirstLateAttachRestoreSourceRequestedPlay or
            PlaybackSurfaceProbeMode.SourceFirstLateAttachRestoreSourceOwnedSmtc
            ? readiness.TryAttachWithSourceObservation(() => CaptureOwnedProbeBoundaryContext(ownedBoundary, capturedEpoch), () => lateSurfaceProbe,
                (owner, before) =>
                {
                    using var trace = TraceCall(before ? PlaybackCallKind.OwnedSourceBeforeGet : PlaybackCallKind.OwnedSourceAfterGet);
                    RequireOwnedProbeBoundary(ownedBoundary, capturedEpoch, owner);
                    return owner.Source is null;
                }, Attach, () => PublishLateSurfaceProbe(readiness), Stopwatch.GetTimestamp)
            : readiness.TryAttach(CaptureLateSurfaceProbeContext, Attach, () => PublishLateSurfaceProbe(readiness));
        if (failure is null)
        {
            if ((EffectiveSurfaceProbeMode is PlaybackSurfaceProbeMode.SourceFirstLateAttachRestoreSource or
                PlaybackSurfaceProbeMode.SourceFirstLateAttachRestoreSourceRequestedPlay or
                PlaybackSurfaceProbeMode.SourceFirstLateAttachRestoreSourceOwnedSmtc) &&
                lateProbeOriginalSource is { } original && ReferenceEquals(original.Readiness, readiness))
                TryRestoreOriginalProbeSource(readiness, original, ownedBoundary, capturedEpoch);
            return;
        }
        if (HandleCompatibilityStartupFailure(readiness, failure)) return;
        var current = CaptureOwnedProbeBoundaryContext(ownedBoundary, capturedEpoch);
        if (!readiness.CanNotifyFailure(lateSurfaceProbe, current) || current.Player is null || current.Session is null ||
            !playbackSessions.TryMarkFailed(current.Session, current.Player, failure)) return;
        // This is outside the getter diagnostic catch. A partially failed setter
        // is retained for normal cleanup, never retried or cleared here.
        try { PlaybackFailed?.Invoke(this, new PlaybackFailureEventArgs("QA late surface attachment failed.")); }
        catch (Exception) { /* A subscriber must not escape the UI timer callback. */ }
    }

    private bool IsCurrentOriginalProbeSource(LateProbeOriginalSource original,
        PlaybackSurfaceProbeLateAttachment<MediaPlayer, PlaybackSessionContext<MediaPlayer>> readiness) =>
        ReferenceEquals(lateProbeOriginalSource, original) && ReferenceEquals(original.Readiness, readiness) &&
        ReferenceEquals(lateSurfaceProbe, readiness) && ReferenceEquals(mediaPlaybackItem, original.Item);

    private void TryRestoreOriginalProbeSource(
        PlaybackSurfaceProbeLateAttachment<MediaPlayer, PlaybackSessionContext<MediaPlayer>> readiness,
        LateProbeOriginalSource original, OwnedProbeCommands? ownedBoundary = null, long capturedEpoch = 0)
    {
        Exception? failure = readiness.TryRestoreOwnedSource(() => CaptureOwnedProbeBoundaryContext(ownedBoundary, capturedEpoch), () => lateSurfaceProbe,
            () => IsCurrentOriginalProbeSource(original, readiness), owner =>
            {
                using var trace = TraceCall(PlaybackCallKind.RestoreOwnedSource);
                RequireOwnedProbeBoundary(ownedBoundary, capturedEpoch, owner);
                owner.Source = original.Item;
            }, () => PublishLateSurfaceProbe(readiness), Stopwatch.GetTimestamp);
        if (failure is null)
        {
            if (UsesRequestedProbePlay) TryPlayRestoredProbeSource(readiness, original);
            return;
        }
        if (HandleCompatibilityStartupFailure(readiness, failure)) return;
        var current = CaptureOwnedProbeBoundaryContext(ownedBoundary, capturedEpoch);
        if (!IsCurrentOriginalProbeSource(original, readiness) ||
            !readiness.CanNotifySourceRestorationFailure(lateSurfaceProbe, current) ||
            current.Player is null || current.Session is null ||
            !playbackSessions.TryMarkFailed(current.Session, current.Player, failure)) return;
        // Source-only: no Play, post-write getter, retry or replacement cleanup.
        if (!IsCurrentOriginalProbeSource(original, readiness) ||
            !readiness.CanNotifySourceRestorationFailure(lateSurfaceProbe, CaptureOwnedProbeBoundaryContext(ownedBoundary, capturedEpoch))) return;
        try { PlaybackFailed?.Invoke(this, new PlaybackFailureEventArgs("QA original source restoration failed.")); }
        catch (Exception) { /* Subscriber failure must not escape the UI timer. */ }
    }

    private void PublishLateSurfaceProbe(PlaybackSurfaceProbeLateAttachment<MediaPlayer, PlaybackSessionContext<MediaPlayer>> readiness)
    {
        if ((EffectiveSurfaceProbeMode is PlaybackSurfaceProbeMode.SourceFirstLateAttachRestoreSource or
            PlaybackSurfaceProbeMode.SourceFirstLateAttachRestoreSourceRequestedPlay or
            PlaybackSurfaceProbeMode.SourceFirstLateAttachRestoreSourceOwnedSmtc) &&
            (lateProbeOriginalSource is not { } original || !IsCurrentOriginalProbeSource(original, readiness))) return;
        if (freezeDiagnostics is { } recorder)
            readiness.PublishIfCurrent(lateSurfaceProbe, CaptureLateSurfaceProbeContext(), value =>
            {
                recorder.RecordLateSurfaceAttachment(value);
                recorder.RecordOwnedSourceBoundary(readiness.OwnedSourceBoundary);
                recorder.RecordSourceRestoration(readiness.SourceRestoration);
                recorder.RecordRequestedPlaybackIntent(readiness.RequestedIntent);
                recorder.RecordAutomaticRestoredPlay(readiness.AutomaticPlay);
                if (ownedProbeCommands is { } owner && ReferenceEquals(owner.Readiness, readiness))
                    recorder.RecordOwnedSystemCommands(owner.Coordinator.Capture());
            });
    }

    private bool UsesRequestedProbePlay =>
        EffectiveSurfaceProbeMode == PlaybackSurfaceProbeMode.SourceFirstLateAttachRestoreSourceRequestedPlay;

    private readonly record struct RequestedProbeCommandCandidate(bool Enabled,
        PlaybackSurfaceProbeLateAttachmentContext<MediaPlayer, PlaybackSessionContext<MediaPlayer>> Context,
        PlaybackSurfaceProbeLateAttachment<MediaPlayer, PlaybackSessionContext<MediaPlayer>>? Readiness,
        LateProbeOriginalSource? Original, long Revision);

    private RequestedProbeCommandCandidate BeginRequestedProbeCommand()
    {
        if (!UsesRequestedProbePlay || torrentBufferPolicy is not null) return default;
        var context = CaptureLateSurfaceProbeContext();
        return new(true, context, lateSurfaceProbe, lateProbeOriginalSource, lateSurfaceProbe?.RequestedIntentRevision ?? 0);
    }

    private bool RequestedProbeCandidateCurrent(RequestedProbeCommandCandidate candidate, MediaPlayer player)
    {
        var current = CaptureLateSurfaceProbeContext();
        return candidate.Enabled && candidate.Context.IsCurrent && current.IsCurrent &&
            ReferenceEquals(candidate.Context.Player, player) && ReferenceEquals(current.Player, player) &&
            ReferenceEquals(candidate.Context.Session, current.Session) && candidate.Context.Generation == current.Generation &&
            candidate.Context.BufferObservationGeneration == current.BufferObservationGeneration &&
            candidate.Context.IsSeeking == current.IsSeeking && candidate.Context.IsInitialResumePending == current.IsInitialResumePending &&
            ReferenceEquals(candidate.Readiness, lateSurfaceProbe) && ReferenceEquals(candidate.Original, lateProbeOriginalSource) &&
            (candidate.Readiness?.RequestedIntentRevision ?? 0) == candidate.Revision &&
            (candidate.Original is null || (candidate.Readiness is { } readiness && IsCurrentOriginalProbeSource(candidate.Original, readiness)));
    }

    private bool RunRequestedProbeCommand(RequestedProbeCommandCandidate candidate, MediaPlayer player,
        PlaybackSurfaceProbeRequestedPlayback request, PlaybackSurfaceProbeRequestReason reason)
    {
        if (!RequestedProbeCandidateCurrent(candidate, player)) return false;
        void Command(MediaPlayer owner)
        {
            using var trace = TraceCall(request == PlaybackSurfaceProbeRequestedPlayback.Play ? PlaybackCallKind.RequestedPlay : PlaybackCallKind.RequestedPause);
            if (request == PlaybackSurfaceProbeRequestedPlayback.Play) owner.Play(); else owner.Pause();
        }
        if (candidate.Readiness is { } readiness && candidate.Original is { } original &&
            readiness.CanRequestPlayback(lateSurfaceProbe, candidate.Context, candidate.Revision))
            return readiness.TryRunRequestedCommand(request, reason, candidate.Revision, CaptureLateSurfaceProbeContext,
                () => lateSurfaceProbe, () => IsCurrentOriginalProbeSource(original, readiness), Command,
                () => PublishLateSurfaceProbe(readiness), Stopwatch.GetTimestamp);
        // A seek/resume epoch retires automatic eligibility, not explicit user
        // controls. Run the existing command only for the captured current owner.
        try { Command(player); return RequestedProbeCandidateCurrent(candidate, player); }
        catch (Exception) { return false; }
    }

    private void InvalidateRequestedProbeForSeek()
    {
        if (!UsesRequestedProbePlay || lateSurfaceProbe is not { } readiness) return;
        readiness.Invalidate();
        PublishLateSurfaceProbe(readiness); // Before the managed epoch increment.
    }

    private void TryPlayRestoredProbeSource(
        PlaybackSurfaceProbeLateAttachment<MediaPlayer, PlaybackSessionContext<MediaPlayer>> readiness,
        LateProbeOriginalSource original)
    {
        Exception? failure = readiness.TryPlayRestoredSource(CaptureLateSurfaceProbeContext, () => lateSurfaceProbe,
            () => IsCurrentOriginalProbeSource(original, readiness), owner =>
            {
                using var trace = TraceCall(PlaybackCallKind.AutomaticRestoredPlay);
                owner.Play();
            }, () => PublishLateSurfaceProbe(readiness), Stopwatch.GetTimestamp);
        if (failure is null) return;
        var current = CaptureLateSurfaceProbeContext();
        if (!IsCurrentOriginalProbeSource(original, readiness) ||
            !readiness.CanNotifyAutomaticPlayFailure(lateSurfaceProbe, current) || current.Player is null || current.Session is null ||
            !playbackSessions.TryMarkFailed(current.Session, current.Player, failure)) return;
        if (!IsCurrentOriginalProbeSource(original, readiness) ||
            !readiness.CanNotifyAutomaticPlayFailure(lateSurfaceProbe, CaptureLateSurfaceProbeContext())) return;
        try { PlaybackFailed?.Invoke(this, new PlaybackFailureEventArgs("QA requested restored playback failed.")); }
        catch (Exception) { /* No subscriber exception may escape the timer. */ }
    }

    private void RetireLateSurfaceProbe()
    {
        var retired = lateSurfaceProbe;
        var original = lateProbeOriginalSource;
        if (retired is null) return;
        retired.Invalidate();
        PublishLateSurfaceProbe(retired);
        if (ReferenceEquals(retired, lateSurfaceProbe))
        {
            lateSurfaceProbe = null;
            if (original is not null && ReferenceEquals(original.Readiness, retired) &&
                ReferenceEquals(original, lateProbeOriginalSource)) lateProbeOriginalSource = null;
        }
    }
}
#endif
