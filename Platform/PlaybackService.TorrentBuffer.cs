using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Stremio.Torrents;
using Windows.Media.Playback;
using Windows.UI.Xaml;

namespace Stremio.Playback;

public sealed partial class PlaybackService
{
    private ITorrentBufferSource? torrentBufferSource;
    private long torrentBufferFileLength;
    private TorrentBufferPolicy? torrentBufferPolicy;
    private TorrentBufferObservation? torrentBufferObservation;
    private long torrentBufferObservationGeneration;
    private DispatcherTimer? torrentBufferTimer;
    private CancellationTokenSource? torrentBufferCancellation;
    private bool torrentBufferUpdatePending;
    private bool initialHeadBuffer;
    private bool torrentMediaOpened;
    private TimeSpan? pendingInitialPosition;
    private MediaPlaybackCommandManager? torrentCommands;

    public bool IsInitialResumePending => pendingInitialPosition is not null;

    private void InitializeTorrentBuffer(Stream stream)
    {
        torrentBufferSource = stream as ITorrentBufferSource;
        if (torrentBufferSource is null)
            return;
        torrentBufferFileLength = stream.Length;
        // Native read-ahead is not the playhead. Keep adaptive pause/resume in
        // the explicit QA experiment until sustained device tests accept it.
        if (TorrentExperimentBuildSelection.Preset == TorrentExperimentPreset.BufferV1)
            torrentBufferPolicy = new TorrentBufferPolicy();
        torrentBufferCancellation = new CancellationTokenSource();
        initialHeadBuffer = true;
        torrentMediaOpened = false;
    }

    private void StartBufferedOrDirectPlayback(MediaPlayer player, TimeSpan? initialPosition)
    {
        if (torrentBufferSource is null)
        {
            using var trace = TraceCall(PlaybackCallKind.Play);
#if STREMIO_QA_CHANNEL || STREMIO_XBOX_TORRENT_COMPATIBILITY_STARTUP
            if (UsesOwnedProbeCommands)
                RunOwnedProbeInitialPlay(player);
            else
            if (UsesRequestedProbePlay)
                RunRequestedProbeCommand(BeginRequestedProbeCommand(), player, PlaybackSurfaceProbeRequestedPlayback.Play,
                    PlaybackSurfaceProbeRequestReason.InitialPlay);
            else
#endif
            player.Play();
            return;
        }
        pendingInitialPosition = initialPosition is { } position && position > TimeSpan.Zero ? position : null;
        torrentBufferTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        torrentBufferTimer.Tick += TorrentBufferTimer_Tick;
        torrentBufferTimer.Start();
        if (torrentBufferPolicy is not null)
        {
            torrentCommands = player.CommandManager;
            torrentCommands.PlayReceived += TorrentPlayReceived;
            torrentCommands.PauseReceived += TorrentPauseReceived;
            torrentCommands.PositionReceived += TorrentPositionReceived;
            PublishTorrentBuffering(true);
            if (activeSession is { } current && playbackSessions.IsCurrent(current, player))
                current.MarkBufferingManaged();
        }
        else
        {
            using var trace = TraceCall(PlaybackCallKind.Play);
#if STREMIO_QA_CHANNEL || STREMIO_XBOX_TORRENT_COMPATIBILITY_STARTUP
            if (UsesOwnedProbeCommands)
                RunOwnedProbeInitialPlay(player);
            else
            if (UsesRequestedProbePlay)
                RunRequestedProbeCommand(BeginRequestedProbeCommand(), player, PlaybackSurfaceProbeRequestedPlayback.Play,
                    PlaybackSurfaceProbeRequestReason.InitialPlay);
            else
#endif
            player.Play();
        }
        TorrentBufferTimer_Tick(null, EventArgs.Empty);
    }

    private void ResetTorrentBufferForSeek()
    {
#if STREMIO_QA_CHANNEL || STREMIO_XBOX_TORRENT_COMPATIBILITY_STARTUP
        if (UsesOwnedProbeCommands) AdvanceOwnedProbeEpoch();
        InvalidateRequestedProbeForSeek();
#endif
        torrentBufferObservationGeneration++;
        torrentBufferObservation = null;
        if (torrentBufferSource is null)
            return;
        initialHeadBuffer = false;
        long epoch = torrentBufferSource.BeginBufferingEpoch();
        if (torrentBufferPolicy is null)
            return;
        torrentBufferPolicy.Seek(epoch);
        mediaPlayer?.Pause();
        if (torrentBufferPolicy.WantsPlay)
            PublishTorrentBuffering(true);
    }

    private void CompleteTorrentBufferSeek()
    {
        // Fence captures started during seek without discarding the new epoch's
        // decoder reads or cancelling the window they established.
        torrentBufferObservationGeneration++;
        torrentBufferObservation = null;
        if (torrentBufferPolicy is { } policy)
            policy.Seek(policy.Epoch);
    }

    private void StopTorrentBuffer()
    {
        torrentBufferObservationGeneration++;
        if (torrentCommands is not null)
        {
            torrentCommands.PlayReceived -= TorrentPlayReceived;
            torrentCommands.PauseReceived -= TorrentPauseReceived;
            torrentCommands.PositionReceived -= TorrentPositionReceived;
            torrentCommands = null;
        }
        if (torrentBufferTimer is not null)
        {
            torrentBufferTimer.Stop();
            torrentBufferTimer.Tick -= TorrentBufferTimer_Tick;
            torrentBufferTimer = null;
        }
        torrentBufferCancellation?.Cancel();
        torrentBufferCancellation?.Dispose();
        torrentBufferCancellation = null;
        try { torrentBufferSource?.BeginBufferingEpoch(); }
        catch (ObjectDisposedException) { /* Stream disposal has already invalidated the hint. */ }
        catch (Exception error)
        {
            diagnostic?.Invoke($"Torrent read-ahead cancellation failed: {error.GetType().Name}");
        }
        torrentBufferSource = null;
        torrentBufferFileLength = 0;
        torrentBufferPolicy = null;
        torrentBufferObservation = null;
        pendingInitialPosition = null;
        torrentBufferUpdatePending = false;
    }

    private async void TorrentBufferTimer_Tick(object? sender, object args)
    {
        ITorrentBufferSource? source = torrentBufferSource;
        TorrentBufferPolicy? policy = torrentBufferPolicy;
        MediaPlayer? player = mediaPlayer;
#if STREMIO_QA_CHANNEL || STREMIO_XBOX_TORRENT_COMPATIBILITY_STARTUP
        // Consume off-thread command failure before acquiring another player
        // property. This is the existing timer, including when a UI post failed.
        if (DrainCompatibilityCommandFailure()) return;
#endif
#if STREMIO_QA_CHANNEL || STREMIO_XBOX_TORRENT_COMPATIBILITY_STARTUP
        // Observe even while the previous async buffer query is pending. This
        // is a memory-only Position/state/rate sample, not another native poll.
        // It costs four UI-thread COM reads per tick and only feeds telemetry
        // (and the compatibility probe), so Production relies on the 1 Hz
        // diagnostics observation instead.
        if (source is not null && player is not null)
            CaptureFastTimelineObservation(player);
#endif
        if (torrentBufferUpdatePending || source is null || player is null ||
            torrentBufferCancellation is null)
            return;
        torrentBufferUpdatePending = true;
        long observationGeneration = torrentBufferObservationGeneration;
        bool applyingPlaybackAction = false;
        try
        {
            MediaPlaybackSession session;
            long targetBytes;
            using (TraceCall(PlaybackCallKind.TorrentBufferPrepare))
            {
                if (pendingInitialPosition is { } position)
                {
                    // CanSeek can become true before MediaOpened; a seek in that
                    // interval is overwritten when the native source finishes opening.
                    if (torrentMediaOpened && TrySeek(position))
                        pendingInitialPosition = null;
                    else if (policy is not null)
                        return;
                    // Decoder reads still determine the byte frontier while the
                    // initial resume is waiting for MediaOpened.
                }
                session = ReadControlPlaybackSession(player);
                if (policy is not null)
                    targetBytes = policy.ReadAheadTargetBytes;
            else
            {
                long fileLength = torrentBufferFileLength;
                double duration, rate;
                    using (TraceCall(PlaybackCallKind.GetDuration)) duration = session.NaturalDuration.TotalSeconds;
                    using (TraceCall(PlaybackCallKind.GetRate)) rate = session.PlaybackRate;
                targetBytes = TorrentReadAheadTarget.Calculate(fileLength, duration, rate);
                }
                // A pending initial seek above can invalidate the previous observation.
                // Do not let an in-flight capture restore bytes from a completed seek.
                observationGeneration = torrentBufferObservationGeneration;
            }
            // The capture holds the stream lock across a native query and JSON
            // parse. Run it on the pool so this 250 ms tick no longer waits for
            // them; a seek or stop can still wait on the lock for one capture,
            // which orders it against seeks.
            CancellationToken captureToken = torrentBufferCancellation.Token;
            long? capturePosition = policy is not null && initialHeadBuffer ? 0 : null;
            long? captureEpoch = policy?.Epoch;
#if STREMIO_QA_CHANNEL
            // One-shot device regression: inject only after the source has opened.
            string faultMarker = Path.Combine(Windows.Storage.ApplicationData.Current.LocalFolder.Path,
                "qa-buffer-observation-fault.once");
            if (torrentMediaOpened && File.Exists(faultMarker))
            {
                File.Delete(faultMarker);
                throw new IOException("QA one-shot torrent buffer observation fault");
            }
#endif
            Task<TorrentBufferSnapshot> capture;
            using (TraceCall(PlaybackCallKind.TorrentBufferCaptureInvoke))
                capture = Task.Run(() => source.CaptureBufferAsync(targetBytes,
                captureToken,
                capturePosition,
                captureEpoch, updateScheduling: true));
            var snapshot = await capture;
            using var applyTrace = TraceCall(PlaybackCallKind.TorrentBufferApply);
            if (!ReferenceEquals(source, torrentBufferSource) || !ReferenceEquals(player, mediaPlayer) ||
                observationGeneration != torrentBufferObservationGeneration)
                return;
            if (policy is null)
            {
                torrentBufferObservation = new TorrentBufferObservation("read_ahead", snapshot.Epoch,
                    snapshot.HasCurrentRead, snapshot.Position, snapshot.ContiguousBytes, targetBytes,
                    snapshot.ActivePieceWaitMilliseconds, snapshot.TotalPieceWaitMilliseconds,
                    snapshot.TotalDiskReadMilliseconds) { ObservedAtUtc = snapshot.ObservedAtUtc };
                return;
            }
            double playbackPosition, playbackDuration, playbackRate;
            using (TraceCall(PlaybackCallKind.GetPosition)) playbackPosition = session.Position.TotalSeconds;
            using (TraceCall(PlaybackCallKind.GetDuration)) playbackDuration = session.NaturalDuration.TotalSeconds;
            using (TraceCall(PlaybackCallKind.GetRate)) playbackRate = session.PlaybackRate;
            TorrentBufferAction action = policy.Evaluate(new TorrentBufferInput(
                snapshot.Epoch, snapshot.HasCurrentRead, snapshot.Position, snapshot.Length,
                snapshot.ContiguousBytes, snapshot.ActivePieceWaitMilliseconds,
                playbackPosition, playbackDuration, playbackRate,
                snapshot.PieceLengthBytes, snapshot.FileOffsetInTorrent, snapshot.CurrentReadRequestedBytes)
            {
                HasReadPosition = snapshot.HasReadPosition,
                IsSeeking = Volatile.Read(ref seekPending) != 0,
                RequestedBytes = targetBytes,
                WarmedReadAheadBytes = snapshot.WarmedReadAheadBytes,
            });
            torrentBufferObservation = new TorrentBufferObservation(policy.State, snapshot.Epoch,
                snapshot.HasCurrentRead, snapshot.Position, snapshot.ContiguousBytes, policy.TargetBytes,
                snapshot.ActivePieceWaitMilliseconds, snapshot.TotalPieceWaitMilliseconds,
                snapshot.TotalDiskReadMilliseconds) { ObservedAtUtc = snapshot.ObservedAtUtc };
            if (action == TorrentBufferAction.Pause)
            {
                applyingPlaybackAction = true;
                player.Pause();
                PublishTorrentBuffering(true);
            }
            else if (action == TorrentBufferAction.Play)
            {
                initialHeadBuffer = false;
                applyingPlaybackAction = true;
                player.Play();
                PublishTorrentBuffering(false);
            }
        }
#if STREMIO_QA_CHANNEL || STREMIO_XBOX_TORRENT_COMPATIBILITY_STARTUP
        catch (OperationCanceledException error)
#else
        catch (OperationCanceledException)
#endif
        {
#if STREMIO_QA_CHANNEL || STREMIO_XBOX_TORRENT_COMPATIBILITY_STARTUP
            // A cancelled owned source is retiring normally. An unexpected
            // cancelled query on the live source is a startup failure just like
            // any other failed capture; its timer must not strand a headless player.
            if (ReferenceEquals(source, torrentBufferSource) && ReferenceEquals(player, mediaPlayer) &&
                observationGeneration == torrentBufferObservationGeneration &&
                torrentBufferCancellation is { IsCancellationRequested: false } &&
                compatibilityStartupSelected && ownedProbeCommands is { } owner &&
                ReferenceEquals(owner.Player, player) && compatibilityStartup is { } startup &&
                startup.IsPending(player, owner.Session.Generation, observationGeneration))
                FailCompatibilityStartup(owner, startup, observationGeneration, error);
#endif
        }
        catch (Exception error)
        {
            if (!ReferenceEquals(source, torrentBufferSource) || !ReferenceEquals(player, mediaPlayer) ||
                observationGeneration != torrentBufferObservationGeneration)
                return;
            if (policy is null || !applyingPlaybackAction)
            {
#if STREMIO_QA_CHANNEL || STREMIO_XBOX_TORRENT_COMPATIBILITY_STARTUP
                if (compatibilityStartupSelected && ownedProbeCommands is { } owner &&
                    ReferenceEquals(owner.Player, player) && compatibilityStartup is { } startup &&
                    startup.IsPending(player, owner.Session.Generation, observationGeneration))
                {
                    FailCompatibilityStartup(owner, startup, observationGeneration, error);
                    return;
                }
#endif
                // A transient observation failure must not retire the moving
                // scheduling window. The next tick retries for this owner.
                if (ReferenceEquals(source, torrentBufferSource))
                {
                    torrentBufferObservation = null;
                    diagnostic?.Invoke($"Torrent buffer observation failed; retrying: {error.GetType().Name}");
                }
                return;
            }
            if (ReferenceEquals(source, torrentBufferSource) && activeSession is { } current &&
                playbackSessions.TryMarkFailed(current, player, error))
            {
                torrentBufferObservation = null;
                torrentBufferTimer?.Stop();
                diagnostic?.Invoke($"Torrent buffer failed: {error.GetType().Name}");
                PlaybackFailed?.Invoke(this, new PlaybackFailureEventArgs(error.Message));
            }
        }
        finally
        {
            if (ReferenceEquals(source, torrentBufferSource))
                torrentBufferUpdatePending = false;
        }
    }

    private void SetTorrentBufferUserPlaying(bool playing)
    {
        if (torrentBufferPolicy is not { } policy)
            return;
        policy.SetUserPlaying(playing);
        if (torrentBufferObservation is { } observation)
            torrentBufferObservation = observation with { State = policy.State };
    }

    private void PublishTorrentBuffering(bool buffering)
    {
        diagnostic?.Invoke($"Torrent buffer {(buffering ? "waiting" : "ready")}");
        if (buffering)
        {
            bufferState.MarkBufferingStarted();
            BufferingStarted?.Invoke(this, EventArgs.Empty);
        }
        else
        {
            bufferState.MarkBufferingEnded();
            BufferingEnded?.Invoke(this, EventArgs.Empty);
        }
        PlaybackStateChanged?.Invoke(this, EventArgs.Empty);
    }

    private void TorrentPlayReceived(MediaPlaybackCommandManager sender, MediaPlaybackCommandManagerPlayReceivedEventArgs args)
    {
        args.Handled = true;
        uiCallbacks.Post(() =>
        {
            if (ReferenceEquals(sender, torrentCommands) && torrentBufferPolicy is { WantsPlay: false })
            {
                SetTorrentBufferUserPlaying(true);
                PublishTorrentBuffering(true);
            }
        });
    }

    private void TorrentPauseReceived(MediaPlaybackCommandManager sender, MediaPlaybackCommandManagerPauseReceivedEventArgs args)
    {
        args.Handled = true;
        uiCallbacks.Post(() => { if (ReferenceEquals(sender, torrentCommands)) TryPause(); });
    }

    private void TorrentPositionReceived(MediaPlaybackCommandManager sender, MediaPlaybackCommandManagerPositionReceivedEventArgs args)
    {
        args.Handled = true;
        TimeSpan target = args.Position;
        uiCallbacks.Post(() => { if (ReferenceEquals(sender, torrentCommands)) TrySeek(target); });
    }
}
