using System;
using System.Collections.Generic;
using System.Linq;

namespace Stremio.Playback;

/// <summary>
/// One row of the player subtitle list. A candidate row is an addon or
/// torrent subtitle that may not be loaded yet; a track row is a loaded track
/// that does not belong to a candidate (embedded, HLS or direct HTTP).
/// </summary>
public sealed record PlaybackSubtitleMenuEntry(
    PlaybackSubtitleCandidate? Candidate,
    PlaybackTrackOption? Track,
    bool IsSelected,
    bool IsUnavailable)
{
    public bool IsCandidate => Candidate is not null;

    public int TrackIndex => Track?.Index ?? PlaybackTrackCyclePolicy.Off;
}

/// <summary>
/// The list the subtitle menu shows and LB walks: candidates in catalog
/// order, then loaded tracks. A loaded candidate's tracks are folded into its
/// candidate row, so a subtitle appears once. Track rows with the same name
/// are numbered (PlaybackTrackNaming).
/// </summary>
public static class PlaybackSubtitleMenu
{
    public static IReadOnlyList<PlaybackSubtitleMenuEntry> Build(
        IReadOnlyList<PlaybackSubtitleCandidate> candidates,
        string? selectedCandidateId,
        IReadOnlyList<PlaybackTrackOption> tracks,
        IReadOnlyDictionary<int, string> candidateIdByTrackIndex,
        IReadOnlyCollection<string> unavailableCandidateIds)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        ArgumentNullException.ThrowIfNull(tracks);
        ArgumentNullException.ThrowIfNull(candidateIdByTrackIndex);
        ArgumentNullException.ThrowIfNull(unavailableCandidateIds);

        var candidateIds = new HashSet<string>(
            candidates.Select(candidate => candidate.Id),
            StringComparer.Ordinal);
        var presentedCandidateIds = new HashSet<string>(StringComparer.Ordinal);
        var entries = new List<PlaybackSubtitleMenuEntry>(candidates.Count + tracks.Count);
        foreach (PlaybackTrackOption track in tracks)
        {
            if (track.IsSelected &&
                candidateIdByTrackIndex.TryGetValue(track.Index, out string? owner))
            {
                presentedCandidateIds.Add(owner);
            }
        }

        foreach (PlaybackSubtitleCandidate candidate in candidates)
        {
            entries.Add(new PlaybackSubtitleMenuEntry(
                candidate,
                null,
                string.Equals(selectedCandidateId, candidate.Id, StringComparison.Ordinal) ||
                    presentedCandidateIds.Contains(candidate.Id),
                unavailableCandidateIds.Contains(candidate.Id)));
        }

        var listedTracks = new List<PlaybackTrackOption>(tracks.Count);
        foreach (PlaybackTrackOption track in tracks)
        {
            if (candidateIdByTrackIndex.TryGetValue(track.Index, out string? owner) &&
                candidateIds.Contains(owner))
            {
                continue;
            }

            listedTracks.Add(track);
        }

        // Only listed rows need different names; a loaded candidate's track
        // is never shown, so it must not number an embedded one.
        IReadOnlyList<string> labels = PlaybackTrackNaming.Disambiguate(
            listedTracks.Select(track => track.Label).ToArray());
        for (int index = 0; index < listedTracks.Count; index++)
        {
            PlaybackTrackOption track = listedTracks[index];
            if (!string.Equals(track.Label, labels[index], StringComparison.Ordinal))
                track = track with { Label = labels[index] };
            entries.Add(new PlaybackSubtitleMenuEntry(null, track, track.IsSelected, false));
        }

        return entries;
    }

    public static int SelectedIndex(IReadOnlyList<PlaybackSubtitleMenuEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        for (int index = 0; index < entries.Count; index++)
        {
            if (entries[index].IsSelected)
                return index;
        }

        return PlaybackTrackCyclePolicy.Off;
    }

    public static int IndexOfCandidate(
        IReadOnlyList<PlaybackSubtitleMenuEntry> entries,
        string candidateId)
    {
        ArgumentNullException.ThrowIfNull(entries);
        for (int index = 0; index < entries.Count; index++)
        {
            if (string.Equals(entries[index].Candidate?.Id, candidateId, StringComparison.Ordinal))
                return index;
        }

        return PlaybackTrackCyclePolicy.Off;
    }

    // Where the next LB press starts: the candidate an earlier press is still
    // loading (or that just failed to load), otherwise the selected entry.
    public static int CurrentCycleIndex(
        IReadOnlyList<PlaybackSubtitleMenuEntry> entries,
        string? pendingCandidateId)
    {
        if (pendingCandidateId is not null)
        {
            int pending = IndexOfCandidate(entries, pendingCandidateId);
            if (pending != PlaybackTrackCyclePolicy.Off)
                return pending;
        }

        return SelectedIndex(entries);
    }

    // LB: Off -> first entry -> ... -> last -> Off, the same order as the menu.
    // Entries that failed to load are skipped; the menu still offers them.
    public static int NextCycleIndex(
        IReadOnlyList<PlaybackSubtitleMenuEntry> entries,
        int currentIndex)
    {
        ArgumentNullException.ThrowIfNull(entries);
        int next = PlaybackTrackCyclePolicy.NextSubtitleIndex(currentIndex, entries.Count);
        while (next != PlaybackTrackCyclePolicy.Off && entries[next].IsUnavailable)
            next = PlaybackTrackCyclePolicy.NextSubtitleIndex(next, entries.Count);
        return next;
    }
}
