using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.UI.Xaml;

namespace Stremio.Playback;

public sealed partial class PlaybackService
{
    // Only the UI dispatcher owns subscriptions, cue caches and the published
    // snapshot. Native callbacks carry an item, track and selection epoch so an
    // old callback cannot repopulate subtitles after Off, a seek or a new video.
    private readonly Dictionary<TimedMetadataTrack, SubtitleTrackSubscription>
        subtitleTrackSubscriptions = new(ReferenceEqualityComparer.Instance);
    private TimedMetadataTrack? applicationSubtitleTrack;
    private DispatcherTimer? subtitlePresentationTimer;
    private long subtitlePresentationEpoch;
    private bool subtitlePresentationSuppressed;

    public event EventHandler? SubtitlePresentationChanged;

    public SubtitlePresentationSnapshot SubtitlePresentation { get; private set; } =
        SubtitlePresentationSnapshot.Empty;

    private sealed class SubtitleTrackSubscription
    {
        public required MediaPlaybackItem Item { get; init; }
        public required TimedMetadataTrack Track { get; init; }
        public required long Generation { get; init; }
        public required Windows.Foundation.TypedEventHandler<TimedMetadataTrack, MediaCueEventArgs>
            Entered { get; init; }
        public required Windows.Foundation.TypedEventHandler<TimedMetadataTrack, MediaCueEventArgs>
            Exited { get; init; }
        public SubtitleCueCache<TimedTextCue> Cues { get; } = new();
        public int CueCount { get; set; } = -1;
        public PlaybackVideoDimensions VideoDimensions { get; set; } = PlaybackVideoDimensions.Waiting;
#if STREMIO_QA_CHANNEL
        public int TracedCueEvents { get; set; }
#endif
    }

    private static bool IsApplicationSubtitleTrack(TimedMetadataTrack track) =>
        track.TimedMetadataKind is TimedMetadataKind.Caption or TimedMetadataKind.Subtitle;

    private static TimedMetadataTrackPresentationMode SubtitlePresentationMode(
        TimedMetadataTrack track) => IsApplicationSubtitleTrack(track)
            ? TimedMetadataTrackPresentationMode.ApplicationPresented
            : TimedMetadataTrackPresentationMode.PlatformPresented;

    private void InitializeSubtitlePresentation(MediaPlaybackItem item)
    {
        subtitlePresentationSuppressed = false;
        SynchronizeSubtitleTracks(item);
    }

    private void SynchronizeSubtitleTracks(MediaPlaybackItem item)
    {
        try
        {
            SynchronizeSubtitleTracksCore(item);
        }
        catch (Exception error) when (IsRecoverableTimedTextFailure(error))
        {
            diagnostic?.Invoke($"Subtitle track refresh deferred: error={error.GetType().Name}");
        }
    }

    private void SynchronizeSubtitleTracksCore(MediaPlaybackItem item)
    {
        PlaybackSessionContext<MediaPlayer>? session = activeSession;
        if (!ReferenceEquals(item, mediaPlaybackItem) || session is null ||
            !IsAttachmentCurrent(new PlaybackAttachmentHandle(session.Generation)))
        {
            return;
        }

        IReadOnlyList<TimedMetadataTrack> tracks = PlaybackCollectionSnapshot.Capture(
            () => item.TimedMetadataTracks.Count,
            index => item.TimedMetadataTracks[index]);
        bool completeSnapshot = tracks.Count == item.TimedMetadataTracks.Count;
        foreach (var pair in subtitleTrackSubscriptions.ToArray())
        {
            if (!ReferenceEquals(pair.Value.Item, item) ||
                (completeSnapshot && !tracks.Any(track => ReferenceEquals(track, pair.Key))))
            {
                DetachSubtitleTrack(pair.Value);
                subtitleTrackSubscriptions.Remove(pair.Key);
                if (ReferenceEquals(applicationSubtitleTrack, pair.Key))
                {
                    applicationSubtitleTrack = null;
                    ClearSubtitlePresentation();
                }
            }
        }

        foreach (TimedMetadataTrack track in tracks)
        {
            if (!IsApplicationSubtitleTrack(track) ||
                subtitleTrackSubscriptions.ContainsKey(track))
            {
                continue;
            }

            SubtitleTrackSubscription? subscription = null;
            subscription = new SubtitleTrackSubscription
            {
                Item = item,
                Track = track,
                Generation = session.Generation,
                Entered = (_, args) => QueueSubtitleCueRefresh(subscription!, args.Cue, exited: false),
                Exited = (_, args) => QueueSubtitleCueRefresh(subscription!, args.Cue, exited: true),
            };
            try
            {
                track.CueEntered += subscription.Entered;
                track.CueExited += subscription.Exited;
                subtitleTrackSubscriptions.Add(track, subscription);
            }
            catch (Exception error) when (IsRecoverableTimedTextFailure(error))
            {
                DetachSubtitleTrack(subscription);
            }
        }
    }

    private bool PresentSubtitleTrack(MediaPlaybackItem item, int selectedIndex)
    {
        if (!ReferenceEquals(item, mediaPlaybackItem))
            return false;

        try
        {
            SynchronizeSubtitleTracks(item);
            applicationSubtitleTrack = null;
            ClearSubtitlePresentation();
            int count = item.TimedMetadataTracks.Count;
            for (int index = 0; index < count; index++)
            {
                TimedMetadataTrack track = item.TimedMetadataTracks[index];
                bool selected = index == selectedIndex;
                item.TimedMetadataTracks.SetPresentationMode((uint)index,
                    selected ? SubtitlePresentationMode(track) : TimedMetadataTrackPresentationMode.Disabled);
                if (selected && IsApplicationSubtitleTrack(track))
                    applicationSubtitleTrack = track;
            }
            RefreshSubtitlePresentation(refreshCueCache: true);
            return true;
        }
        catch (Exception error) when (IsRecoverableTimedTextFailure(error))
        {
            applicationSubtitleTrack = null;
            ClearSubtitlePresentation();
            diagnostic?.Invoke($"Subtitle selection unavailable: error={error.GetType().Name}");
            return false;
        }
    }

    private void RecordManualSubtitleSelection()
    {
        if (activeSession is { } session)
            subtitleCatalog.ClearSelection(new PlaybackAttachmentHandle(session.Generation));
        subtitleSelectionState.LockUserSelection();
    }

    private bool IsCurrentSubtitleSubscription(SubtitleTrackSubscription subscription) =>
        ReferenceEquals(subscription.Item, mediaPlaybackItem) &&
        ReferenceEquals(subscription.Track, Volatile.Read(ref applicationSubtitleTrack)) &&
        IsAttachmentCurrent(new PlaybackAttachmentHandle(subscription.Generation));

    private void QueueSubtitleCueRefresh(SubtitleTrackSubscription subscription, IMediaCue cue, bool exited)
    {
        long epoch = Interlocked.Read(ref subtitlePresentationEpoch);
        if (!IsCurrentSubtitleSubscription(subscription))
            return;
        // A seek exits the cue on screen at the seek target, which is not where
        // the caption ended. seekPending is set before the position changes, so
        // it is read here, on the platform's thread, not after the UI post.
        bool endedByPlatform = exited && !IsSeeking;
        uiCallbacks.Post(() =>
        {
            if (epoch != Interlocked.Read(ref subtitlePresentationEpoch) ||
                !IsCurrentSubtitleSubscription(subscription))
            {
                return;
            }
            try
            {
                CacheSubtitleCue(subscription, cue);
                RefreshSubtitlePresentation(endedCue: endedByPlatform ? cue : null);
#if STREMIO_QA_CHANNEL
                if (!exited)
                    TraceSubtitleCue(subscription, cue, "entered");
                else if (!endedByPlatform)
                    TraceSubtitleCue(subscription, cue, "exited during a seek");
#endif
            }
            catch (Exception error) when (IsRecoverableTimedTextFailure(error))
            {
                diagnostic?.Invoke($"Subtitle cue unavailable: error={error.GetType().Name}");
            }
        });
    }

    private void RefreshSubtitlePresentation(bool refreshCueCache = false, IMediaCue? endedCue = null)
    {
        TimedMetadataTrack? track = applicationSubtitleTrack;
        if (track is null || subtitlePresentationSuppressed || IsSeeking ||
            !subtitleTrackSubscriptions.TryGetValue(track, out SubtitleTrackSubscription? subscription) ||
            !IsCurrentSubtitleSubscription(subscription))
        {
            subtitlePresentationTimer?.Stop();
            return;
        }

        try
        {
            MediaPlaybackSession playbackSession = mediaPlayer!.PlaybackSession;
            // The playback clock, rather than dispatcher elapsed time, remains
            // authoritative during pause, rate changes, buffering and seeks.
            TimeSpan position = playbackSession.Position;
            PlaybackVideoDimensions dimensions = VideoDimensions;
            if (subscription.VideoDimensions != dimensions)
            {
                subscription.Cues.UpdatePlacement(IsUpperSubtitleCue);
                subscription.VideoDimensions = dimensions;
            }
            int cueCount = track.Cues.Count;
            if (refreshCueCache || cueCount != subscription.CueCount)
            {
                foreach (IMediaCue cue in PlaybackCollectionSnapshot.Capture(
                    () => track.Cues.Count, index => track.Cues[index]))
                {
                    CacheSubtitleCue(subscription, cue);
                }
                subscription.CueCount = cueCount;
            }
            // Reselection during a paused cue does not necessarily raise a new
            // CueEntered event; ActiveCues also seeds cues not yet in Cues. A
            // retired caption the platform lists again (a seek back) comes back.
            IReadOnlyList<IMediaCue> platformActive = PlaybackCollectionSnapshot.Capture(
                () => track.ActiveCues.Count, index => track.ActiveCues[index]);
            foreach (IMediaCue cue in platformActive)
                CacheSubtitleCue(subscription, cue, reviveRetired: true);
            // In-band captions (HLS CC1) are open-ended: only the platform knows
            // which are still on screen, and where each one ended.
            subscription.Cues.SetPlatformActive(platformActive.OfType<TimedTextCue>());
            if (endedCue is TimedTextCue ended)
            {
                subscription.Cues.RecordPlatformEnd(ended, position);
                // Captions arrive for as long as the stream plays; ended ones
                // leave the cache once they cannot show again.
                subscription.Cues.RetireEnded(position, subtitleDelay);
#if STREMIO_QA_CHANNEL
                TraceSubtitleCue(subscription, ended, FormattableString.Invariant(
                    $"ended at {position.TotalSeconds:F3}"));
#endif
            }

            ImmutableArray<SubtitleCuePresentation> active =
                subscription.Cues.GetActive(position, subtitleDelay);
            if (!SubtitlePresentation.Cues.SequenceEqual(active))
            {
                SubtitlePresentation = active.IsEmpty
                    ? SubtitlePresentationSnapshot.Empty
                    : new SubtitlePresentationSnapshot(active);
                SubtitlePresentationChanged?.Invoke(this, EventArgs.Empty);
            }

            if (playbackSession.PlaybackState == MediaPlaybackState.Playing)
            {
                if (subtitlePresentationTimer is null)
                {
                    subtitlePresentationTimer = new DispatcherTimer
                    {
                        Interval = TimeSpan.FromMilliseconds(40),
                    };
                    subtitlePresentationTimer.Tick += SubtitlePresentationTimer_Tick;
                }
                if (!subtitlePresentationTimer.IsEnabled)
                    subtitlePresentationTimer.Start();
            }
            else
                subtitlePresentationTimer?.Stop();
        }
        catch (Exception error) when (IsRecoverableTimedTextFailure(error))
        {
            subtitlePresentationTimer?.Stop();
            diagnostic?.Invoke($"Subtitle presentation unavailable: error={error.GetType().Name}");
        }
    }

    private void SubtitlePresentationTimer_Tick(object? sender, object args) =>
        RefreshSubtitlePresentation();

    private void CacheSubtitleCue(
        SubtitleTrackSubscription subscription,
        IMediaCue mediaCue,
        bool reviveRetired = false)
    {
        if (mediaCue is not TimedTextCue cue ||
            subscription.Cues.Contains(cue) && !(reviveRetired && subscription.Cues.IsRetired(cue)))
        {
            return;
        }
        ImmutableArray<SubtitleTextRun> runs = ReadSubtitleRuns(cue);
        if (runs.IsEmpty)
            return;
        // Native Id may be empty or repeated. A cue-local identity also lets
        // simultaneous cues survive without one replacing another. Re-enabling
        // an HLS track hands out new objects for cues already cached; the cache
        // matches those by content so the cue is drawn once.
        string id = $"{subscription.Generation}:{RuntimeHelpers.GetHashCode(subscription.Track)}:" +
            $"{cue.Id}:{RuntimeHelpers.GetHashCode(cue)}";
        var presentation = new SubtitleCuePresentation(id, runs, IsUpperSubtitleCue(cue), cue.StartTime);
        subscription.Cues.TryAdd(cue, presentation, cue.Duration);
    }

#if STREMIO_QA_CHANNEL
    // QA logs show how the console times a track's cues (in-band CEA-608 cues
    // are open-ended and end on CueExited); the first events of a track suffice.
    private void TraceSubtitleCue(SubtitleTrackSubscription subscription, IMediaCue cue, string stage)
    {
        if (subscription.TracedCueEvents >= 24)
            return;
        subscription.TracedCueEvents++;
        string duration = SubtitleCueTimingPolicy.IsOpenEnded(cue.Duration)
            ? "open"
            : FormattableString.Invariant($"{cue.Duration.TotalSeconds:F3}");
        int lines = cue is TimedTextCue text ? text.Lines.Count : 0;
        diagnostic?.Invoke(FormattableString.Invariant(
            $"Subtitle cue {stage}: kind={subscription.Track.TimedMetadataKind} start={cue.StartTime.TotalSeconds:F3} duration={duration} lines={lines}"));
    }
#endif

    private static ImmutableArray<SubtitleTextRun> ReadSubtitleRuns(TimedTextCue cue)
    {
        var runs = ImmutableArray.CreateBuilder<SubtitleTextRun>();
        TimedTextStyle? cueStyle = cue.CueStyle;
        // The native decoder can supply a bold default even for a plain SRT.
        // The app's regular face is the baseline; explicit inline bold survives.
        bool baseBold = false;
        bool baseItalic = cueStyle?.FontStyle is TimedTextFontStyle.Italic or TimedTextFontStyle.Oblique;
        IReadOnlyList<TimedTextLine> lines = PlaybackCollectionSnapshot.Capture(
            () => cue.Lines.Count, index => cue.Lines[index]);
        bool firstLine = true;
        foreach (TimedTextLine line in lines)
        {
            if (!firstLine)
                runs.Add(new SubtitleTextRun("\n"));
            firstLine = false;
            string text = line.Text ?? string.Empty;
            IReadOnlyList<TimedTextSubformat> subformats = PlaybackCollectionSnapshot.Capture(
                () => line.Subformats.Count, index => line.Subformats[index]);
            var boundaries = new SortedSet<int> { 0, text.Length };
            foreach (TimedTextSubformat subformat in subformats)
            {
                boundaries.Add((int)Math.Min((long)subformat.StartIndex, text.Length));
                boundaries.Add((int)Math.Min((long)subformat.StartIndex + subformat.Length, text.Length));
            }
            int start = 0;
            foreach (int end in boundaries)
            {
                if (end <= start)
                    continue;
                bool bold = baseBold;
                bool italic = baseItalic;
                foreach (TimedTextSubformat subformat in subformats)
                {
                    if (start >= subformat.StartIndex &&
                        (long)start < (long)subformat.StartIndex + subformat.Length &&
                        subformat.SubformatStyle is TimedTextStyle style)
                    {
                        bold = style.FontWeight == TimedTextWeight.Bold;
                        italic = style.FontStyle is TimedTextFontStyle.Italic or TimedTextFontStyle.Oblique;
                    }
                }
                runs.Add(new SubtitleTextRun(text[start..end], bold, italic));
                start = end;
            }
        }
        return runs.ToImmutable();
    }

    private bool IsUpperSubtitleCue(TimedTextCue cue)
    {
        if (cue.CueRegion is not TimedTextRegion region)
            return false;
        PlaybackVideoDimensions video = VideoDimensions;
        TimedTextPoint position = region.Position;
        TimedTextSize extent = region.Extent;
        if ((position.Unit == TimedTextUnit.Pixels || extent.Unit == TimedTextUnit.Pixels) &&
            !video.IsAvailable)
        {
            return false;
        }
        double top = position.Y / (position.Unit == TimedTextUnit.Pixels ? video.Height : 100);
        double height = extent.Height / (extent.Unit == TimedTextUnit.Pixels ? video.Height : 100);
        return double.IsFinite(top) && double.IsFinite(height) && top >= 0 && height > 0 &&
            ((region.DisplayAlignment == TimedTextDisplayAlignment.Before && top <= .25) ||
                top + height <= .5);
    }

    private void NotifySubtitlePresentationStyleChanged() =>
        uiCallbacks.Invoke(() => SubtitlePresentationChanged?.Invoke(this, EventArgs.Empty));

    private void ClearSubtitlePresentation(bool suppress = false)
    {
        long epoch = Interlocked.Increment(ref subtitlePresentationEpoch);
        subtitlePresentationSuppressed |= suppress;
        subtitlePresentationTimer?.Stop();
        uiCallbacks.Invoke(() =>
        {
            // Seeks, track changes, Off, failures and the end of playback all
            // come through here; none of them may leave a held caption behind.
            foreach (SubtitleTrackSubscription subscription in subtitleTrackSubscriptions.Values)
                subscription.Cues.ReleaseHeldCaptions();
            if (epoch != Interlocked.Read(ref subtitlePresentationEpoch))
                return;
            if (!SubtitlePresentation.Cues.IsEmpty)
            {
                SubtitlePresentation = SubtitlePresentationSnapshot.Empty;
                SubtitlePresentationChanged?.Invoke(this, EventArgs.Empty);
            }
        });
    }

    private static void DetachSubtitleTrack(SubtitleTrackSubscription subscription)
    {
        try
        {
            subscription.Track.CueEntered -= subscription.Entered;
            subscription.Track.CueExited -= subscription.Exited;
        }
        catch (Exception error) when (IsRecoverableTimedTextFailure(error))
        {
            // A native source may already be closed while ownership is retired.
        }
    }

    private void UnbindSubtitlePresentation()
    {
        applicationSubtitleTrack = null;
        ClearSubtitlePresentation(suppress: true);
        if (subtitlePresentationTimer is not null)
        {
            subtitlePresentationTimer.Tick -= SubtitlePresentationTimer_Tick;
            subtitlePresentationTimer = null;
        }
        foreach (SubtitleTrackSubscription subscription in subtitleTrackSubscriptions.Values)
            DetachSubtitleTrack(subscription);
        subtitleTrackSubscriptions.Clear();
    }
}
