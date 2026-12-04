using System;
using System.Collections.Generic;
using System.Linq;
using Windows.Media.Core;
using Windows.Media.Playback;

namespace Stremio.Playback;

public sealed partial class PlaybackService
{
    // The addon and torrent subtitle files in list order with their
    // saved-state ids; every other track is the video's own (embedded) one.
    private readonly PlaybackSubtitleFileOrder<TimedTextSource, TimedMetadataTrack> subtitleFiles = new();
    private StremioStreamItemState? streamState;

    /// <summary>
    /// The player state of this playback, as core's player.streamState: the
    /// saved state it started with, then every track or delay the user
    /// chose. Automatic choices are not part of it.
    /// </summary>
    public StremioStreamItemState? StreamState => streamState;

    /// <summary>
    /// Raised on the UI thread after the user changed <see cref="StreamState"/>.
    /// </summary>
    public event EventHandler? StreamStateChanged;

    // Called by each play method after the previous playback was stopped.
    private void BeginStreamState(StremioStreamItemState? state)
    {
        streamState = state;
        subtitleDelay = state?.RestoredSubtitleDelay ?? TimeSpan.Zero;
    }

    /// <summary>
    /// The torrent or addon subtitle to load without user action, or null.
    /// Without a saved track this is the PR #22 language rule over the
    /// candidates; with one, the playing video's own tracks compete too, and
    /// a saved track that is already one of them loads nothing.
    /// </summary>
    public string? SelectAutomaticSubtitleCandidate(
        IReadOnlyList<PlaybackSubtitleCandidate> candidates,
        string? defaultLanguage,
        string? secondaryLanguage)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        StremioSubtitleTrackState? saved = streamState?.SubtitleTrack;
        IReadOnlyList<StremioSubtitleOption> loaded =
            saved is not null && mediaPlaybackItem is { } item
                ? GetSubtitleStateOptions(item)
                : [];
        StremioSubtitleOption[] options = loaded
            .Concat(candidates.Select(candidate =>
                new StremioSubtitleOption(candidate.Id, Embedded: false, candidate.Language)))
            .ToArray();
        int index = StremioStreamStatePolicy.SelectSubtitle(
            options,
            saved,
            defaultLanguage,
            secondaryLanguage);
        return index >= loaded.Count ? candidates[index - loaded.Count].Id : null;
    }

    private IReadOnlyList<StremioSubtitleOption> GetSubtitleStateOptions(MediaPlaybackItem item)
    {
        IReadOnlyList<TimedMetadataTrack> tracks = PlaybackCollectionSnapshot.Capture(
            () => item.TimedMetadataTracks.Count,
            index => item.TimedMetadataTracks[index]);
        string?[] languages = tracks.Select(track => track.Language).ToArray();
        lock (subtitleLabelGate)
            return subtitleFiles.Describe(tracks, languages);
    }

    // The same options in the subtitle list's order, not the order Windows
    // decoded the files in, for the subtitle shown without user action.
    private PlaybackSubtitleOrder GetOrderedSubtitleOptions(MediaPlaybackItem item)
    {
        IReadOnlyList<TimedMetadataTrack> tracks = PlaybackCollectionSnapshot.Capture(
            () => item.TimedMetadataTracks.Count,
            index => item.TimedMetadataTracks[index]);
        string?[] languages = tracks.Select(track => track.Language).ToArray();
        lock (subtitleLabelGate)
            return subtitleFiles.Arrange(tracks, languages);
    }

    // index is the presented track, -1 for Off.
    private void RememberSubtitleTrack(MediaPlaybackItem item, int index)
    {
        if (index < 0)
        {
            RememberSubtitleTrack(track: null);
            return;
        }
        IReadOnlyList<StremioSubtitleOption> options = GetSubtitleStateOptions(item);
        if (index >= options.Count)
            return;
        RememberSubtitleTrack(new StremioSubtitleTrackState(
            options[index].Id,
            options[index].Embedded,
            options[index].Language?.Trim() ?? string.Empty));
    }

    // Saved under the candidate's id while it is still loading.
    private void RememberSubtitleCandidate(PlaybackSubtitleCandidate candidate) =>
        RememberSubtitleTrack(new StremioSubtitleTrackState(
            candidate.Id,
            Embedded: false,
            candidate.Language));

    // Null after Off, as web saves subtitleTrack: null.
    private void RememberSubtitleTrack(StremioSubtitleTrackState? track) =>
        RememberStreamState((streamState ?? StremioStreamItemState.Empty) with
        {
            SubtitleTrack = track,
        });

    private void RememberAudioTrack(MediaPlaybackItem item, int index) =>
        RememberStreamState((streamState ?? StremioStreamItemState.Empty) with
        {
            AudioTrack = new StremioAudioTrackState(
                StremioEmbeddedTrackId.Create(index),
                item.AudioTracks[index].Language?.Trim() ?? string.Empty),
        });

    private void RememberSubtitleDelay() =>
        RememberStreamState((streamState ?? StremioStreamItemState.Empty) with
        {
            SubtitleDelay = (long)subtitleDelay.TotalMilliseconds,
        });

    private void RememberStreamState(StremioStreamItemState state)
    {
        streamState = state;
        StreamStateChanged?.Invoke(this, EventArgs.Empty);
    }
}
