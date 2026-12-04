using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Stremio.Diagnostics;
using Stremio.Settings;
using Stremio.Navigation;
using Stremio.Torrents;
using Windows.Foundation;
using Windows.Foundation.Collections;
using Windows.Media;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.Storage.Streams;
using Windows.System.Profile;
using Windows.UI;
using Windows.UI.Core;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;

namespace Stremio.Playback;

public sealed partial class PlaybackService : IAsyncDisposable
{
    private readonly MediaPlayerElement playerElement;
    private readonly Action<string>? diagnostic;
    private readonly SemaphoreSlim operationGate = new(1, 1);
    private readonly PlaybackBufferState bufferState = new();
    private readonly PlaybackStallDiagnostics playbackStallDiagnostics = new();
    public PlaybackTimelineDiagnostics TimelineDiagnostics { get; } = new();
    private readonly PlaybackSessionGate<MediaPlayer> playbackSessions = new();
    private readonly UiCallbackDispatcher uiCallbacks;
    private readonly PlaybackSubtitleSelectionState subtitleSelectionState = new();
    private readonly PlaybackSubtitleCatalog subtitleCatalog = new();
    private readonly object subtitleLabelGate = new();
    private readonly Dictionary<TimedTextSource, string> requestedSubtitleLabels = new();
    private readonly Dictionary<TimedTextSource, string> requestedSubtitleCandidateIds = new();
    private readonly Dictionary<TimedTextSource, PlaybackAttachmentHandle>
        requestedSubtitleHandles = new();
    private readonly Dictionary<string, List<TimedMetadataTrack>> materializedSubtitleTracks =
        new(StringComparer.Ordinal);
    private readonly PlaybackSurfaceCoordinator<MediaPlayer, IMediaPlaybackSource>
        playbackSurface;
    private readonly string deviceFamily;
    private CloneableRandomAccessStream? randomAccessStream;
    private List<CloneableRandomAccessStream>? subtitleRandomAccessStreams;
    private MediaSource? mediaSource;
    private MediaPlaybackItem? mediaPlaybackItem;
    private MediaPlayer? mediaPlayer;
    private MediaPlayerEventSubscription? mediaPlayerEvents;
    private PlaybackSessionContext<MediaPlayer>? activeSession;
    private bool surroundSoundEnabled;
    private string defaultAudioLanguage = "eng";
    private string defaultSubtitleLanguage = "eng";
    private string secondarySubtitleLanguage = string.Empty;
    private string subtitleForegroundColor = "white";
    private string subtitleBackgroundColor = "transparent";
    private string subtitleOutlineColor = "black";
    private int subtitleSizePercent = 100;
    private TimeSpan subtitleDelay;
    private Func<PlaybackSubtitleCandidate, CancellationToken,
        Task<IReadOnlyList<TorrentSubtitleData>>>? subtitleMaterializer;
    private CancellationTokenSource? subtitleAttachmentCancellation;
    // No diagnostic sink: subtitle requests stay out of the shell HTTP trace.
    private static readonly WindowsStremioHttpTransport RemoteSubtitleTransport =
        new(diagnostic: null);
    private readonly RemoteSubtitleTextLoader remoteSubtitleLoader = new(
        (url, token) => RemoteSubtitleTransport.GetBinaryAsync(
            url,
            RemoteSubtitleTextLoader.MaximumBytes,
            token));
    private int seekPending;

    public bool IsSeeking => Volatile.Read(ref seekPending) != 0;
    public TimeSpan? RequestedSeekPosition { get; private set; }
    private readonly ConditionalWeakTable<TimedTextRegion, SubtitleRegionBaseline> subtitleRegions = new();
    private volatile SubtitleLayout subtitleLayout = new(default, 1);
    private sealed record SubtitleLayout(ShellInsets Insets, double TextScale);
    private sealed record SubtitleRegionBaseline(TimedTextPoint Position, TimedTextSize Extent);

    internal void UpdateSubtitleLayout(ShellInsets normalizedInsets, double textScale)
    {
        var next = new SubtitleLayout(normalizedInsets, textScale);
        if (next == subtitleLayout)
            return;
        subtitleLayout = next;
        ApplySubtitleStyleToCurrentCues();
        NotifySubtitlePresentationStyleChanged();
    }

    public PlaybackService(
        MediaPlayerElement playerElement,
        Action<string>? diagnostic = null,
        string? deviceFamily = null)
    {
        this.playerElement = playerElement;
        this.diagnostic = diagnostic;
        this.deviceFamily = string.IsNullOrWhiteSpace(deviceFamily)
            ? AnalyticsInfo.VersionInfo.DeviceFamily
            : deviceFamily;
        playbackSurface =
            new PlaybackSurfaceCoordinator<MediaPlayer, IMediaPlaybackSource>(
                new MediaPlayerElementSurface(playerElement));
        uiCallbacks = new UiCallbackDispatcher(
            () => playerElement.Dispatcher.HasThreadAccess,
            callback => _ = playerElement.Dispatcher.RunAsync(
                CoreDispatcherPriority.Normal,
                () => callback()));
    }

    public event EventHandler? BufferingStarted;

    public event EventHandler? BufferingEnded;

    public event EventHandler<PlaybackFailureEventArgs>? PlaybackFailed;

    public event EventHandler? PlaybackEnded;

    public event EventHandler? PlaybackStateChanged;

    public event EventHandler? MediaOpened;

    public event EventHandler? VideoDimensionsChanged;

    public event EventHandler? PositionChanged;

    public event EventHandler? SeekStarted;

    public event EventHandler? SeekCompleted;

    public double BufferProgressPercent => bufferState.ProgressPercent;

    public PlaybackVideoDimensions VideoDimensions => playbackSessions.VideoDimensions;

    public PlaybackTimelineSnapshot PlaybackTimeline => playbackSessions.PlaybackTimeline;

    public MediaReadDiagnostics? ReadDiagnostics => randomAccessStream?.ReadDiagnostics;

    private void CaptureFastTimelineObservation(MediaPlayer player)
    {
        using var trace = TraceCall(PlaybackCallKind.FastTimeline);
#if STREMIO_QA_CHANNEL || STREMIO_XBOX_TORRENT_COMPATIBILITY_STARTUP
        LateSurfaceProbeSample lateSample = BeginLateSurfaceProbeSample(player);
#endif
        MediaPlaybackState state = default;
        TimeSpan positionValue = default;
        double rate = 0;
#if STREMIO_QA_CHANNEL || STREMIO_XBOX_TORRENT_COMPATIBILITY_STARTUP
        bool available = false;
#endif
        try
        {
            MediaPlaybackSession session;
            using (TraceCall(PlaybackCallKind.GetSession)) session = player.PlaybackSession;
            using (TraceCall(PlaybackCallKind.GetState)) state = session.PlaybackState;
            bool expected = torrentBufferPolicy?.WantsPlay ??
                (state is MediaPlaybackState.Playing or MediaPlaybackState.Buffering);
            using (TraceCall(PlaybackCallKind.GetPosition)) positionValue = session.Position;
            double position = positionValue.TotalSeconds;
            using (TraceCall(PlaybackCallKind.GetRate)) rate = session.PlaybackRate;
            TimelineDiagnostics.Observe(state.ToString(), position,
                rate, expected, IsSeeking || IsInitialResumePending);
#if STREMIO_QA_CHANNEL || STREMIO_XBOX_TORRENT_COMPATIBILITY_STARTUP
            available = true;
#endif
        }
        catch (Exception error) when (IsDiagnosticUnavailable(error))
        {
            // Missing samples stay missing; never turn a failed COM observation
            // into zero progress or alter the current playback command.
        }
#if STREMIO_QA_CHANNEL || STREMIO_XBOX_TORRENT_COMPATIBILITY_STARTUP
        // Late setter/failure handling must not be swallowed by the COM getter
        // diagnostic catch, and never acquires an additional player property.
        CompleteLateSurfaceProbeSample(lateSample, available, state, positionValue, rate);
#endif
    }

#if STREMIO_QA_CHANNEL
    private Uri? qaUriSource;

    // QA sampling only: the session of the current URI (HTTP, HLS, fixture)
    // playback; null while nothing or a torrent stream plays.
    internal (long Generation, Uri Source)? QaUriPlayback =>
        qaUriSource is { } source && activeSession is { } session
            ? (session.Generation, source)
            : null;
#endif

    // Called by the UI diagnostics timer. The torrent sampler only consumes the
    // copied values and the thread-safe read counters, never WinRT player objects.
    // A QA sampler passes its own stall state so it never advances this one.
    public PlaybackDiagnosticObservation? CaptureDiagnosticObservation(
        PlaybackStallDiagnostics? stalls = null)
    {
        using var trace = TraceCall(PlaybackCallKind.Observation);
        MediaPlayer? player = mediaPlayer;
        if (player is null)
            return null;

        try
        {
            MediaPlaybackSession session;
            using (TraceCall(PlaybackCallKind.GetSession)) session = player.PlaybackSession;
            double position;
            using (TraceCall(PlaybackCallKind.GetPosition)) position = session.Position.TotalSeconds;
            MediaPlaybackState playbackState;
            using (TraceCall(PlaybackCallKind.GetState)) playbackState = session.PlaybackState;
            // BufferV1 deliberately pauses while it wants playback to continue;
            // direct Control playback uses the player's Playing/Buffering state.
            bool playbackExpected = torrentBufferPolicy?.WantsPlay ??
                (playbackState is MediaPlaybackState.Playing or MediaPlaybackState.Buffering);
            int? rangeCount = null;
            double? bufferedAhead = null;
            try
            {
                using var rangesTrace = TraceCall(PlaybackCallKind.ReadRanges);
                System.Collections.Generic.IReadOnlyList<MediaTimeRange> ranges;
                using (TraceCall(PlaybackCallKind.GetRanges)) ranges = session.GetBufferedRanges();
                rangeCount = ranges.Count;
                bufferedAhead = PlaybackBufferedRanges.AheadSeconds(
                    position,
                    ranges.Select(range => (range.Start.TotalSeconds, range.End.TotalSeconds)));
            }
            catch (Exception error) when (IsDiagnosticUnavailable(error))
            {
                // Some custom-stream pipelines do not expose buffered ranges.
            }

            double duration, rate;
            using (TraceCall(PlaybackCallKind.GetDuration)) duration = session.NaturalDuration.TotalSeconds;
            using (TraceCall(PlaybackCallKind.GetRate)) rate = session.PlaybackRate;
            return new PlaybackDiagnosticObservation(
                DateTimeOffset.UtcNow,
                playbackState.ToString(),
                position,
                duration,
                rate,
                rangeCount,
                bufferedAhead,
                checked((long)Windows.System.MemoryManager.AppMemoryUsage),
                checked((long)Windows.System.MemoryManager.AppMemoryUsageLimit))
            {
                TorrentBuffer = torrentBufferObservation,
                Stalls = CaptureDiagnosticStalls(stalls ?? playbackStallDiagnostics,
                    session, position, playbackExpected, IsSeeking || IsInitialResumePending),
            };
        }
        catch (Exception error) when (IsDiagnosticUnavailable(error))
        {
            return null;
        }
    }

    private static bool IsDiagnosticUnavailable(Exception error) =>
        error is ObjectDisposedException or InvalidOperationException or
            InvalidCastException or COMException or NotSupportedException;

    // User commands race playback shutdown. Media Foundation reports
    // MF_E_SHUTDOWN as a COMException; RO_E_CLOSED arrives as
    // ObjectDisposedException, an InvalidOperationException. A rejected
    // command returns false instead of escaping the UI event handler.
    private static bool IsPlayerUnavailable(Exception error) =>
        error is InvalidOperationException or COMException;

    public PlaybackTimelineSnapshot RefreshPlaybackTimeline()
    {
        using var trace = TraceCall(PlaybackCallKind.RefreshTimeline);
        MediaPlayer? player = mediaPlayer;
        PlaybackSessionContext<MediaPlayer>? session = activeSession;
        if (player is null || session is null)
            return playbackSessions.PlaybackTimeline;

        try
        {
            MediaPlaybackSession playbackSession;
            using (TraceCall(PlaybackCallKind.GetSession)) playbackSession = player.PlaybackSession;
            CapturePlaybackTimeline(
                session,
                player,
                playbackSession,
                playbackSession);
        }
        catch (Exception error) when (
            error is ObjectDisposedException ||
            error is InvalidOperationException ||
            error is InvalidCastException ||
            error is COMException)
        {
        }

        return playbackSessions.PlaybackTimeline;
    }

    public bool HasActivePlayback => mediaPlayer is not null;

    /// <summary>
    /// Setting Source or AutoPlay makes MediaPlayerElement create a
    /// MediaPlayer of its own (MainPage.xaml sets neither). Its command
    /// manager is on, so even idle it is a system media session. The Xbox
    /// guide then opens a Stremio media panel that resumes the suspended app
    /// hidden, and the shell ends the app about 10 s later (QA 446). This
    /// safety net drops such a player while none of ours exists; a play
    /// attaches its own. UI thread only. Returns whether one was dropped.
    /// </summary>
    public bool ReleaseIdleElementPlayer()
    {
        if (mediaPlayer is not null)
            return false;
#if STREMIO_QA_CHANNEL || STREMIO_XBOX_TORRENT_COMPATIBILITY_STARTUP
        if (surfaceProbeLease is not null || lateSurfaceProbe is not null)
            return false;
#endif

        MediaPlayer? idle = playerElement.MediaPlayer;
        if (idle is null)
            return false;

        playerElement.SetMediaPlayer(null);
        idle.Dispose();
        return true;
    }

    public bool IsMuted
    {
        get
        {
            using var trace = TraceCall(PlaybackCallKind.GetMuted);
            return mediaPlayer?.IsMuted == true;
        }
    }

    public int VolumePercent
    {
        get
        {
            using var trace = TraceCall(PlaybackCallKind.GetVolume);
            return mediaPlayer is null
                ? 0
                : (int)Math.Round(mediaPlayer.Volume * 100, MidpointRounding.AwayFromZero);
        }
    }

    public double PlaybackRate
    {
        get
        {
            MediaPlayer? player = mediaPlayer;
            if (player is null) return 1;
            MediaPlaybackSession session = ReadControlPlaybackSession(player);
            using var trace = TraceCall(PlaybackCallKind.GetRate);
            return session.PlaybackRate;
        }
    }

    // IsPlaying below expresses control intent during opening/buffering. Startup
    // measurements require the native session's actual Playing state instead.
    public bool IsNativePlaying => ReadControlPlaybackState() == MediaPlaybackState.Playing;

    public bool IsPlaying => torrentBufferPolicy is { Waiting: true } policy
        ? policy.WantsPlay : PlaybackControlPolicy.ShouldPause(
            GetControlState(ReadControlPlaybackState()));

    public bool IsBuffering => (torrentBufferPolicy is { WantsPlay: true, Waiting: true }) || PlaybackControlPolicy.IsBuffering(
        GetControlState(ReadControlPlaybackState()));

    public bool UpdateDisplayMetadata(string title, string? subtitle = null)
    {
        MediaPlaybackItem? item = mediaPlaybackItem;
        if (item is null || string.IsNullOrWhiteSpace(title))
            return false;

        try
        {
            MediaItemDisplayProperties properties = item.GetDisplayProperties();
            properties.Type = MediaPlaybackType.Video;
            properties.VideoProperties.Title = title.Trim();
            properties.VideoProperties.Subtitle = subtitle?.Trim() ?? string.Empty;
            item.ApplyDisplayProperties(properties);
            return true;
        }
        catch (Exception exception) when (
            exception is InvalidOperationException or ArgumentException)
        {
            return false;
        }
    }

    public int AvailableSubtitleCount { get; private set; }

    // The subtitle menu and LB share this list (Core PlaybackSubtitleMenu).
    public IReadOnlyList<PlaybackSubtitleMenuEntry> GetSubtitleMenu(
        PlaybackAttachmentHandle handle)
    {
        IReadOnlyList<PlaybackSubtitleCandidate> candidates = subtitleCatalog.Snapshot(handle);
        return PlaybackSubtitleMenu.Build(
            candidates,
            subtitleCatalog.GetSelectedCandidateId(handle),
            GetSubtitleTrackOptions(),
            candidates.Count == 0
                ? new Dictionary<int, string>()
                : GetMaterializedCandidateIdsByTrackIndex(),
            subtitleCatalog.GetUnavailableCandidateIds(handle));
    }

    private Dictionary<int, string> GetMaterializedCandidateIdsByTrackIndex()
    {
        var owners = new Dictionary<int, string>();
        MediaPlaybackItem? item = mediaPlaybackItem;
        if (item is null)
            return owners;

        IReadOnlyList<TimedMetadataTrack> tracks = PlaybackCollectionSnapshot.Capture(
            () => item.TimedMetadataTracks.Count,
            trackIndex => item.TimedMetadataTracks[trackIndex]);
        lock (subtitleLabelGate)
        {
            foreach (KeyValuePair<string, List<TimedMetadataTrack>> pair in materializedSubtitleTracks)
            {
                for (int index = 0; index < tracks.Count; index++)
                {
                    if (pair.Value.Any(track => ReferenceEquals(track, tracks[index])))
                        owners.TryAdd(index, pair.Key);
                }
            }
        }
        return owners;
    }

    public bool CanApplyAutomaticSubtitleSelection(
        PlaybackAttachmentHandle handle) =>
        IsAttachmentCurrent(handle) &&
        subtitleSelectionState.ShouldApplyDefault &&
        subtitleCatalog.GetSelectedCandidateId(handle) is null;

    public bool PublishSubtitleCandidates(
        PlaybackAttachmentHandle handle,
        IReadOnlyList<PlaybackSubtitleCandidate> candidates,
        Func<PlaybackSubtitleCandidate, CancellationToken,
            Task<IReadOnlyList<TorrentSubtitleData>>>? materializer = null)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        if (!IsAttachmentCurrent(handle) ||
            !subtitleCatalog.Publish(handle, candidates))
        {
            return false;
        }

        lock (subtitleLabelGate)
        {
            if (!IsAttachmentCurrent(handle))
                return false;
            if (materializer is not null)
                subtitleMaterializer = materializer;
            AvailableSubtitleCount = subtitleCatalog.Snapshot(handle).Count;
        }
        uiCallbacks.Post(() => PlaybackStateChanged?.Invoke(this, EventArgs.Empty));
        return true;
    }

    public async Task<PlaybackSubtitleSelectionResult> SelectSubtitleCandidateAsync(
        PlaybackAttachmentHandle handle,
        string? candidateId,
        CancellationToken cancellationToken = default,
        bool automatic = false)
    {
        PlaybackSubtitleSelectionLease lease = default;
        Func<PlaybackSubtitleCandidate, CancellationToken,
            Task<IReadOnlyList<TorrentSubtitleData>>>? materializer = null;
        CancellationToken sessionCancellation = default;
        bool alreadyMaterialized = false;

        await operationGate.WaitAsync(cancellationToken);
        try
        {
            if (!IsAttachmentCurrent(handle))
                return PlaybackSubtitleSelectionResult.Stale;

            if (string.IsNullOrWhiteSpace(candidateId))
            {
                if (!subtitleCatalog.ClearSelection(handle))
                    return PlaybackSubtitleSelectionResult.Stale;
                DisableAllSubtitleTracks();
                subtitleSelectionState.LockUserSelection();
                if (!automatic)
                    RememberSubtitleTrack(track: null);
                return PlaybackSubtitleSelectionResult.Disabled;
            }

            if (string.Equals(
                    subtitleCatalog.GetSelectedCandidateId(handle),
                    candidateId,
                    StringComparison.Ordinal))
            {
                // Choosing the automatic track makes it the user's.
                if (!automatic &&
                    subtitleCatalog.Snapshot(handle).FirstOrDefault(candidate =>
                        string.Equals(candidate.Id, candidateId, StringComparison.Ordinal)) is { } selected)
                {
                    RememberSubtitleCandidate(selected);
                }
                return PlaybackSubtitleSelectionResult.AlreadySelected;
            }

            if (!subtitleCatalog.TryBeginSelection(handle, candidateId, out lease))
                return PlaybackSubtitleSelectionResult.NotFound;
            // A user choice that is still loading must not be replaced by
            // the automatic default (which checks this lock first).
            if (!automatic)
                subtitleSelectionState.LockUserSelection();

            lock (subtitleLabelGate)
            {
                alreadyMaterialized = materializedSubtitleTracks.TryGetValue(
                        candidateId,
                        out List<TimedMetadataTrack>? loadedTracks) &&
                    loadedTracks.Count > 0;
                materializer = subtitleMaterializer;
                if (subtitleAttachmentCancellation is null)
                    return PlaybackSubtitleSelectionResult.Stale;
                sessionCancellation = subtitleAttachmentCancellation.Token;
            }
        }
        finally
        {
            operationGate.Release();
        }

        IReadOnlyList<TorrentSubtitleData> localSubtitles = [];
        // A torrent file read once keeps its tracks; LB cycling reuses them.
        if (lease.Candidate.Kind == PlaybackSubtitleCandidateKind.Torrent &&
            !alreadyMaterialized)
        {
            if (materializer is null)
                return PlaybackSubtitleSelectionResult.Unavailable;

            using var linkedCancellation = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken,
                sessionCancellation);
            try
            {
                localSubtitles = await materializer(
                    lease.Candidate,
                    linkedCancellation.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return PlaybackSubtitleSelectionResult.Stale;
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                diagnostic?.Invoke(
                    $"Lazy subtitle data could not be read: " +
                    $"error={exception.GetType().Name}");
                localSubtitles = [];
            }
            if (localSubtitles.Count == 0)
            {
                subtitleCatalog.MarkUnavailable(handle, lease.Candidate.Id);
                return PlaybackSubtitleSelectionResult.Unavailable;
            }
        }

        // An addon subtitle is downloaded here, outside the gate, so the
        // decoder sees its bytes; a failed download is not attached.
        RemoteSubtitleText? remoteText = null;
        if (lease.Candidate.Kind == PlaybackSubtitleCandidateKind.Remote &&
            !alreadyMaterialized &&
            lease.Candidate.RemoteUrl is { } remoteUrl)
        {
            using var linkedCancellation = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken,
                sessionCancellation);
            try
            {
                remoteText = await LoadRemoteSubtitleTextAsync(
                    remoteUrl,
                    linkedCancellation.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return PlaybackSubtitleSelectionResult.Stale;
            }
        }

        await operationGate.WaitAsync(cancellationToken);
        try
        {
            if (!IsAttachmentCurrent(handle) || !subtitleCatalog.IsCurrent(lease))
                return PlaybackSubtitleSelectionResult.Stale;

            if (TrySelectMaterializedCandidate(lease.Candidate.Id))
            {
                if (!subtitleCatalog.TryComplete(lease))
                    return PlaybackSubtitleSelectionResult.Stale;
                subtitleSelectionState.LockUserSelection();
                if (!automatic)
                    RememberSubtitleCandidate(lease.Candidate);
                return PlaybackSubtitleSelectionResult.Attached;
            }

            // A reused torrent candidate whose track is gone has nothing to attach.
            if (lease.Candidate.Kind == PlaybackSubtitleCandidateKind.Torrent &&
                localSubtitles.Count == 0)
            {
                subtitleCatalog.MarkUnavailable(handle, lease.Candidate.Id);
                return PlaybackSubtitleSelectionResult.Unavailable;
            }

            MediaSource source = mediaSource!;
            if (!subtitleCatalog.TryComplete(lease))
                return PlaybackSubtitleSelectionResult.Stale;
            DisableAllSubtitleTracks();
            try
            {
                if (lease.Candidate.Kind == PlaybackSubtitleCandidateKind.Remote)
                {
                    if (lease.Candidate.RemoteUrl is not { } candidateUrl)
                    {
                        subtitleCatalog.MarkUnavailable(handle, lease.Candidate.Id);
                        return PlaybackSubtitleSelectionResult.Unavailable;
                    }
                    if (!AttachRemoteSubtitle(
                            source,
                            candidateUrl,
                            lease.Candidate.Language,
                            lease.Candidate.Label,
                            remoteText,
                            lease.Candidate.Id))
                    {
                        subtitleCatalog.MarkUnavailable(handle, lease.Candidate.Id);
                        subtitleCatalog.ClearSelection(handle);
                        return PlaybackSubtitleSelectionResult.Unavailable;
                    }
                }
                else
                {
                    subtitleRandomAccessStreams ??= [];
                    AttachExternalSubtitles(
                        source,
                        localSubtitles,
                        subtitleRandomAccessStreams,
                        lease.Candidate.Id);
                }
            }
            catch (Exception exception) when (
                exception is ArgumentException or InvalidOperationException or COMException)
            {
                diagnostic?.Invoke(
                    $"Lazy subtitle source could not be attached: " +
                    $"error={exception.GetType().Name}");
                subtitleCatalog.MarkUnavailable(handle, lease.Candidate.Id);
                subtitleCatalog.ClearSelection(handle);
                return PlaybackSubtitleSelectionResult.Unavailable;
            }

            subtitleSelectionState.LockUserSelection();
            if (!automatic)
                RememberSubtitleCandidate(lease.Candidate);
            PlaybackStateChanged?.Invoke(this, EventArgs.Empty);
            return PlaybackSubtitleSelectionResult.Attached;
        }
        finally
        {
            operationGate.Release();
        }
    }

    public int SubtitleSizePercent
    {
        get => subtitleSizePercent;
        set
        {
            subtitleSizePercent = value;
            ApplySubtitleStyleToCurrentCues();
            NotifySubtitlePresentationStyleChanged();
        }
    }

    public string DefaultAudioLanguage
    {
        get => defaultAudioLanguage;
        set
        {
            defaultAudioLanguage = PlaybackTrackPreference.NormalizeLanguage(value);
            ApplyPreferredAudioTrack(mediaPlaybackItem);
        }
    }

    public string DefaultSubtitleLanguage
    {
        get => defaultSubtitleLanguage;
        set
        {
            // Saving an unrelated setting (e.g. subtitle appearance during
            // playback) re-assigns the same language; keep the user's track.
            string language = PlaybackTrackPreference.NormalizeLanguage(value);
            if (string.Equals(language, defaultSubtitleLanguage, StringComparison.Ordinal))
                return;
            defaultSubtitleLanguage = language;
            subtitleSelectionState.Reset();
            ApplyPreferredSubtitleTrack(mediaPlaybackItem);
        }
    }

    public string SecondarySubtitleLanguage
    {
        get => secondarySubtitleLanguage;
        set
        {
            string language = PlaybackTrackPreference.NormalizeLanguage(value);
            if (string.Equals(language, secondarySubtitleLanguage, StringComparison.Ordinal))
                return;
            secondarySubtitleLanguage = language;
            subtitleSelectionState.Reset();
            ApplyPreferredSubtitleTrack(mediaPlaybackItem);
        }
    }

    public bool SurroundSoundEnabled
    {
        get => surroundSoundEnabled;
        set
        {
            surroundSoundEnabled = value;
            ConfigureAudioOutput(mediaPlayer);
        }
    }

    public string SubtitleForegroundColor
    {
        get => subtitleForegroundColor;
        set
        {
            subtitleForegroundColor = value;
            ApplySubtitleStyleToCurrentCues();
            NotifySubtitlePresentationStyleChanged();
        }
    }

    public string SubtitleBackgroundColor
    {
        get => subtitleBackgroundColor;
        set
        {
            subtitleBackgroundColor = value;
            ApplySubtitleStyleToCurrentCues();
            NotifySubtitlePresentationStyleChanged();
        }
    }

    public string SubtitleOutlineColor
    {
        get => subtitleOutlineColor;
        set
        {
            subtitleOutlineColor = value;
            ApplySubtitleStyleToCurrentCues();
            NotifySubtitlePresentationStyleChanged();
        }
    }

    public bool TrySeek(TimeSpan position)
    {
        MediaPlayer? player = mediaPlayer;
#if STREMIO_QA_CHANNEL || STREMIO_XBOX_TORRENT_COMPATIBILITY_STARTUP
        if (BlocksCompatibilitySeek(player)) return false;
#endif
        if (player is null || position < TimeSpan.Zero)
            return false;

        try
        {
            MediaPlaybackSession session = player.PlaybackSession;
            if (!session.CanSeek)
                return false;
#if STREMIO_QA_CHANNEL || STREMIO_XBOX_TORRENT_COMPATIBILITY_STARTUP
            if (BlocksCompatibilitySeek(player)) return false;
#endif
            PlaybackTimelineSnapshot timeline = playbackSessions.PlaybackTimeline;
            TimeSpan duration = timeline.Duration ?? TimeSpan.Zero;
            TimeSpan target = duration > TimeSpan.Zero && position >= duration
                ? duration - TimeSpan.FromSeconds(1)
                : position;
            if (target < TimeSpan.Zero)
                return false;
#if STREMIO_QA_CHANNEL || STREMIO_XBOX_TORRENT_COMPATIBILITY_STARTUP
            if (BlocksCompatibilitySeek(player)) return false;
#endif
            Interlocked.Exchange(ref seekPending, 1);
            RequestedSeekPosition = target;
            playbackStallDiagnostics.ResetObservation();
            ResetTorrentBufferForSeek();
            ClearSubtitlePresentation();
            SeekStarted?.Invoke(this, EventArgs.Empty);
            MediaPlaybackSessionSeekController.SetPosition(session, target);
            return true;
        }
        catch (Exception error) when (IsPlayerUnavailable(error))
        {
            Interlocked.Exchange(ref seekPending, 0);
            RefreshSubtitlePresentation(refreshCueCache: true);
            return false;
        }
    }

    public bool TrySeekRelative(TimeSpan offset)
    {
        MediaPlayer? player = mediaPlayer;
#if STREMIO_QA_CHANNEL || STREMIO_XBOX_TORRENT_COMPATIBILITY_STARTUP
        if (BlocksCompatibilitySeek(player)) return false;
#endif
        if (player is null || offset == TimeSpan.Zero)
            return false;

        try
        {
            MediaPlaybackSession session = player.PlaybackSession;
            if (!session.CanSeek)
                return false;
#if STREMIO_QA_CHANNEL || STREMIO_XBOX_TORRENT_COMPATIBILITY_STARTUP
            if (BlocksCompatibilitySeek(player)) return false;
#endif
            PlaybackTimelineSnapshot timeline = playbackSessions.PlaybackTimeline;
            TimeSpan duration = timeline.Duration ?? TimeSpan.Zero;
            TimeSpan target = timeline.Position + offset;
            if (target < TimeSpan.Zero)
                target = TimeSpan.Zero;
            if (duration > TimeSpan.Zero && target >= duration)
                target = duration - TimeSpan.FromSeconds(1);
#if STREMIO_QA_CHANNEL || STREMIO_XBOX_TORRENT_COMPATIBILITY_STARTUP
            if (BlocksCompatibilitySeek(player)) return false;
#endif
            Interlocked.Exchange(ref seekPending, 1);
            RequestedSeekPosition = target;
            playbackStallDiagnostics.ResetObservation();
            ResetTorrentBufferForSeek();
            ClearSubtitlePresentation();
            SeekStarted?.Invoke(this, EventArgs.Empty);
            MediaPlaybackSessionSeekController.SetPosition(session, target);
            return true;
        }
        catch (Exception error) when (IsPlayerUnavailable(error))
        {
            Interlocked.Exchange(ref seekPending, 0);
            RefreshSubtitlePresentation(refreshCueCache: true);
            return false;
        }
    }

    public bool TryTogglePlayPause()
    {
        MediaPlayer? player = mediaPlayer;
        if (player is null)
            return false;

#if STREMIO_QA_CHANNEL || STREMIO_XBOX_TORRENT_COMPATIBILITY_STARTUP
        if (UsesOwnedProbeCommands)
            return RunCustomOwnedProbeCommand(player, PlaybackSurfaceProbeOwnedCommandKind.Toggle,
                PlaybackSurfaceProbeRequestedPlayback.Unknown, PlaybackSurfaceProbeRequestReason.Toggle);
        if (UsesRequestedProbePlay && torrentBufferPolicy is null)
        {
            // Capture the command owner and request revision before this existing
            // COM state read; reentry cannot select a branch for an older source.
            var candidate = BeginRequestedProbeCommand();
            try
            {
                bool pause = PlaybackControlPolicy.ShouldPause(GetControlState(player.PlaybackSession.PlaybackState));
                return RunRequestedProbeCommand(candidate, player, pause
                    ? PlaybackSurfaceProbeRequestedPlayback.Pause : PlaybackSurfaceProbeRequestedPlayback.Play,
                    PlaybackSurfaceProbeRequestReason.Toggle);
            }
            catch (Exception error) when (IsPlayerUnavailable(error)) { return false; }
        }
#endif

        try
        {
            if (torrentBufferPolicy is { } bufferPolicy)
            {
                bool play = !bufferPolicy.WantsPlay;
                SetTorrentBufferUserPlaying(play);
                if (!play)
                {
                    player.Pause();
                    if (activeSession is { } session)
                        playbackSessions.TryMarkPausedByUser(session, player);
                }
                else
                    PublishTorrentBuffering(true);
                PlaybackStateChanged?.Invoke(this, EventArgs.Empty);
                return true;
            }
            if (PlaybackControlPolicy.ShouldPause(
                    GetControlState(player.PlaybackSession.PlaybackState)))
                player.Pause();
            else
                player.Play();
            return true;
        }
        catch (Exception error) when (IsPlayerUnavailable(error))
        {
            return false;
        }
    }

    public bool TryPause()
    {
        MediaPlayer? player = mediaPlayer;
        if (player is null)
            return false;
#if STREMIO_QA_CHANNEL || STREMIO_XBOX_TORRENT_COMPATIBILITY_STARTUP
        if (UsesOwnedProbeCommands)
            return RunCustomOwnedProbeCommand(player, PlaybackSurfaceProbeOwnedCommandKind.Pause,
                PlaybackSurfaceProbeRequestedPlayback.Pause, PlaybackSurfaceProbeRequestReason.Pause);
        if (UsesRequestedProbePlay && torrentBufferPolicy is null)
        {
            bool returned = RunRequestedProbeCommand(BeginRequestedProbeCommand(), player,
                PlaybackSurfaceProbeRequestedPlayback.Pause, PlaybackSurfaceProbeRequestReason.Pause);
            if (returned && activeSession is { } current && playbackSessions.IsCurrent(current, player))
                playbackSessions.TryMarkPausedByUser(current, player);
            return returned;
        }
#endif
        try
        {
            SetTorrentBufferUserPlaying(false);
            player.Pause();
            if (activeSession is { } session)
                playbackSessions.TryMarkPausedByUser(session, player);
            return true;
        }
        catch (Exception error) when (IsPlayerUnavailable(error))
        {
            return false;
        }
    }

    public bool TryToggleMute()
    {
        MediaPlayer? player = mediaPlayer;
        if (player is null)
            return false;
        try
        {
            player.IsMuted = !player.IsMuted;
            return true;
        }
        catch (Exception error) when (IsPlayerUnavailable(error))
        {
            return false;
        }
    }

    public bool TryAdjustVolume(double delta)
    {
        MediaPlayer? player = mediaPlayer;
        if (player is null || delta == 0)
            return false;
        try
        {
            player.Volume = Math.Clamp(player.Volume + delta, 0, 1);
            if (player.Volume > 0)
                player.IsMuted = false;
            return true;
        }
        catch (Exception error) when (IsPlayerUnavailable(error))
        {
            return false;
        }
    }

    public bool TrySetPlaybackRate(double rate)
    {
        MediaPlayer? player = mediaPlayer;
        if (player is null || rate is < 0.5 or > 2)
            return false;
        try
        {
            player.PlaybackSession.PlaybackRate = rate;
            return true;
        }
        catch (Exception error) when (IsPlayerUnavailable(error))
        {
            return false;
        }
    }

    public bool TryToggleSubtitles()
    {
        MediaPlaybackItem? item = mediaPlaybackItem;
        if (item is null)
            return false;

        try
        {
            if (item.TimedMetadataTracks.Count == 0)
                return false;
            bool hasPresentedTrack = false;
            int preferredIndex = SelectPreferredSubtitleTrackIndex(item);
            // Unlike the automatic default, an explicit toggle still turns
            // on the first track when none is in a preferred language.
            if (preferredIndex < 0 && !string.IsNullOrWhiteSpace(defaultSubtitleLanguage))
                preferredIndex = 0;
            for (int index = 0; index < item.TimedMetadataTracks.Count; index++)
            {
                if (item.TimedMetadataTracks.GetPresentationMode((uint)index) !=
                    TimedMetadataTrackPresentationMode.Disabled)
                {
                    hasPresentedTrack = true;
                    break;
                }
            }

            RecordManualSubtitleSelection();
            int selected = hasPresentedTrack ? -1 : preferredIndex;
            if (!PresentSubtitleTrack(item, selected))
                return false;
            RememberSubtitleTrack(item, selected);
            return true;
        }
        catch (Exception error) when (IsPlayerUnavailable(error))
        {
            return false;
        }
    }

    public bool TryCycleSubtitleTrack()
    {
        MediaPlaybackItem? item = mediaPlaybackItem;
        if (item is null)
            return false;

        try
        {
            if (item.TimedMetadataTracks.Count == 0)
                return false;
            int selected = -1;
            for (int index = 0; index < item.TimedMetadataTracks.Count; index++)
            {
                if (item.TimedMetadataTracks.GetPresentationMode((uint)index) !=
                    TimedMetadataTrackPresentationMode.Disabled)
                {
                    selected = index;
                    break;
                }
            }

            // The last track steps to Off (-1), the same path as TryToggleSubtitles.
            int next = PlaybackTrackCyclePolicy.NextSubtitleIndex(
                selected,
                item.TimedMetadataTracks.Count);
            RecordManualSubtitleSelection();
            if (!PresentSubtitleTrack(item, next))
                return false;
            RememberSubtitleTrack(item, next);
            return true;
        }
        catch (Exception error) when (IsPlayerUnavailable(error))
        {
            return false;
        }
    }

    public bool TryCycleAudioTrack()
    {
        MediaPlaybackItem? item = mediaPlaybackItem;
        if (item is null)
            return false;

        try
        {
            if (item.AudioTracks.Count < 2)
                return false;
            int next = PlaybackTrackCyclePolicy.NextAudioIndex(
                item.AudioTracks.SelectedIndex,
                item.AudioTracks.Count);
            item.AudioTracks.SelectedIndex = next;
            RememberAudioTrack(item, next);
            return true;
        }
        catch (Exception error) when (IsPlayerUnavailable(error))
        {
            return false;
        }
    }

    public IReadOnlyList<PlaybackTrackOption> GetSubtitleTrackOptions()
    {
        MediaPlaybackItem? item = mediaPlaybackItem;
        if (item is null)
            return [];

        var options = new List<PlaybackTrackOption>(item.TimedMetadataTracks.Count);
        for (int index = 0; index < item.TimedMetadataTracks.Count; index++)
        {
            TimedMetadataTrack track = item.TimedMetadataTracks[index];
            string language = track.Language ?? string.Empty;
            // Named like audio tracks; PlaybackSubtitleMenu numbers equal
            // names among the rows it lists.
            string label = PlaybackTrackNaming.Describe(
                new PlaybackTrackFacts(track.Label, track.Name, language),
                $"Subtitle {index + 1}");
            bool selected = item.TimedMetadataTracks.GetPresentationMode((uint)index) !=
                TimedMetadataTrackPresentationMode.Disabled;
            options.Add(new PlaybackTrackOption(index, label, language, selected));
        }
        return options;
    }

    public IReadOnlyList<PlaybackTrackOption> GetAudioTrackOptions()
    {
        MediaPlaybackItem? item = mediaPlaybackItem;
        if (item is null)
            return [];

        int count = item.AudioTracks.Count;
        var facts = new List<PlaybackTrackFacts>(count);
        for (int index = 0; index < count; index++)
        {
            AudioTrack track = item.AudioTracks[index];
            (string? codec, int channelCount) = ReadAudioEncoding(track);
            facts.Add(new PlaybackTrackFacts(
                track.Label,
                track.Name,
                track.Language ?? string.Empty,
                codec,
                channelCount));
        }

        // Two renditions in one language (bipbop's two "en" tracks) must not
        // read the same in the menu or the RB label.
        IReadOnlyList<string> labels = PlaybackTrackNaming.NameAll(facts, "Audio");
        int selectedIndex = item.AudioTracks.SelectedIndex;
        var options = new List<PlaybackTrackOption>(count);
        for (int index = 0; index < count; index++)
        {
            options.Add(new PlaybackTrackOption(
                index,
                labels[index],
                facts[index].Language ?? string.Empty,
                selectedIndex == index));
        }
        return options;
    }

    // An HLS rendition that has not loaded yet may report no format.
    private static (string? Codec, int ChannelCount) ReadAudioEncoding(AudioTrack track)
    {
        try
        {
            var properties = track.GetEncodingProperties();
            return properties is null
                ? (null, 0)
                : (properties.Subtype, (int)properties.ChannelCount);
        }
        catch (Exception error) when (
            error is InvalidOperationException or ArgumentException or COMException)
        {
            return (null, 0);
        }
    }

    public bool TrySelectSubtitleTrack(int? selectedIndex)
    {
        MediaPlaybackItem? item = mediaPlaybackItem;
        if (item is null)
            return false;

        try
        {
            if (selectedIndex is int selectedTrackIndex &&
                (selectedTrackIndex < 0 ||
                 selectedTrackIndex >= item.TimedMetadataTracks.Count))
                return false;
            RecordManualSubtitleSelection();
            if (!PresentSubtitleTrack(item, selectedIndex ?? -1))
                return false;
            RememberSubtitleTrack(item, selectedIndex ?? -1);
            return true;
        }
        catch (Exception error) when (IsPlayerUnavailable(error))
        {
            return false;
        }
    }

    public bool TrySelectSubtitleTrack(
        PlaybackAttachmentHandle handle,
        int? selectedIndex)
    {
        if (!IsAttachmentCurrent(handle) ||
            !subtitleCatalog.ClearSelection(handle))
        {
            return false;
        }

        return TrySelectSubtitleTrack(selectedIndex);
    }

    public bool TrySelectAudioTrack(int selectedIndex)
    {
        MediaPlaybackItem? item = mediaPlaybackItem;
        if (item is null || selectedIndex < 0)
            return false;
        try
        {
            if (selectedIndex >= item.AudioTracks.Count)
                return false;
            item.AudioTracks.SelectedIndex = selectedIndex;
            RememberAudioTrack(item, selectedIndex);
            return true;
        }
        catch (Exception error) when (IsPlayerUnavailable(error))
        {
            return false;
        }
    }

    public bool TryAdjustSubtitleDelay(TimeSpan delta)
    {
        if (delta == TimeSpan.Zero)
            return false;

        MediaPlaybackItem? item = mediaPlaybackItem;
        if (item is null)
            return false;

        TimeSpan requested = subtitleDelay + delta;
        TimeSpan bounded = requested < TimeSpan.FromSeconds(-60)
            ? TimeSpan.FromSeconds(-60)
            : requested > TimeSpan.FromSeconds(60)
                ? TimeSpan.FromSeconds(60)
                : requested;
        TimeSpan appliedDelta = bounded - subtitleDelay;
        if (appliedDelta == TimeSpan.Zero)
            return false;

        try
        {
            foreach (TimedMetadataTrack track in PlaybackCollectionSnapshot.Capture(
                () => item.TimedMetadataTracks.Count, index => item.TimedMetadataTracks[index]))
            {
                // Application text uses the original source time and one
                // managed offset. Native/image tracks retain native cue shifts.
                if (!IsApplicationSubtitleTrack(track))
                    ShiftTrackCues(track, appliedDelta);
            }
            subtitleDelay = bounded;
            RefreshSubtitlePresentation(refreshCueCache: true);
            RememberSubtitleDelay();
            return true;
        }
        catch (Exception error) when (IsPlayerUnavailable(error))
        {
            return false;
        }
    }

    public async Task<PlaybackAttachmentHandle> PlayWithHandleAsync(
        Stream stream,
        IReadOnlyList<TorrentSubtitleData> subtitles,
        IReadOnlyList<PlaybackSubtitleSource> addonSubtitles,
        string mediaContentType,
        CancellationToken cancellationToken = default,
        TimeSpan? initialPosition = null,
        StremioStreamItemState? streamState = null)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(subtitles);
        ArgumentNullException.ThrowIfNull(addonSubtitles);
        ArgumentException.ThrowIfNullOrWhiteSpace(mediaContentType);
        if (!stream.CanRead || !stream.CanSeek)
            throw new ArgumentException("Oynatma akışı okunabilir ve seek edilebilir olmalıdır.", nameof(stream));

        await operationGate.WaitAsync(cancellationToken);
        try
        {
            await StopCoreAsync();
            BeginStreamState(streamState);
            randomAccessStream = new CloneableRandomAccessStream(stream);
            InitializeTorrentBuffer(stream);
#if STREMIO_QA_CHANNEL || STREMIO_XBOX_TORRENT_COMPATIBILITY_STARTUP
            SelectCompatibilityStartup(initialPosition);
#endif

            // Fail before entering Media Foundation if the bridge cannot provide
            // the independent readers required for probing and seeking.
            using (IRandomAccessStream clone = randomAccessStream.CloneStream())
            using (IInputStream input = randomAccessStream.GetInputStreamAt(0))
            {
            }

            using (TraceCall(PlaybackCallKind.SourceCreate))
                mediaSource = MediaSource.CreateFromStream(randomAccessStream, mediaContentType);
            subtitleRandomAccessStreams = new List<CloneableRandomAccessStream>();
            AttachExternalSubtitles(
                mediaSource,
                subtitles,
                subtitleRandomAccessStreams);
            IReadOnlyList<PlaybackSubtitleSource> downloadedSubtitles =
                AttachRemoteSubtitles(mediaSource, addonSubtitles);
            mediaPlaybackItem = new MediaPlaybackItem(mediaSource);
            BindMediaPlaybackItem(mediaPlaybackItem);
            var player = new MediaPlayer
            {
                AutoPlay = false,
            };
#if STREMIO_QA_CHANNEL || STREMIO_XBOX_TORRENT_COMPATIBILITY_STARTUP
            if (UsesOwnedProbeCommands) preparedOwnedManager = new(player, player.CommandManager);
            else
#endif
            player.CommandManager.IsEnabled = true;
            ConfigureAudioOutput(player);
            PlaybackSessionContext<MediaPlayer> session =
                playbackSessions.Begin(player);
            PlaybackAttachmentHandle attachmentHandle =
                subtitleCatalog.Begin(session.Generation);
            BindPendingTimedTextSources(attachmentHandle);
            subtitleAttachmentCancellation = new CancellationTokenSource();
            StartRemoteSubtitleDownloads(
                attachmentHandle,
                downloadedSubtitles,
                subtitleAttachmentCancellation.Token);
            activeSession = session;
            mediaPlayer = player;
            mediaPlayerEvents = new MediaPlayerEventSubscription(
                this,
                session,
                player);

            InitializeSubtitlePresentation(mediaPlaybackItem);
            // Keep MediaPlayerElement aware of the source so its Xbox video
            // surface is configured before playback begins.
            await PrepareAndStartPlaybackAsync(
                player,
                mediaPlaybackItem,
                cancellationToken,
                initialPosition);

            await session.WaitForStartAsync(cancellationToken);
#if STREMIO_QA_CHANNEL || STREMIO_XBOX_TORRENT_COMPATIBILITY_STARTUP
            if (compatibilityStartupSelected)
            {
                var startup = compatibilityStartup ?? throw new InvalidOperationException("Playback startup unavailable.");
                await startup.WaitForReadyAsync(player, session.Generation,
                    torrentBufferObservationGeneration, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                if (!ReferenceEquals(startup, compatibilityStartup) || !ReferenceEquals(mediaPlayer, player) ||
                    !ReferenceEquals(activeSession, session) || !playbackSessions.IsCurrent(session, player))
                    throw new OperationCanceledException("Playback startup ownership changed.", cancellationToken);
            }
#endif
            return attachmentHandle;
        }
        catch (Exception primaryError)
        {
            try
            {
                await StopCoreAsync();
            }
            catch (Exception cleanupError)
            {
                throw PlaybackCleanupCoordinator.CombineFailures(
                    primaryError,
                    cleanupError);
            }

            throw;
        }
        finally
        {
            operationGate.Release();
        }
    }

    public async Task StopAsync()
    {
#if STREMIO_QA_CHANNEL || STREMIO_XBOX_TORRENT_COMPATIBILITY_STARTUP
        // Release a pending managed startup wait before taking the same gate
        // held by PlayWithHandleAsync. Actual player cleanup stays under it.
        compatibilityStartup?.Retire();
#endif
        await operationGate.WaitAsync();
        try
        {
            await StopCoreAsync();
        }
        finally
        {
            operationGate.Release();
        }
    }

    private async Task StopCoreAsync()
    {
#if STREMIO_QA_CHANNEL || STREMIO_XBOX_TORRENT_COMPATIBILITY_STARTUP
        var retiredOwnedCommands = TakeOwnedProbeCommands();
#endif
        PlaybackCleanupResources resources = TakePlaybackOwnership();
        Action? detachEvents = resources.Events is null
            ? null
            : () => { using var trace = TraceCall(PlaybackCallKind.EventsDetach); resources.Events.Detach(); };
#if STREMIO_QA_CHANNEL || STREMIO_XBOX_TORRENT_COMPATIBILITY_STARTUP
        if (retiredOwnedCommands is not null)
        {
            var detachPlayerEvents = detachEvents;
            detachEvents = () => PlaybackCleanupCoordinator.ThrowIfFailed(PlaybackCleanupCoordinator.Cleanup(
                detachPlayerEvents, retiredOwnedCommands.Detach));
        }
#endif
        Action? disposePlayer = resources.Player is null
            ? null
            : () => { using var trace = TraceCall(PlaybackCallKind.PlayerDispose); resources.Player.Dispose(); };
        Action? disposeSource = resources.Source is null
            ? null
            : () => { using var trace = TraceCall(PlaybackCallKind.SourceDispose); resources.Source.Dispose(); };
        Func<ValueTask>? disposeStreamAsync =
            resources.Stream is null && resources.SubtitleStreams.Count == 0
                ? null
                : () => DisposeStreamsAsync(
                    resources.Stream,
                    resources.SubtitleStreams);

        Exception? cleanupError =
            await PlaybackCleanupCoordinator.CleanupAsync(
                detachEvents,
                DetachPlaybackSurfaceForCleanup,
                disposePlayer,
                disposeSource,
                disposeStreamAsync);
        PlaybackCleanupCoordinator.ThrowIfFailed(cleanupError);
    }

    private void DetachPlaybackSurfaceForCleanup()
    {
        using var trace = TraceCall(PlaybackCallKind.SurfaceDetach);
#if STREMIO_QA_CHANNEL || STREMIO_XBOX_TORRENT_COMPATIBILITY_STARTUP
        if (TryReleaseSurfaceProbe()) return;
#endif
        playbackSurface.Detach();
    }

    private PlaybackCleanupResources TakePlaybackOwnership()
    {
        using var trace = TraceCall(PlaybackCallKind.StopOwnership);
#if STREMIO_QA_CHANNEL || STREMIO_XBOX_TORRENT_COMPATIBILITY_STARTUP
        RetireLateSurfaceProbe();
        RetireCompatibilityStartup();
#endif
        playbackStallDiagnostics.Reset();
        TimelineDiagnostics.Reset();
#if STREMIO_QA_CHANNEL
        qaUriSource = null;
#endif
        StopTorrentBuffer();
        playbackSessions.Invalidate();
        subtitleCatalog.Invalidate();
        UnbindMediaPlaybackItem(mediaPlaybackItem);
        var resources = new PlaybackCleanupResources(
            mediaPlayerEvents,
            mediaPlayer,
            mediaSource,
            randomAccessStream);
        resources.SubtitleStreams = subtitleRandomAccessStreams ?? [];
        mediaPlayerEvents = null;
        activeSession = null;
        Interlocked.Exchange(ref seekPending, 0);
        mediaPlayer = null;
        mediaPlaybackItem = null;
        mediaSource = null;
        randomAccessStream = null;
        subtitleRandomAccessStreams = null;
        CancellationTokenSource? attachmentCancellation;
        lock (subtitleLabelGate)
        {
            foreach (TimedTextSource source in requestedSubtitleLabels.Keys)
                source.Resolved -= TimedTextSource_Resolved;
            requestedSubtitleLabels.Clear();
            requestedSubtitleCandidateIds.Clear();
            subtitleFiles.Clear();
            requestedSubtitleHandles.Clear();
            materializedSubtitleTracks.Clear();
            subtitleMaterializer = null;
            attachmentCancellation = subtitleAttachmentCancellation;
            subtitleAttachmentCancellation = null;
        }
        attachmentCancellation?.Cancel();
        attachmentCancellation?.Dispose();
        AvailableSubtitleCount = 0;
        subtitleDelay = TimeSpan.Zero;
        streamState = null;
        subtitleSelectionState.Reset();
        bufferState.MarkBufferingStarted();
        return resources;
    }

    private bool IsAttachmentCurrent(PlaybackAttachmentHandle handle)
    {
        PlaybackSessionContext<MediaPlayer>? session = activeSession;
        MediaPlayer? player = mediaPlayer;
        return session is not null &&
            player is not null &&
            mediaSource is not null &&
            session.Generation == handle.Generation &&
            playbackSessions.IsCurrent(session, player);
    }

    private void DisableAllSubtitleTracks()
    {
        MediaPlaybackItem? item = mediaPlaybackItem;
        if (item is null)
            return;
        PresentSubtitleTrack(item, -1);
    }

    private bool TrySelectMaterializedCandidate(string candidateId)
    {
        MediaPlaybackItem? item = mediaPlaybackItem;
        if (item is null)
            return false;

        TimedMetadataTrack[] candidateTracks;
        lock (subtitleLabelGate)
        {
            if (!materializedSubtitleTracks.TryGetValue(
                    candidateId,
                    out List<TimedMetadataTrack>? tracks) ||
                tracks.Count == 0)
            {
                return false;
            }
            candidateTracks = tracks.ToArray();
        }

        int selected = -1;
        for (int index = 0; index < item.TimedMetadataTracks.Count; index++)
        {
            TimedMetadataTrack track = item.TimedMetadataTracks[index];
            bool isCandidateTrack = candidateTracks.Any(
                candidate => ReferenceEquals(candidate, track));
            if (isCandidateTrack && selected < 0)
                selected = index;
        }
        return PresentSubtitleTrack(item, selected) && selected >= 0;
    }

    // The downloaded bytes reach Windows as a stream. Only a subtitle that
    // cannot be downloaded (the packaged QA fixture) goes by URL: otherwise
    // Windows would fetch a failed, slow or oversized download again itself,
    // without the size cap or the timeout. False when nothing was attached.
    private bool AttachRemoteSubtitle(
        MediaSource source,
        Uri url,
        string language,
        string label,
        RemoteSubtitleText? text,
        string? candidateId)
    {
        TimedTextSource timedTextSource;
        if (text?.Data is { } data)
        {
            var subtitleStream = new CloneableRandomAccessStream(
                new MemoryStream(data, writable: false));
            (subtitleRandomAccessStreams ??= []).Add(subtitleStream);
            timedTextSource = string.IsNullOrWhiteSpace(language)
                ? TimedTextSource.CreateFromStream(subtitleStream)
                : TimedTextSource.CreateFromStream(subtitleStream, language);
        }
        else if (!RemoteSubtitleTextLoader.CanDownload(url))
        {
            timedTextSource = string.IsNullOrWhiteSpace(language)
                ? TimedTextSource.CreateFromUri(url)
                : TimedTextSource.CreateFromUri(url, language);
        }
        else
        {
            diagnostic?.Invoke(
                $"Remote subtitle not attached: {text?.Describe() ?? "outcome=NotDownloaded"}");
            return false;
        }
        RegisterTimedTextSource(
            source,
            timedTextSource,
            label,
            language,
            candidateId,
            candidateId ?? PlaybackSubtitleCandidate.RemoteId(url));
        return true;
    }

    private async Task<RemoteSubtitleText> LoadRemoteSubtitleTextAsync(
        Uri url,
        CancellationToken cancellationToken)
    {
        RemoteSubtitleText text =
            await remoteSubtitleLoader.LoadAsync(url, cancellationToken);
        diagnostic?.Invoke($"Remote subtitle text: {text.Describe()}");
        return text;
    }

    private void AttachExternalSubtitles(
        MediaSource source,
        IReadOnlyList<TorrentSubtitleData> subtitles,
        ICollection<CloneableRandomAccessStream> resources,
        string? candidateId = null)
    {
        foreach (TorrentSubtitleData subtitle in subtitles)
        {
            string extension = System.IO.Path.GetExtension(subtitle.Path);
            if (string.Equals(extension, ".idx", StringComparison.OrdinalIgnoreCase))
                continue;

            byte[] data = subtitle.Data;
            if (SubtitleTextDecoder.AppliesTo(subtitle.Path))
            {
                SubtitleTextDecodeResult text =
                    SubtitleTextDecoder.NormalizeToUtf8WithBom(subtitle.Data);
                data = text.Data;
                diagnostic?.Invoke(
                    $"Torrent subtitle text encoding: " +
                    $"extension={extension.ToLowerInvariant()} " +
                    $"source={text.SourceEncoding}");
            }

            var subtitleStream = new CloneableRandomAccessStream(
                new MemoryStream(data, writable: false));
            resources.Add(subtitleStream);

            TimedTextSource timedTextSource;
            if (string.Equals(extension, ".sub", StringComparison.OrdinalIgnoreCase))
            {
                TorrentSubtitleData? index = subtitles.FirstOrDefault(candidate =>
                    string.Equals(
                        System.IO.Path.GetExtension(candidate.Path),
                        ".idx",
                        StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(
                        System.IO.Path.ChangeExtension(candidate.Path, null),
                        System.IO.Path.ChangeExtension(subtitle.Path, null),
                        StringComparison.OrdinalIgnoreCase));
                if (index is null)
                    continue;

                var indexStream = new CloneableRandomAccessStream(
                    new MemoryStream(index.Data, writable: false));
                resources.Add(indexStream);
                timedTextSource = string.IsNullOrWhiteSpace(subtitle.Language)
                    ? TimedTextSource.CreateFromStreamWithIndex(
                        subtitleStream,
                        indexStream)
                    : TimedTextSource.CreateFromStreamWithIndex(
                        subtitleStream,
                        indexStream,
                        subtitle.Language);
            }
            else
            {
                timedTextSource = string.IsNullOrWhiteSpace(subtitle.Language)
                    ? TimedTextSource.CreateFromStream(subtitleStream)
                    : TimedTextSource.CreateFromStream(
                        subtitleStream,
                        subtitle.Language);
            }

            RegisterTimedTextSource(
                source,
                timedTextSource,
                subtitle.Path,
                subtitle.Language,
                candidateId,
                candidateId ?? PlaybackSubtitleCandidate.TorrentId(subtitle.Path));
        }
    }

    // Attaches the subtitles that cannot be downloaded (the packaged QA
    // fixture) by URL before the item opens, as before, and returns the
    // addon and sidecar subtitles for StartRemoteSubtitleDownloads.
    private IReadOnlyList<PlaybackSubtitleSource> AttachRemoteSubtitles(
        MediaSource source,
        IReadOnlyList<PlaybackSubtitleSource> subtitles)
    {
        var downloadable = new List<PlaybackSubtitleSource>(subtitles.Count);
        foreach (PlaybackSubtitleSource subtitle in subtitles)
        {
            if (RemoteSubtitleTextLoader.CanDownload(subtitle.Url))
            {
                downloadable.Add(subtitle);
                continue;
            }
            TryAttachRemoteSubtitle(source, subtitle, text: null);
        }
        return downloadable;
    }

    private void TryAttachRemoteSubtitle(
        MediaSource source,
        PlaybackSubtitleSource subtitle,
        RemoteSubtitleText? text)
    {
        try
        {
            AttachRemoteSubtitle(
                source,
                subtitle.Url,
                subtitle.Language,
                subtitle.Label,
                text,
                candidateId: null);
        }
        catch (Exception exception) when (
            exception is ArgumentException or InvalidOperationException or
            System.Runtime.InteropServices.COMException)
        {
            diagnostic?.Invoke(
                $"External subtitle source could not be attached: " +
                $"error={exception.GetType().Name}");
        }
    }

    // Up to 24 addon subtitles download while the video opens, so playback
    // start never waits for them. They attach after start, one at a time
    // under the gate and in list order (the addon language ranking).
    private void StartRemoteSubtitleDownloads(
        PlaybackAttachmentHandle handle,
        IReadOnlyList<PlaybackSubtitleSource> subtitles,
        CancellationToken cancellationToken)
    {
        if (subtitles.Count == 0)
            return;
        Task<RemoteSubtitleText>[] downloads = subtitles
            .Select(subtitle => LoadRemoteSubtitleTextAsync(subtitle.Url, cancellationToken))
            .ToArray();
        _ = AttachDownloadedSubtitlesAsync(handle, subtitles, downloads, cancellationToken);
    }

    private async Task AttachDownloadedSubtitlesAsync(
        PlaybackAttachmentHandle handle,
        IReadOnlyList<PlaybackSubtitleSource> subtitles,
        IReadOnlyList<Task<RemoteSubtitleText>> downloads,
        CancellationToken cancellationToken)
    {
        try
        {
            for (int index = 0; index < subtitles.Count; index++)
            {
                RemoteSubtitleText text = await downloads[index];
                await operationGate.WaitAsync(cancellationToken);
                try
                {
                    if (!IsAttachmentCurrent(handle) || mediaSource is not { } source)
                        return;
                    TryAttachRemoteSubtitle(source, subtitles[index], text);
                }
                finally
                {
                    operationGate.Release();
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            // Nothing awaits this task; a disposed service ends up here too.
            diagnostic?.Invoke(
                $"Remote subtitle attachment stopped: error={exception.GetType().Name}");
        }
    }

    // Files are registered in list order: eager ones before the item opens,
    // downloaded ones one at a time in list order (AttachDownloadedSubtitlesAsync).
    private void RegisterTimedTextSource(
        MediaSource source,
        TimedTextSource timedTextSource,
        string? label,
        string? language,
        string? candidateId,
        string stateId)
    {
        lock (subtitleLabelGate)
        {
            requestedSubtitleLabels[timedTextSource] = label?.Trim() ?? string.Empty;
            if (!string.IsNullOrWhiteSpace(candidateId))
                requestedSubtitleCandidateIds[timedTextSource] = candidateId;
            subtitleFiles.Add(timedTextSource, stateId, language);
            PlaybackSessionContext<MediaPlayer>? session = activeSession;
            requestedSubtitleHandles[timedTextSource] = session is null
                ? default
                : new PlaybackAttachmentHandle(session.Generation);
        }
        timedTextSource.Resolved += TimedTextSource_Resolved;
        try
        {
            source.ExternalTimedTextSources.Add(timedTextSource);
        }
        catch
        {
            // Windows never decodes a file it did not take; the files after
            // it in the list must not wait for it.
            lock (subtitleLabelGate)
                subtitleFiles.Fail(timedTextSource);
            throw;
        }
    }

    // A file that failed to decode no longer holds back the default pick:
    // the next file in the list, or the next language, takes its place.
    private void ReleaseUnresolvedSubtitleFile(TimedTextSource source)
    {
        PlaybackAttachmentHandle handle;
        lock (subtitleLabelGate)
        {
            if (!subtitleFiles.Fail(source) ||
                !requestedSubtitleHandles.TryGetValue(source, out handle) ||
                handle == default)
            {
                return;
            }
        }

        uiCallbacks.Post(() =>
        {
            if (!IsAttachmentCurrent(handle))
                return;
            ApplyPreferredSubtitleTrack(mediaPlaybackItem);
            PlaybackStateChanged?.Invoke(this, EventArgs.Empty);
        });
    }

    // A candidate whose source did not resolve has no track: LB skips it from
    // now on, and a selected one drops back to Off in the menu.
    private void MarkUnresolvedSubtitleCandidate(TimedTextSource source)
    {
        string? candidateId;
        PlaybackAttachmentHandle handle;
        lock (subtitleLabelGate)
        {
            if (!requestedSubtitleCandidateIds.TryGetValue(source, out candidateId) ||
                !requestedSubtitleHandles.TryGetValue(source, out handle))
            {
                return;
            }
        }

        if (!subtitleCatalog.MarkUnavailable(handle, candidateId))
            return;
        uiCallbacks.Post(() =>
        {
            if (IsAttachmentCurrent(handle))
                PlaybackStateChanged?.Invoke(this, EventArgs.Empty);
        });
    }

    private void TimedTextSource_Resolved(
        TimedTextSource sender,
        TimedTextSourceResolveResultEventArgs args)
    {
        if (args.Error is not null)
        {
            diagnostic?.Invoke(
                $"External subtitle source failed to resolve: " +
                $"error={args.Error.GetType().Name}");
            MarkUnresolvedSubtitleCandidate(sender);
            ReleaseUnresolvedSubtitleFile(sender);
            return;
        }

        string requestedCandidateId = string.Empty;
        PlaybackAttachmentHandle requestedHandle = default;
        try
        {
            IReadOnlyList<TimedMetadataTrack> tracks =
                PlaybackCollectionSnapshot.Capture(
                    () => args.Tracks.Count,
                    trackIndex => args.Tracks[trackIndex]);
            string requestedLabel;
            lock (subtitleLabelGate)
            {
                // First, so a decoded file never stays "loading" and holds
                // back the files after it, whatever happens below.
                subtitleFiles.Resolve(sender, tracks);
                if (!requestedSubtitleHandles.TryGetValue(sender, out requestedHandle) ||
                    requestedHandle == default)
                {
                    return;
                }
                requestedLabel = requestedSubtitleLabels.TryGetValue(
                    sender,
                    out string? label)
                    ? label
                    : string.Empty;
                requestedCandidateId = requestedSubtitleCandidateIds.TryGetValue(
                    sender,
                    out string? candidateId)
                    ? candidateId
                    : string.Empty;
            }

            if (!IsAttachmentCurrent(requestedHandle))
                return;

            double percent = SubtitleSizePercent switch
            {
                80 => 80,
                120 => 120,
                _ => 100,
            };
            foreach (TimedMetadataTrack track in tracks)
            {
                if (!string.IsNullOrWhiteSpace(requestedLabel))
                    track.Label = requestedLabel;
                // Text formatting and source times belong to the application
                // renderer. Do not overwrite its authored runs or shift twice.
                if (IsApplicationSubtitleTrack(track))
                    continue;
                ForEachCueSnapshot(track, mediaCue =>
                {
                    if (mediaCue is not TimedTextCue cue)
                        return;

                    ApplyCueStyle(cue, percent);
                    if (subtitleDelay == TimeSpan.Zero)
                        return;

                    TimeSpan shifted = cue.StartTime + subtitleDelay;
                    cue.StartTime = shifted < TimeSpan.Zero
                        ? TimeSpan.Zero
                        : shifted;
                });
            }

            if (!string.IsNullOrWhiteSpace(requestedCandidateId))
            {
                lock (subtitleLabelGate)
                {
                    // Stop clears this dictionary under the same lock after it
                    // dropped the media source; a late resolver must not refill
                    // it for the next session.
                    if (!IsAttachmentCurrent(requestedHandle))
                        return;
                    if (!materializedSubtitleTracks.TryGetValue(
                            requestedCandidateId,
                            out List<TimedMetadataTrack>? materialized))
                    {
                        materialized = [];
                        materializedSubtitleTracks[requestedCandidateId] = materialized;
                    }
                    foreach (TimedMetadataTrack track in tracks)
                    {
                        if (!materialized.Any(candidate => ReferenceEquals(candidate, track)))
                            materialized.Add(track);
                    }
                }
            }

            diagnostic?.Invoke(
                $"External subtitle source resolved: tracks={tracks.Count}");
        }
        catch (Exception exception) when (IsRecoverableTimedTextFailure(exception))
        {
            diagnostic?.Invoke(
                $"External subtitle source post-processing failed: " +
                $"error={exception.GetType().Name}");
        }

        uiCallbacks.Post(() =>
        {
            try
            {
                if (!IsAttachmentCurrent(requestedHandle))
                    return;
                if (mediaPlaybackItem is not null)
                    SynchronizeSubtitleTracks(mediaPlaybackItem);
                if (!string.IsNullOrWhiteSpace(requestedCandidateId) &&
                    string.Equals(
                        subtitleCatalog.GetSelectedCandidateId(requestedHandle),
                        requestedCandidateId,
                        StringComparison.Ordinal))
                {
                    TrySelectMaterializedCandidate(requestedCandidateId);
                }
                else
                {
                    ApplyPreferredSubtitleTrack(mediaPlaybackItem);
                }
                PlaybackStateChanged?.Invoke(this, EventArgs.Empty);
            }
            catch (Exception exception) when (IsRecoverableTimedTextFailure(exception))
            {
                diagnostic?.Invoke(
                    $"External subtitle UI refresh failed: " +
                    $"error={exception.GetType().Name}");
            }
        });
    }

    public Task PlayUriAsync(
        Uri uri,
        IReadOnlyList<(Uri Url, string Language)> subtitles,
        CancellationToken cancellationToken = default,
        bool isLoopingEnabled = false)
    {
        ArgumentNullException.ThrowIfNull(subtitles);
        return PlayUriAsync(
            uri,
            subtitles.Select(subtitle => new PlaybackSubtitleSource(
                subtitle.Url,
                subtitle.Language,
                subtitle.Language)).ToArray(),
            cancellationToken,
            isLoopingEnabled);
    }

    public async Task PlayUriAsync(
        Uri uri,
        IReadOnlyList<PlaybackSubtitleSource> subtitles,
        CancellationToken cancellationToken = default,
        bool isLoopingEnabled = false,
        StremioStreamItemState? streamState = null)
    {
        ArgumentNullException.ThrowIfNull(uri);
        ArgumentNullException.ThrowIfNull(subtitles);
        if (!uri.IsAbsoluteUri)
            throw new ArgumentException("Playback URL must be absolute.", nameof(uri));

        await operationGate.WaitAsync(cancellationToken);
        PlaybackSessionContext<MediaPlayer>? session = null;
        try
        {
            await StopCoreAsync();
            BeginStreamState(streamState);
#if STREMIO_QA_CHANNEL
            qaUriSource = uri;
#endif
            mediaSource = MediaSource.CreateFromUri(uri);
            IReadOnlyList<PlaybackSubtitleSource> downloadedSubtitles =
                AttachRemoteSubtitles(mediaSource, subtitles);

            mediaPlaybackItem = new MediaPlaybackItem(mediaSource);
            BindMediaPlaybackItem(mediaPlaybackItem);
            var player = new MediaPlayer
            {
                AutoPlay = false,
                IsLoopingEnabled = isLoopingEnabled,
            };
#if STREMIO_QA_CHANNEL || STREMIO_XBOX_TORRENT_COMPATIBILITY_STARTUP
            if (UsesOwnedProbeCommands) preparedOwnedManager = new(player, player.CommandManager);
            else
#endif
            player.CommandManager.IsEnabled = true;
            ConfigureAudioOutput(player);
            session = playbackSessions.Begin(player);
            PlaybackAttachmentHandle attachmentHandle =
                subtitleCatalog.Begin(session.Generation);
            BindPendingTimedTextSources(attachmentHandle);
            subtitleAttachmentCancellation = new CancellationTokenSource();
            StartRemoteSubtitleDownloads(
                attachmentHandle,
                downloadedSubtitles,
                subtitleAttachmentCancellation.Token);
            activeSession = session;
            mediaPlayer = player;
            InitializeSubtitlePresentation(mediaPlaybackItem);
            mediaPlayerEvents = new MediaPlayerEventSubscription(
                this,
                session,
                player);
            await PrepareAndStartPlaybackAsync(
                player,
                mediaPlaybackItem,
                cancellationToken);
            await session.WaitForStartAsync(cancellationToken);
        }
        catch (Exception primaryError)
        {
            // On Xbox, MediaFailed usually arrives during the video-track
            // preflight; PlaybackFailed cleanup then cancels this startup.
            // Surface that failure so callers do not treat it as user cancellation.
            Exception startupError =
                session?.PreferStartFailure(primaryError) ?? primaryError;
            try
            {
                await StopCoreAsync();
            }
            catch (Exception cleanupError)
            {
                throw PlaybackCleanupCoordinator.CombineFailures(
                    startupError,
                    cleanupError);
            }

            if (ReferenceEquals(startupError, primaryError))
                throw;
            throw startupError;
        }
        finally
        {
            operationGate.Release();
        }
    }

    private void BindPendingTimedTextSources(PlaybackAttachmentHandle handle)
    {
        lock (subtitleLabelGate)
        {
            TimedTextSource[] sources = requestedSubtitleHandles.Keys.ToArray();
            foreach (TimedTextSource source in sources)
                requestedSubtitleHandles[source] = handle;
        }
    }

    private static async ValueTask DisposeStreamsAsync(
        CloneableRandomAccessStream? videoStream,
        IReadOnlyList<CloneableRandomAccessStream> subtitleStreams)
    {
        var errors = new List<Exception>();
        foreach (CloneableRandomAccessStream subtitleStream in subtitleStreams)
        {
            try
            {
                await subtitleStream.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception error)
            {
                errors.Add(error);
            }
        }

        if (videoStream is not null)
        {
            try
            {
                await videoStream.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception error)
            {
                errors.Add(error);
            }
        }

        if (errors.Count == 1)
            throw errors[0];
        if (errors.Count > 1)
            throw new AggregateException(errors);
    }

    public async ValueTask DisposeAsync()
    {
        try { await StopAsync(); }
        finally
        {
            if (freezeDiagnosticWriter is { } writer)
            {
                freezeDiagnosticWriter = null;
                await writer.DisposeAsync();
            }
        }
    }

    private void OnBufferingStarted(
        PlaybackSessionContext<MediaPlayer> session,
        MediaPlayer sender)
    {
        playbackSessions.TryDispatchCurrent(
            session,
            sender,
            uiCallbacks.Invoke,
            () =>
            {
                bufferState.MarkBufferingStarted();
                BufferingStarted?.Invoke(this, EventArgs.Empty);
            });
    }

    private void OnBufferingEnded(
        PlaybackSessionContext<MediaPlayer> session,
        MediaPlayer sender)
    {
        if (torrentBufferPolicy is { WantsPlay: true, Waiting: true })
            return;
        playbackSessions.TryDispatchCurrent(
            session,
            sender,
            uiCallbacks.Invoke,
            () =>
            {
                bufferState.MarkBufferingEnded();
                BufferingEnded?.Invoke(this, EventArgs.Empty);
            });
    }

    private void OnMediaOpened(
        PlaybackSessionContext<MediaPlayer> session,
        MediaPlayer sender,
        MediaPlaybackSession playbackSession)
    {
        using var trace = TraceCall(PlaybackCallKind.MediaOpenedCallback);
        if (!playbackSessions.TryMarkMediaOpened(session, sender))
            return;

        CaptureVideoDimensions(
            session,
            sender,
            playbackSession,
            playbackSession);
        CapturePlaybackTimeline(
            session,
            sender,
            playbackSession,
            playbackSession);
        playbackSessions.TryDispatchCurrent(
            session,
            sender,
            uiCallbacks.Invoke,
            () =>
            {
                using var uiTrace = TraceCall(PlaybackCallKind.MediaOpenedUi);
#if STREMIO_QA_CHANNEL || STREMIO_XBOX_TORRENT_COMPATIBILITY_STARTUP
                LateSurfaceProbeSample lateOpenedCandidate = BeginLateSurfaceProbeSample(sender);
#endif
                torrentMediaOpened = true;
                RefreshSubtitlePresentation();
                VideoDimensionsChanged?.Invoke(this, EventArgs.Empty);
                MediaOpened?.Invoke(this, EventArgs.Empty);
#if STREMIO_QA_CHANNEL || STREMIO_XBOX_TORRENT_COMPATIBILITY_STARTUP
                // Mark only after existing UI work returns. Nested timer reads
                // during that work cannot attach before this callback completes.
                MarkLateSurfaceProbeMediaOpened(lateOpenedCandidate, session, sender);
#endif
            });
        uiCallbacks.Post(() =>
        {
            ApplyPreferredAudioTrack(mediaPlaybackItem);
            ApplyPreferredSubtitleTrack(mediaPlaybackItem);
        });
    }

    private async Task PrepareAndStartPlaybackAsync(
        MediaPlayer player,
        MediaPlaybackItem item,
        CancellationToken cancellationToken,
        TimeSpan? initialPosition = null)
    {
        if (!string.Equals(
                deviceFamily,
                "Windows.Xbox",
                StringComparison.Ordinal))
        {
            playbackSurface.AttachAndPlay(
                player,
                item,
                candidate => StartBufferedOrDirectPlayback(candidate, initialPosition));
            return;
        }

        var videoTrackReady = new TaskCompletionSource<string>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        TypedEventHandler<MediaPlaybackItem, IVectorChangedEventArgs>? handler = null;
        handler = (sender, _) =>
        {
            if (TryGetVideoTrackDiagnostics(sender, out string details))
                videoTrackReady.TrySetResult(details);
        };

        item.VideoTracksChanged += handler;
        try
        {
#if STREMIO_QA_CHANNEL || STREMIO_XBOX_TORRENT_COMPATIBILITY_STARTUP
            if (!TryPrepareSurfaceProbe(player, item, cancellationToken))
#endif
            {
                using (TraceCall(PlaybackCallKind.SurfaceAttach)) playbackSurface.Attach(player, item);
            }

            string? trackDiagnostics = TryGetVideoTrackDiagnostics(
                item,
                out string discoveredDiagnostics)
                    ? discoveredDiagnostics
                    : null;
            if (trackDiagnostics is null)
            {
                try
                {
                    trackDiagnostics = await videoTrackReady.Task.WaitAsync(
                        TimeSpan.FromSeconds(8),
                        cancellationToken);
                }
                catch (TimeoutException)
                {
                    diagnostic?.Invoke(
                        "Xbox video codec preflight timed out; " +
                        "continuing without track metadata.");
                }
            }

            if (trackDiagnostics is not null)
                diagnostic?.Invoke(
                    $"Xbox video preflight: {trackDiagnostics}");

            try
            {
                using var displayTrace = TraceCall(PlaybackCallKind.DisplayMetadata);
                var mode = Windows.Graphics.Display.Core.HdmiDisplayInformation
                    .GetForCurrentView()?.GetCurrentDisplayMode();
                if (mode is not null)
                    diagnostic?.Invoke(FormattableString.Invariant(
                        $"Xbox playback HDMI: resolution={mode.ResolutionWidthInRawPixels}x{mode.ResolutionHeightInRawPixels} refreshHz={mode.RefreshRate:F3} bitsPerPixel={mode.BitsPerPixel} colorSpace={mode.ColorSpace}"));
            }
            catch (Exception error) when (IsDiagnosticUnavailable(error))
            {
                diagnostic?.Invoke($"Xbox playback HDMI unavailable: {error.GetType().Name}");
            }

            StartBufferedOrDirectPlayback(player, initialPosition);
        }
        finally
        {
            item.VideoTracksChanged -= handler;
        }
    }

    private bool TryGetVideoTrackDiagnostics(
        MediaPlaybackItem item,
        out string details)
    {
        using var trace = TraceCall(PlaybackCallKind.VideoMetadata);
        details = string.Empty;
        try
        {
            int trackCount = item.VideoTracks.Count;
            for (int index = 0; index < trackCount; index++)
            {
                VideoTrack track = item.VideoTracks[index];
                var properties = track.GetEncodingProperties();
                string subtype = properties.Subtype?.Trim() ?? string.Empty;
                if (string.IsNullOrWhiteSpace(subtype))
                    continue;

                var support = track.SupportInfo;
                uint frameRateNumerator = properties.FrameRate.Numerator;
                uint frameRateDenominator = properties.FrameRate.Denominator;
                string frameRate = frameRateDenominator == 0
                    ? "unknown"
                    : $"{frameRateNumerator}/{frameRateDenominator}";
                details =
                    $"codec={subtype} " +
                    $"resolution={properties.Width}x{properties.Height} " +
                    $"bitrate={properties.Bitrate} " +
                    $"frameRate={frameRate} " +
                    $"decoderStatus={support.DecoderStatus} " +
                    $"mediaSourceStatus={support.MediaSourceStatus}";
                return true;
            }
        }
        catch (Exception error) when (
            error is InvalidOperationException or ArgumentException or COMException)
        {
            diagnostic?.Invoke(
                $"Xbox video codec inspection failed: error={error.GetType().Name}");
        }

        return false;
    }

    private void BindMediaPlaybackItem(MediaPlaybackItem item)
    {
        item.AudioTracksChanged += PlaybackItem_AudioTracksChanged;
        item.TimedMetadataTracksChanged += PlaybackItem_TimedMetadataTracksChanged;
    }

    private void UnbindMediaPlaybackItem(MediaPlaybackItem? item)
    {
        UnbindSubtitlePresentation();
        if (item is null)
            return;
        item.AudioTracksChanged -= PlaybackItem_AudioTracksChanged;
        item.TimedMetadataTracksChanged -= PlaybackItem_TimedMetadataTracksChanged;
    }

    private void PlaybackItem_AudioTracksChanged(
        MediaPlaybackItem sender,
        IVectorChangedEventArgs args)
    {
        uiCallbacks.Post(() => ApplyPreferredAudioTrack(sender));
    }

    private void PlaybackItem_TimedMetadataTracksChanged(
        MediaPlaybackItem sender,
        IVectorChangedEventArgs args)
    {
        uiCallbacks.Post(() =>
        {
            if (!ReferenceEquals(sender, mediaPlaybackItem))
                return;
            SynchronizeSubtitleTracks(sender);
            ApplyPreferredSubtitleTrack(sender);
            RefreshSubtitlePresentation(refreshCueCache: true);
            PlaybackStateChanged?.Invoke(this, EventArgs.Empty);
        });
    }

    private void ApplyPreferredAudioTrack(MediaPlaybackItem? item)
    {
        using var trace = TraceCall(PlaybackCallKind.AudioSelection);
        if (item is null || !ReferenceEquals(item, mediaPlaybackItem) ||
            item.AudioTracks.Count == 0)
        {
            return;
        }

        IReadOnlyList<string?> languages = PlaybackCollectionSnapshot.Capture(
            () => item.AudioTracks.Count,
            trackIndex => item.AudioTracks[trackIndex].Language);
        int selected = StremioStreamStatePolicy.SelectAudio(
            languages,
            streamState?.AudioTrack,
            defaultAudioLanguage);
        if (selected >= 0)
            item.AudioTracks.SelectedIndex = selected;
    }

    private void ApplyPreferredSubtitleTrack(MediaPlaybackItem? item)
    {
        using var trace = TraceCall(PlaybackCallKind.SubtitleSelection);
        if (item is null || !ReferenceEquals(item, mediaPlaybackItem) ||
            item.TimedMetadataTracks.Count == 0 ||
            !subtitleSelectionState.ShouldApplyDefault)
        {
            return;
        }

        PresentSubtitleTrack(item, SelectPreferredSubtitleTrackIndex(item));
    }

    // The saved track first; without one the PR #22 language rule. Both read
    // the subtitle list's order, so two files in one language give the same
    // pick whichever Windows decodes first; a picked file still loading
    // shows nothing until it is decoded or fails.
    private int SelectPreferredSubtitleTrackIndex(MediaPlaybackItem item)
    {
        if (string.IsNullOrWhiteSpace(defaultSubtitleLanguage))
            return -1;

        PlaybackSubtitleOrder ordered = GetOrderedSubtitleOptions(item);
        return ordered.TrackIndex(StremioStreamStatePolicy.SelectSubtitle(
            ordered.Options,
            streamState?.SubtitleTrack,
            defaultSubtitleLanguage,
            secondarySubtitleLanguage));
    }

    private void ConfigureAudioOutput(MediaPlayer? player)
    {
        if (player is null)
            return;
        player.AudioCategory = MediaPlayerAudioCategory.Movie;
        player.AudioDeviceType = surroundSoundEnabled
            ? MediaPlayerAudioDeviceType.Console
            : MediaPlayerAudioDeviceType.Multimedia;
    }

    private static void ShiftTrackCues(
        TimedMetadataTrack track,
        TimeSpan delta)
    {
        ForEachCueSnapshot(track, cue =>
        {
            TimeSpan shifted = cue.StartTime + delta;
            cue.StartTime = shifted < TimeSpan.Zero
                ? TimeSpan.Zero
                : shifted;
        });
    }

    private void ApplySubtitleStyleToCurrentCues()
    {
        try
        {
            ApplyNativeSubtitleStyleToCurrentCues();
        }
        catch (Exception error) when (IsRecoverableTimedTextFailure(error))
        {
            diagnostic?.Invoke($"Native subtitle style unavailable: error={error.GetType().Name}");
        }
    }

    private void ApplyNativeSubtitleStyleToCurrentCues()
    {
        MediaPlaybackItem? item = mediaPlaybackItem;
        if (item is null)
            return;
        double percent = SubtitleSizePercent switch
        {
            80 => 80,
            120 => 120,
            _ => 100,
        };
        foreach (TimedMetadataTrack track in PlaybackCollectionSnapshot.Capture(
            () => item.TimedMetadataTracks.Count, index => item.TimedMetadataTracks[index]))
        {
            if (IsApplicationSubtitleTrack(track))
                continue;
            ForEachCueSnapshot(track, cue =>
            {
                if (cue is TimedTextCue timedTextCue)
                    ApplyCueStyle(timedTextCue, percent);
            });
        }
    }

    private static void ForEachCueSnapshot(
        TimedMetadataTrack track,
        Action<IMediaCue> callback)
    {
        IReadOnlyList<IMediaCue> cues = PlaybackCollectionSnapshot.Capture(
            () => track.Cues.Count,
            cueIndex => track.Cues[cueIndex]);
        foreach (IMediaCue cue in cues)
            callback(cue);
    }

    private static bool IsRecoverableTimedTextFailure(Exception exception) =>
        PlaybackCollectionSnapshot.IsRecoverableMutation(exception);

    private void ApplyCueStyle(TimedTextCue cue, double percent)
    {
        cue.CueStyle.FontSize = new TimedTextDouble
        {
            Unit = TimedTextUnit.Percentage,
            Value = percent * subtitleLayout.TextScale,
        };
        cue.CueStyle.Foreground = ParseSubtitleColor(
            subtitleForegroundColor,
            Colors.White);
        cue.CueStyle.Background = ParseSubtitleColor(
            subtitleBackgroundColor,
            Color.FromArgb(0, 0, 0, 0));
        cue.CueStyle.OutlineColor = ParseSubtitleColor(
            subtitleOutlineColor,
            Colors.Black);
        ApplySubtitleSafeRegion(cue);
    }

    private void ApplySubtitleSafeRegion(TimedTextCue cue)
    {
        if (deviceFamily != "Windows.Xbox" || cue.CueRegion is not TimedTextRegion region)
            return;
        SubtitleRegionBaseline original = subtitleRegions.GetValue(region,
            value => new(value.Position, value.Extent));
        PlaybackVideoDimensions video = VideoDimensions;
        if ((original.Position.Unit == TimedTextUnit.Pixels || original.Extent.Unit == TimedTextUnit.Pixels) && !video.IsAvailable)
            return;
        double positionWidth = original.Position.Unit == TimedTextUnit.Pixels ? video.Width : 100;
        double positionHeight = original.Position.Unit == TimedTextUnit.Pixels ? video.Height : 100;
        double extentWidth = original.Extent.Unit == TimedTextUnit.Pixels ? video.Width : 100;
        double extentHeight = original.Extent.Unit == TimedTextUnit.Pixels ? video.Height : 100;
        ShellInsets safe = subtitleLayout.Insets;
        var x = ShellLayoutPolicy.ConstrainRegionAxis(original.Position.X / positionWidth,
            original.Extent.Width / extentWidth, safe.Left, safe.Right);
        var y = ShellLayoutPolicy.ConstrainRegionAxis(original.Position.Y / positionHeight,
            original.Extent.Height / extentHeight, safe.Top, safe.Bottom);
        region.Position = new TimedTextPoint { Unit = TimedTextUnit.Percentage, X = x.Start * 100, Y = y.Start * 100 };
        region.Extent = new TimedTextSize { Unit = TimedTextUnit.Percentage, Width = x.Length * 100, Height = y.Length * 100 };
    }

    private static Color ParseSubtitleColor(string? value, Color fallback)
    {
        if (!StremioSubtitleColor.TryParse(
                value,
                out StremioSubtitleColor parsed))
        {
            return fallback;
        }

        return Color.FromArgb(
            parsed.Alpha,
            parsed.Red,
            parsed.Green,
            parsed.Blue);
    }

    private void OnNaturalVideoSizeChanged(
        PlaybackSessionContext<MediaPlayer> session,
        MediaPlayer player,
        MediaPlaybackSession sender,
        MediaPlaybackSession expectedSender)
    {
        CaptureVideoDimensions(session, player, sender, expectedSender);
        playbackSessions.TryDispatchCurrent(session, player, uiCallbacks.Invoke,
            () =>
            {
                RefreshSubtitlePresentation();
                VideoDimensionsChanged?.Invoke(this, EventArgs.Empty);
            });
    }

    private void CaptureVideoDimensions(
        PlaybackSessionContext<MediaPlayer> session,
        MediaPlayer player,
        MediaPlaybackSession sender,
        MediaPlaybackSession expectedSender)
    {
        PlaybackVideoDimensionCapture.Capture(
            playbackSessions,
            session,
            player,
            sender,
            expectedSender,
            MediaPlaybackSessionDimensionReader.Instance);
    }

    private void OnPositionChanged(
        PlaybackSessionContext<MediaPlayer> session,
        MediaPlayer player,
        MediaPlaybackSession sender,
        MediaPlaybackSession expectedSender)
    {
        CapturePlaybackTimeline(session, player, sender, expectedSender);
        playbackSessions.TryDispatchCurrent(
            session,
            player,
            uiCallbacks.Invoke,
            () =>
            {
                RefreshSubtitlePresentation();
                PositionChanged?.Invoke(this, EventArgs.Empty);
            });
    }

    private void OnSeekCompleted(
        PlaybackSessionContext<MediaPlayer> session,
        MediaPlayer player,
        MediaPlaybackSession sender,
        MediaPlaybackSession expectedSender)
    {
        if (!ReferenceEquals(sender, expectedSender))
            return;
        // Assigning Position can immediately raise PositionChanged while the
        // native source is still fetching the seek target. Only the native
        // completion event is evidence that the seek actually finished.
        playbackSessions.TryDispatchCurrent(
            session,
            player,
            uiCallbacks.Invoke,
            () =>
            {
                if (Interlocked.Exchange(ref seekPending, 0) == 1)
                {
                    CompleteTorrentBufferSeek();
                    subtitlePresentationSuppressed = false;
                    RefreshSubtitlePresentation(refreshCueCache: true);
                    SeekCompleted?.Invoke(this, EventArgs.Empty);
                }
            });
    }

    private void OnNaturalDurationChanged(
        PlaybackSessionContext<MediaPlayer> session,
        MediaPlayer player,
        MediaPlaybackSession sender,
        MediaPlaybackSession expectedSender)
    {
        CapturePlaybackTimeline(session, player, sender, expectedSender);
    }

    private void CapturePlaybackTimeline(
        PlaybackSessionContext<MediaPlayer> session,
        MediaPlayer player,
        MediaPlaybackSession sender,
        MediaPlaybackSession expectedSender)
    {
        PlaybackTimelineCapture.Capture(
            playbackSessions,
            session,
            player,
            sender,
            expectedSender,
            freezeTimelineReader ?? MediaPlaybackSessionTimelineReader.Instance);
    }

    private void OnPlaybackStateChanged(
        PlaybackSessionContext<MediaPlayer> session,
        MediaPlayer player,
        MediaPlaybackSession sender,
        MediaPlaybackSession expectedSender)
    {
        using var trace = TraceCall(PlaybackCallKind.PlaybackStateCallback);
        if (!ReferenceEquals(sender, expectedSender) ||
            !playbackSessions.IsCurrent(session, player))
        {
            return;
        }

        if (sender.PlaybackState == MediaPlaybackState.Playing)
            playbackSessions.TryMarkPlaying(session, player);

        playbackSessions.TryDispatchCurrent(
            session,
            player,
            uiCallbacks.Invoke,
            () =>
            {
                using var uiTrace = TraceCall(PlaybackCallKind.PlaybackStateUi);
                if (ReadPlaybackState(sender) == MediaPlaybackState.Playing)
                    subtitlePresentationSuppressed = false;
                else if (ReadPlaybackState(sender) != MediaPlaybackState.Buffering &&
                    torrentBufferPolicy?.WantsPlay != true)
                    playbackStallDiagnostics.ResetObservation();
                RefreshSubtitlePresentation();
                PlaybackStateChanged?.Invoke(this, EventArgs.Empty);
            });
    }

    private static PlaybackControlState GetControlState(
        MediaPlaybackState? state) => state switch
    {
        MediaPlaybackState.Opening => PlaybackControlState.Opening,
        MediaPlaybackState.Buffering => PlaybackControlState.Buffering,
        MediaPlaybackState.Playing => PlaybackControlState.Playing,
        MediaPlaybackState.Paused => PlaybackControlState.Paused,
        _ => PlaybackControlState.None,
    };

    private void OnMediaFailed(
        PlaybackSessionContext<MediaPlayer> session,
        MediaPlayer sender,
        MediaPlayerFailedEventArgs args)
    {
        if (!playbackSessions.IsCurrent(session, sender))
            return;

        string errorMessage = PlaybackFailureMessagePolicy.Normalize(args.ErrorMessage);
        diagnostic?.Invoke(
            $"Media playback failed: error={args.Error} " +
            $"extended=0x{args.ExtendedErrorCode.HResult:X8} " +
            $"message={errorMessage}");
        if (!playbackSessions.TryMarkFailed(
                session,
                sender,
                new InvalidOperationException(errorMessage)))
        {
            return;
        }

        playbackSessions.TryDispatchCurrent(
            session,
            sender,
            uiCallbacks.Invoke,
            () =>
            {
                ClearSubtitlePresentation(suppress: true);
                PlaybackFailed?.Invoke(
                    this,
                    new PlaybackFailureEventArgs(errorMessage));
            });
    }

    private void OnMediaEnded(
        PlaybackSessionContext<MediaPlayer> session,
        MediaPlayer sender)
    {
        playbackSessions.TryDispatchCurrent(
            session,
            sender,
            uiCallbacks.Invoke,
            () =>
            {
                ClearSubtitlePresentation(suppress: !sender.IsLoopingEnabled);
                PlaybackEnded?.Invoke(this, EventArgs.Empty);
            });
    }

    private sealed class MediaPlayerElementSurface :
        IPlaybackSurface<MediaPlayer, IMediaPlaybackSource>
    {
        private readonly MediaPlayerElement element;

        public MediaPlayerElementSurface(MediaPlayerElement element)
        {
            this.element = element;
        }

        public MediaPlayer? Player => element.MediaPlayer;

        public IMediaPlaybackSource? Source
        {
            get => element.Source;
            set
            {
                // Clearing the source of an element with no player could make
                // it create a default player, an idle media session.
                if (value is null && element.MediaPlayer is null)
                    return;
                element.Source = value;
            }
        }

        public bool IsFullWindow
        {
            get => element.IsFullWindow;
            set => element.IsFullWindow = value;
        }

        public void SetPlayer(MediaPlayer? player)
        {
            element.SetMediaPlayer(player);
        }
    }

    private sealed class MediaPlayerEventSubscription
    {
        private readonly PlaybackService owner;
        private readonly PlaybackSessionContext<MediaPlayer> session;
        private readonly MediaPlayer player;
        private readonly MediaPlaybackSession playbackSession;
        private readonly PlaybackEventDetachment detachment;

        public MediaPlayerEventSubscription(
            PlaybackService owner,
            PlaybackSessionContext<MediaPlayer> session,
            MediaPlayer player)
        {
            this.owner = owner;
            this.session = session;
            this.player = player;
            playbackSession = player.PlaybackSession;
            detachment = new PlaybackEventDetachment(
                () => player.BufferingStarted -= Player_BufferingStarted,
                () => player.BufferingEnded -= Player_BufferingEnded,
                () => player.MediaOpened -= Player_MediaOpened,
                () => player.MediaEnded -= Player_MediaEnded,
                () => player.MediaFailed -= Player_MediaFailed,
                () => playbackSession.PlaybackStateChanged -=
                    PlaybackSession_PlaybackStateChanged,
                () => playbackSession.NaturalVideoSizeChanged -=
                    PlaybackSession_NaturalVideoSizeChanged,
                () => playbackSession.PositionChanged -=
                    PlaybackSession_PositionChanged,
                () => playbackSession.SeekCompleted -=
                    PlaybackSession_SeekCompleted,
                () => playbackSession.NaturalDurationChanged -=
                    PlaybackSession_NaturalDurationChanged);

            player.BufferingStarted += Player_BufferingStarted;
            player.BufferingEnded += Player_BufferingEnded;
            player.MediaOpened += Player_MediaOpened;
            player.MediaEnded += Player_MediaEnded;
            player.MediaFailed += Player_MediaFailed;
            playbackSession.PlaybackStateChanged +=
                PlaybackSession_PlaybackStateChanged;
            playbackSession.NaturalVideoSizeChanged +=
                PlaybackSession_NaturalVideoSizeChanged;
            playbackSession.PositionChanged +=
                PlaybackSession_PositionChanged;
            playbackSession.SeekCompleted +=
                PlaybackSession_SeekCompleted;
            playbackSession.NaturalDurationChanged +=
                PlaybackSession_NaturalDurationChanged;
        }

        public void Detach()
        {
            detachment.Detach();
        }

        private void Player_BufferingStarted(MediaPlayer sender, object args)
        {
            owner.OnBufferingStarted(session, sender);
        }

        private void Player_BufferingEnded(MediaPlayer sender, object args)
        {
            owner.OnBufferingEnded(session, sender);
        }

        private void Player_MediaOpened(MediaPlayer sender, object args)
        {
            owner.OnMediaOpened(session, sender, playbackSession);
        }

        private void Player_MediaEnded(MediaPlayer sender, object args)
        {
            owner.OnMediaEnded(session, sender);
        }

        private void Player_MediaFailed(
            MediaPlayer sender,
            MediaPlayerFailedEventArgs args)
        {
            owner.OnMediaFailed(session, sender, args);
        }

        private void PlaybackSession_PlaybackStateChanged(
            MediaPlaybackSession sender,
            object args)
        {
            owner.OnPlaybackStateChanged(
                session,
                player,
                sender,
                playbackSession);
        }

        private void PlaybackSession_NaturalVideoSizeChanged(
            MediaPlaybackSession sender,
            object args)
        {
            owner.OnNaturalVideoSizeChanged(
                session,
                player,
                sender,
                playbackSession);
        }

        private void PlaybackSession_PositionChanged(
            MediaPlaybackSession sender,
            object args)
        {
            owner.OnPositionChanged(
                session,
                player,
                sender,
                playbackSession);
        }

        private void PlaybackSession_SeekCompleted(
            MediaPlaybackSession sender,
            object args)
        {
            owner.OnSeekCompleted(session, player, sender, playbackSession);
        }

        private void PlaybackSession_NaturalDurationChanged(
            MediaPlaybackSession sender,
            object args)
        {
            owner.OnNaturalDurationChanged(
                session,
                player,
                sender,
                playbackSession);
        }
    }

    private sealed class MediaPlaybackSessionDimensionReader :
        IPlaybackVideoDimensionReader<MediaPlaybackSession>
    {
        public static MediaPlaybackSessionDimensionReader Instance { get; } = new();

        public uint GetWidth(MediaPlaybackSession playbackSession)
        {
            return playbackSession.NaturalVideoWidth;
        }

        public uint GetHeight(MediaPlaybackSession playbackSession)
        {
            return playbackSession.NaturalVideoHeight;
        }
    }

    private sealed class MediaPlaybackSessionTimelineReader :
        IPlaybackTimelineReader<MediaPlaybackSession>
    {
        public static MediaPlaybackSessionTimelineReader Instance { get; } = new();

        public TimeSpan GetPosition(MediaPlaybackSession playbackSession)
        {
            return playbackSession.Position;
        }

        public TimeSpan GetNaturalDuration(MediaPlaybackSession playbackSession)
        {
            return playbackSession.NaturalDuration;
        }

    }

    private sealed record PlaybackCleanupResources(
        MediaPlayerEventSubscription? Events,
        MediaPlayer? Player,
        MediaSource? Source,
        CloneableRandomAccessStream? Stream)
    {
        public IReadOnlyList<CloneableRandomAccessStream> SubtitleStreams { get; set; } = [];
    }

}

public sealed class PlaybackFailureEventArgs : EventArgs
{
    public PlaybackFailureEventArgs(string message)
    {
        Message = message;
    }

    public string Message { get; }
}
