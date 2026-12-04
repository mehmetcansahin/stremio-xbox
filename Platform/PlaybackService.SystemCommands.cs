#if STREMIO_QA_CHANNEL || STREMIO_XBOX_TORRENT_COMPATIBILITY_STARTUP
using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Windows.Media.Playback;
using Windows.UI.Core;

namespace Stremio.Playback;

public sealed partial class PlaybackService
{
    private sealed record PreparedOwnedManager(MediaPlayer Player, MediaPlaybackCommandManager Manager);
    private PreparedOwnedManager? preparedOwnedManager;
    private OwnedProbeCommands? ownedProbeCommands;
    private bool UsesOwnedProbeCommands => EffectiveSurfaceProbeMode == PlaybackSurfaceProbeMode.SourceFirstLateAttachRestoreSourceOwnedSmtc &&
        torrentBufferPolicy is null;

    private sealed class OwnedProbeCommands
    {
        internal readonly PlaybackService Service;
        internal readonly MediaPlayer Player;
        internal readonly PlaybackSessionContext<MediaPlayer> Session;
        internal readonly MediaPlaybackCommandManager Manager;
        internal readonly PlaybackSurfaceProbeLateAttachment<MediaPlayer, PlaybackSessionContext<MediaPlayer>> Readiness;
        internal readonly LateProbeOriginalSource Original;
        internal readonly CancellationToken Cancellation;
        internal readonly PlaybackSurfaceProbeOwnedCommandCoordinator<OwnedProbeCommands> Coordinator;
        internal readonly PlaybackSurfaceProbeOwnedCommandCoordinator<OwnedProbeCommands>.Receipt InitialPlay;
        private bool attached;

        internal OwnedProbeCommands(PlaybackService service, MediaPlayer player, PlaybackSessionContext<MediaPlayer> session,
            MediaPlaybackCommandManager manager,
            PlaybackSurfaceProbeLateAttachment<MediaPlayer, PlaybackSessionContext<MediaPlayer>> readiness,
            LateProbeOriginalSource original, CancellationToken cancellation)
        {
            (Service, Player, Session, Manager, Readiness, Original, Cancellation) =
                (service, player, session, manager, readiness, original, cancellation);
            Coordinator = new(this, session.Generation, service.torrentBufferObservationGeneration, Stopwatch.Frequency);
            InitialPlay = Coordinator.ReserveArrival(this, PlaybackSurfaceProbeOwnedCommandKind.InitialPlay,
                PlaybackSurfaceProbeRequestedPlayback.Play, PlaybackSurfaceProbeRequestReason.InitialPlay)!;
        }

        internal void Attach()
        {
            attached = true; // A registration may perform its side effect before throwing.
            Manager.PlayReceived += PlayReceived;
            Manager.PauseReceived += PauseReceived;
            Manager.PositionReceived += PositionReceived;
            Manager.RateReceived += RateReceived;
            Manager.FastForwardReceived += FastForwardReceived;
            Manager.RewindReceived += RewindReceived;
            Manager.NextReceived += NextReceived;
            Manager.PreviousReceived += PreviousReceived;
            Manager.AutoRepeatModeReceived += AutoRepeatModeReceived;
            Manager.ShuffleReceived += ShuffleReceived;
        }
        internal void Detach()
        {
            if (!attached) return;
            attached = false;
            PlaybackCleanupCoordinator.ThrowIfFailed(PlaybackCleanupCoordinator.Cleanup(
                () => Manager.PlayReceived -= PlayReceived,
                () => Manager.PauseReceived -= PauseReceived,
                () => Manager.PositionReceived -= PositionReceived,
                () => Manager.RateReceived -= RateReceived,
                () => Manager.FastForwardReceived -= FastForwardReceived,
                () => Manager.RewindReceived -= RewindReceived,
                () => Manager.NextReceived -= NextReceived,
                () => Manager.PreviousReceived -= PreviousReceived,
                () => Manager.AutoRepeatModeReceived -= AutoRepeatModeReceived,
                () => Manager.ShuffleReceived -= ShuffleReceived));
        }
        private void PlayReceived(MediaPlaybackCommandManager sender, MediaPlaybackCommandManagerPlayReceivedEventArgs args)
        {
            var receipt = Coordinator.ReserveArrival(this, PlaybackSurfaceProbeOwnedCommandKind.SystemPlay,
                PlaybackSurfaceProbeRequestedPlayback.Play, PlaybackSurfaceProbeRequestReason.SystemPlay);
            Service.HandleOwnedSystemCommand(this, sender, receipt, () => args.Handled, () => args.Handled = true);
        }
        private void PauseReceived(MediaPlaybackCommandManager sender, MediaPlaybackCommandManagerPauseReceivedEventArgs args)
        {
            var receipt = Coordinator.ReserveArrival(this, PlaybackSurfaceProbeOwnedCommandKind.SystemPause,
                PlaybackSurfaceProbeRequestedPlayback.Pause, PlaybackSurfaceProbeRequestReason.SystemPause);
            Service.HandleOwnedSystemCommand(this, sender, receipt, () => args.Handled, () => args.Handled = true);
        }
        private void OtherReceived(MediaPlaybackCommandManager sender, Func<bool> handled, Action suppressDefault)
        {
            if (Service.compatibilityStartupSelected)
            {
                Service.SuppressPendingCompatibilityCommand(this, sender, handled, suppressDefault);
                return; // After compatibility startup, preserve ordinary defaults.
            }
            var receipt = Coordinator.ReserveArrival(this, PlaybackSurfaceProbeOwnedCommandKind.Other);
            if (receipt is null) return;
            Coordinator.Fail(receipt, PlaybackSurfaceProbeOwnedCommandFailure.OtherSystemCommand);
            Service.PublishOwnedProbeCommands(this);
        }
        private void PositionReceived(MediaPlaybackCommandManager sender, MediaPlaybackCommandManagerPositionReceivedEventArgs args) => OtherReceived(sender, () => args.Handled, () => args.Handled = true);
        private void RateReceived(MediaPlaybackCommandManager sender, MediaPlaybackCommandManagerRateReceivedEventArgs args) => OtherReceived(sender, () => args.Handled, () => args.Handled = true);
        private void FastForwardReceived(MediaPlaybackCommandManager sender, MediaPlaybackCommandManagerFastForwardReceivedEventArgs args) => OtherReceived(sender, () => args.Handled, () => args.Handled = true);
        private void RewindReceived(MediaPlaybackCommandManager sender, MediaPlaybackCommandManagerRewindReceivedEventArgs args) => OtherReceived(sender, () => args.Handled, () => args.Handled = true);
        private void NextReceived(MediaPlaybackCommandManager sender, MediaPlaybackCommandManagerNextReceivedEventArgs args) => OtherReceived(sender, () => args.Handled, () => args.Handled = true);
        private void PreviousReceived(MediaPlaybackCommandManager sender, MediaPlaybackCommandManagerPreviousReceivedEventArgs args) => OtherReceived(sender, () => args.Handled, () => args.Handled = true);
        private void AutoRepeatModeReceived(MediaPlaybackCommandManager sender, MediaPlaybackCommandManagerAutoRepeatModeReceivedEventArgs args) => OtherReceived(sender, () => args.Handled, () => args.Handled = true);
        private void ShuffleReceived(MediaPlaybackCommandManager sender, MediaPlaybackCommandManagerShuffleReceivedEventArgs args) => OtherReceived(sender, () => args.Handled, () => args.Handled = true);
    }

    private bool OwnedProbeBaseCurrent(OwnedProbeCommands owner, long epoch) =>
        ReferenceEquals(ownedProbeCommands, owner) && ReferenceEquals(mediaPlayer, owner.Player) &&
        ReferenceEquals(activeSession, owner.Session) && playbackSessions.IsCurrent(owner.Session, owner.Player) &&
        ReferenceEquals(lateSurfaceProbe, owner.Readiness) && ReferenceEquals(lateProbeOriginalSource, owner.Original) &&
        ReferenceEquals(mediaPlaybackItem, owner.Original.Item) && owner.Session.Generation == owner.Readiness.Observation.Generation &&
        torrentBufferObservationGeneration == epoch && owner.Coordinator.IsOwner(owner, epoch) && !owner.Cancellation.IsCancellationRequested;
    private bool OwnedProbeCommandCurrent(OwnedProbeCommands owner,
        PlaybackSurfaceProbeOwnedCommandCoordinator<OwnedProbeCommands>.Receipt receipt) =>
        OwnedProbeBaseCurrent(owner, receipt.Epoch) && owner.Coordinator.IsCurrent(receipt);

    private void SuppressPendingCompatibilityCommand(OwnedProbeCommands owner, MediaPlaybackCommandManager sender,
        Func<bool> handled, Action suppressDefault)
    {
        if (compatibilityStartup is not { } startup) return;
        long epoch = owner.Coordinator.Epoch;
        var result = startup.SuppressPendingCommand(owner.Player, owner.Session.Generation, epoch,
            () => ReferenceEquals(sender, owner.Manager) && CompatibilityIdentityCurrent(owner, startup, epoch),
            handled, suppressDefault);
        if (result != XboxTorrentCompatibilityCommandSuppression.Unavailable) return;
        // The event args never leave this synchronous stack. Retire only managed
        // command state here; source failure/cleanup is posted to the UI owner.
        if (!CompatibilityIdentityCurrent(owner, startup, epoch) ||
            !startup.RequestCommandFailure(owner.Player, owner.Session.Generation, epoch)) return;
        owner.Coordinator.Retire(PlaybackSurfaceProbeOwnedCommandFailure.DispositionUnavailable);
        try
        {
            uiCallbacks.Post(() => FailCompatibilityStartup(owner, startup, epoch,
                new InvalidOperationException("Playback command unavailable.")));
        }
        catch (Exception) { /* The existing UI timer consumes the managed failure. */ }
    }

    private void HandleOwnedSystemCommand(OwnedProbeCommands owner, MediaPlaybackCommandManager sender,
        PlaybackSurfaceProbeOwnedCommandCoordinator<OwnedProbeCommands>.Receipt? receipt,
        Func<bool> handled, Action suppressDefault)
    {
        if (receipt is null) { PublishOwnedProbeCommands(owner); return; }
        using var arrival = TraceCall(PlaybackCallKind.OwnedCommandArrival);
        // Disposition is fully synchronous; these delegates never leave this stack.
        using (TraceCall(PlaybackCallKind.OwnedCommandDisposition))
            owner.Coordinator.DispositionSystem(receipt,
                () => ReferenceEquals(sender, owner.Manager) && OwnedProbeBaseCurrent(owner, receipt.Epoch), handled, suppressDefault);
        if (OwnedProbeCommandCurrent(owner, receipt)) StampOwnedArrival(owner, receipt);
        PublishOwnedProbeCommands(owner);
        DispatchOwnedProbeCommands(owner);
    }

    private void StampOwnedArrival(OwnedProbeCommands owner, PlaybackSurfaceProbeOwnedCommandCoordinator<OwnedProbeCommands>.Receipt receipt)
    {
        if (!OwnedProbeCommandCurrent(owner, receipt)) return;
        long timestamp = Stopwatch.GetTimestamp();
        if (OwnedProbeCommandCurrent(owner, receipt)) owner.Coordinator.StampArrival(receipt, timestamp);
    }
    private void PublishOwnedProbeCommands(OwnedProbeCommands owner)
    {
        if (!ReferenceEquals(ownedProbeCommands, owner)) return;
        freezeDiagnostics?.RecordOwnedSystemCommands(owner.Coordinator.Capture());
    }

    private void PrepareOwnedProbeCommands(MediaPlayer player, CancellationToken cancellation, Action<OwnedProbeCommands, long> prepareSource)
    {
        if (preparedOwnedManager is not { } prepared || !ReferenceEquals(prepared.Player, player) ||
            activeSession is not { } session || lateSurfaceProbe is not { } readiness || lateProbeOriginalSource is not { } original)
            throw new InvalidOperationException("Playback command manager unavailable.");
        var owner = new OwnedProbeCommands(this, player, session, prepared.Manager, readiness, original, cancellation);
        long capturedEpoch = owner.InitialPlay.Epoch;
        ownedProbeCommands = owner;
        if (!owner.Coordinator.TryEnterBoundary(owner, out var lease)) throw new InvalidOperationException("Playback startup lease unavailable.");
        try
        {
            owner.Attach();
            if (!OwnedProbeBaseCurrent(owner, capturedEpoch)) return;
            owner.Manager.IsEnabled = true;
            if (!OwnedProbeBaseCurrent(owner, capturedEpoch)) return;
            prepareSource(owner, capturedEpoch);
        }
        finally
        {
            lease!.Dispose();
            PublishOwnedProbeCommands(owner);
            DrainOwnedProbeCommands(owner);
        }
    }

    private void RunOwnedProbeBoundary(Action<OwnedProbeCommands, long> boundary)
    {
        if (ownedProbeCommands is not { } owner) return;
        long capturedEpoch = owner.Coordinator.Capture().BufferObservationGeneration;
        if (!OwnedProbeBaseCurrent(owner, capturedEpoch) ||
            !owner.Coordinator.TryEnterBoundary(owner, out var lease)) return;
        try { boundary(owner, capturedEpoch); }
        finally
        {
            lease!.Dispose();
            PublishOwnedProbeCommands(owner);
            DrainOwnedProbeCommands(owner);
            TryOwnedProbeAutomaticPlay(owner);
            CompleteCompatibilityStartup(owner);
        }
    }

    private void RequireOwnedProbeBoundary(OwnedProbeCommands? owner, long capturedEpoch, MediaPlayer player)
    {
        if (owner is not null && (!ReferenceEquals(player, owner.Player) || !OwnedProbeBaseCurrent(owner, capturedEpoch)))
            throw new InvalidOperationException("Playback source boundary retired.");
    }

    private PlaybackSurfaceProbeLateAttachmentContext<MediaPlayer, PlaybackSessionContext<MediaPlayer>> CaptureOwnedProbeBoundaryContext(
        OwnedProbeCommands? owner, long capturedEpoch)
    {
        var context = CaptureLateSurfaceProbeContext();
        return owner is null ? context : context with { IsCurrent = context.IsCurrent && OwnedProbeBaseCurrent(owner, capturedEpoch) };
    }

    private void DispatchOwnedProbeCommands(OwnedProbeCommands owner)
    {
        if (!OwnedProbeBaseCurrent(owner, owner.Coordinator.Epoch)) return;
        if (!owner.Coordinator.TryReserveDispatch(out var ticket)) return;
        try
        {
            using var trace = TraceCall(PlaybackCallKind.OwnedCommandDispatch);
            bool hasThreadAccess = playerElement.Dispatcher.HasThreadAccess;
            if (!OwnedProbeBaseCurrent(owner, owner.Coordinator.Epoch)) { owner.Coordinator.RejectDispatch(ticket!); return; }
            if (hasThreadAccess)
            {
                if (owner.Coordinator.TakeDispatch(ticket!)) DrainOwnedProbeCommands(owner);
                return;
            }
            _ = DispatchOwnedProbeCommandsAsync(owner, ticket!);
        }
        catch (Exception)
        {
            bool newerInputPending = owner.Coordinator.RejectDispatch(ticket!);
            PublishOwnedProbeCommands(owner);
            if (newerInputPending) DispatchOwnedProbeCommands(owner);
        }
    }
    private async Task DispatchOwnedProbeCommandsAsync(OwnedProbeCommands owner, object ticket)
    {
        bool accepted = false;
        try
        {
            using var trace = TraceCall(PlaybackCallKind.OwnedCommandDispatch);
            if (OwnedProbeBaseCurrent(owner, owner.Coordinator.Epoch))
                accepted = await playerElement.Dispatcher.TryRunAsync(CoreDispatcherPriority.Normal, () =>
                {
                    if (owner.Coordinator.TakeDispatch(ticket) && OwnedProbeBaseCurrent(owner, owner.Coordinator.Epoch))
                        DrainOwnedProbeCommands(owner);
                });
        }
        catch (Exception) { /* This ticket's delivery is unavailable. */ }
        if (accepted) return;
        bool newerInputPending = owner.Coordinator.RejectDispatch(ticket);
        PublishOwnedProbeCommands(owner);
        if (newerInputPending) DispatchOwnedProbeCommands(owner);
    }

    private void DrainOwnedProbeCommands(OwnedProbeCommands owner)
    {
        if (!OwnedProbeBaseCurrent(owner, owner.Coordinator.Epoch)) return;
        while (owner.Coordinator.TryEnterPending(out var lease))
        {
            try { RunOwnedProbeActualCommand(owner, lease!); }
            finally { lease!.Dispose(); PublishOwnedProbeCommands(owner); }
            if (!OwnedProbeBaseCurrent(owner, owner.Coordinator.Epoch)) return;
        }
    }

    private bool RunOwnedProbeActualCommand(OwnedProbeCommands owner,
        PlaybackSurfaceProbeOwnedCommandCoordinator<OwnedProbeCommands>.Lease lease)
    {
        var receipt = lease.Receipt!;
        bool returned = false;
        try
        {
            if (!OwnedProbeCommandCurrent(owner, receipt)) return false;
            using var actionTrace = TraceCall(PlaybackCallKind.OwnedCommandAction);
            if (!OwnedProbeCommandCurrent(owner, receipt)) return false;
            if (!owner.Coordinator.StampStarted(lease, Stopwatch.GetTimestamp()) || !OwnedProbeCommandCurrent(owner, receipt)) return false;
            if (receipt.Kind == PlaybackSurfaceProbeOwnedCommandKind.Toggle)
            {
                bool pause = PlaybackControlPolicy.ShouldPause(GetControlState(owner.Player.PlaybackSession.PlaybackState));
                if (!OwnedProbeCommandCurrent(owner, receipt) || !owner.Coordinator.SelectActive(lease, pause
                    ? PlaybackSurfaceProbeRequestedPlayback.Pause : PlaybackSurfaceProbeRequestedPlayback.Play)) return false;
            }
            PublishOwnedProbeCommands(owner);
            if (!OwnedProbeCommandCurrent(owner, receipt)) return false;
            bool NativeCommand(MediaPlayer player)
            {
                if (!ReferenceEquals(player, owner.Player) || !OwnedProbeCommandCurrent(owner, receipt)) return false;
                bool invoked = false;
                void Native(MediaPlayer captured)
                {
                    if (!OwnedProbeCommandCurrent(owner, receipt)) return;
                    using var trace = TraceCall(receipt.Request == PlaybackSurfaceProbeRequestedPlayback.Play
                        ? PlaybackCallKind.RequestedPlay : PlaybackCallKind.RequestedPause);
                    if (!OwnedProbeCommandCurrent(owner, receipt)) return;
                    if (receipt.Request == PlaybackSurfaceProbeRequestedPlayback.Play) captured.Play(); else captured.Pause();
                    invoked = true;
                }
                var context = CaptureOwnedProbeCommandContext(owner, receipt);
                bool actualReturned;
                if (owner.Readiness.CanRequestPlayback(lateSurfaceProbe, context, owner.Readiness.RequestedIntentRevision))
                    actualReturned = owner.Readiness.TryRunRequestedCommand(receipt.Request, receipt.Reason!.Value,
                        owner.Readiness.RequestedIntentRevision, () => CaptureOwnedProbeCommandContext(owner, receipt),
                        () => lateSurfaceProbe, () => IsCurrentOriginalProbeSource(owner.Original, owner.Readiness), Native,
                        () => PublishLateSurfaceProbe(owner.Readiness), Stopwatch.GetTimestamp);
                else if (context.BufferObservationGeneration > owner.Readiness.Observation.BufferObservationGeneration &&
                    !context.IsSeeking && !context.IsInitialResumePending &&
                    owner.Readiness.RequestedIntentRevision < long.MaxValue && OwnedProbeCommandCurrent(owner, receipt))
                {
                    Native(player); // Explicit controls after seek; replay remains retired.
                    actualReturned = invoked && OwnedProbeCommandCurrent(owner, receipt);
                }
                else actualReturned = false;
                return invoked && actualReturned && OwnedProbeCommandCurrent(owner, receipt);
            }
            returned = NativeCommand(owner.Player);
        }
        catch (Exception) { returned = false; }
        finally
        {
            if (OwnedProbeCommandCurrent(owner, receipt))
                returned = owner.Coordinator.Complete(lease, returned, Stopwatch.GetTimestamp());
        }
        if (!returned || !OwnedProbeCommandCurrent(owner, receipt)) return false;
        if (receipt.Request == PlaybackSurfaceProbeRequestedPlayback.Pause)
            playbackSessions.TryMarkPausedByUser(owner.Session, owner.Player);
        return OwnedProbeCommandCurrent(owner, receipt);
    }

    private PlaybackSurfaceProbeLateAttachmentContext<MediaPlayer, PlaybackSessionContext<MediaPlayer>> CaptureOwnedProbeCommandContext(
        OwnedProbeCommands owner, PlaybackSurfaceProbeOwnedCommandCoordinator<OwnedProbeCommands>.Receipt receipt)
    {
        var context = CaptureLateSurfaceProbeContext();
        return context with { IsCurrent = context.IsCurrent && OwnedProbeCommandCurrent(owner, receipt) };
    }

    private bool RunCustomOwnedProbeCommand(MediaPlayer player, PlaybackSurfaceProbeOwnedCommandKind kind,
        PlaybackSurfaceProbeRequestedPlayback request, PlaybackSurfaceProbeRequestReason reason)
    {
        if (ownedProbeCommands is not { } owner || !ReferenceEquals(player, owner.Player)) return false;
        var receipt = owner.Coordinator.ReserveArrival(owner, kind, request, reason);
        if (receipt is null || !OwnedProbeCommandCurrent(owner, receipt) || !owner.Coordinator.Claim(receipt, request)) return false;
        StampOwnedArrival(owner, receipt);
        DispatchOwnedProbeCommands(owner);
        PublishOwnedProbeCommands(owner);
        return receipt.Phase == PlaybackSurfaceProbeOwnedCommandPhase.Returned && OwnedProbeCommandCurrent(owner, receipt);
    }
    private void RunOwnedProbeInitialPlay(MediaPlayer player)
    {
        if (ownedProbeCommands is not { } owner || !ReferenceEquals(player, owner.Player) ||
            !OwnedProbeCommandCurrent(owner, owner.InitialPlay) ||
            !owner.Coordinator.Claim(owner.InitialPlay, PlaybackSurfaceProbeRequestedPlayback.Play)) return;
        StampOwnedArrival(owner, owner.InitialPlay);
        DispatchOwnedProbeCommands(owner);
        PublishOwnedProbeCommands(owner);
    }

    private void TryOwnedProbeAutomaticPlay(OwnedProbeCommands owner)
    {
        if (!OwnedProbeBaseCurrent(owner, owner.Coordinator.Epoch) ||
            owner.Readiness.SourceRestoration is not { Phase: PlaybackSurfaceProbeSourceRestorationPhase.Completed,
                SourceOutcome: PlaybackSurfaceProbeLateAttachmentSetterOutcome.Returned }) return;
        PlaybackSurfaceProbeOwnedCommandCoordinator<OwnedProbeCommands>.Lease? lease;
        if (compatibilityStartupSelected)
        {
            if (compatibilityStartup is not { } startup ||
                !startup.IsPending(owner.Player, owner.Session.Generation, owner.Coordinator.Epoch) ||
                startup.HasPendingCommandFailure(owner.Player, owner.Session.Generation, owner.Coordinator.Epoch) ||
                !owner.Coordinator.TryEnterCompatibilityRestorationReplay(out lease)) return;
        }
        else if (!owner.Coordinator.TryEnterAutomatic(out lease)) return;
        bool invoked = false, nativeReturned = false;
        try
        {
            var receipt = lease!.Receipt!;
            if (!OwnedProbeCommandCurrent(owner, receipt) || !owner.Coordinator.StampStarted(lease, Stopwatch.GetTimestamp())) return;
            owner.Readiness.TryPlayRestoredSource(() => CaptureOwnedProbeCommandContext(owner, receipt), () => lateSurfaceProbe,
                () => IsCurrentOriginalProbeSource(owner.Original, owner.Readiness), player =>
                {
                    if (!OwnedProbeCommandCurrent(owner, receipt)) return;
                    invoked = true;
                    using var trace = TraceCall(PlaybackCallKind.AutomaticRestoredPlay);
                    if (!OwnedProbeCommandCurrent(owner, receipt)) return;
                    player.Play();
                    nativeReturned = true;
                }, () => PublishLateSurfaceProbe(owner.Readiness), Stopwatch.GetTimestamp);
            if (OwnedProbeCommandCurrent(owner, receipt))
                owner.Coordinator.Complete(lease, invoked && nativeReturned && owner.Readiness.AutomaticPlay is
                    { Phase: PlaybackSurfaceProbeAutomaticPlayPhase.Completed, PlayOutcome: PlaybackSurfaceProbeLateAttachmentSetterOutcome.Returned },
                    Stopwatch.GetTimestamp());
        }
        finally { lease!.Dispose(); PublishOwnedProbeCommands(owner); DrainOwnedProbeCommands(owner); }
    }

    private void AdvanceOwnedProbeEpoch()
    {
        if (ownedProbeCommands is not { } owner) return;
        owner.Coordinator.AdvanceEpoch(torrentBufferObservationGeneration == long.MaxValue ? -1 : torrentBufferObservationGeneration + 1);
        owner.Readiness.Invalidate();
        PublishLateSurfaceProbe(owner.Readiness);
        PublishOwnedProbeCommands(owner);
    }
    private OwnedProbeCommands? TakeOwnedProbeCommands()
    {
        var owner = ownedProbeCommands;
        if (owner is not null)
        {
            owner.Coordinator.Retire(PlaybackSurfaceProbeOwnedCommandFailure.Stop);
            PublishOwnedProbeCommands(owner);
            ownedProbeCommands = null;
        }
        preparedOwnedManager = null;
        return owner;
    }
}
#endif
