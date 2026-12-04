using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Stremio.Playback;

namespace Stremio;

public sealed partial class MainPage
{
    // The candidate the latest LB press is still loading. Every press, menu
    // choice or failure skip bumps the sequence, so the last action wins.
    private (PlaybackAttachmentHandle Handle, string CandidateId)? subtitleCycleTarget;
    private long subtitleCycleSequence;

    // LB walks the subtitle menu: Off -> each entry in menu order -> Off.
    // Candidates that are not loaded yet (torrent files, addon subtitles)
    // load on demand; a list of loaded tracks only keeps the PR #17 cycle.
    private void CycleSubtitles()
    {
        PlaybackAttachmentHandle handle = playbackAttachmentHandle;
        string? pendingCandidateId =
            subtitleCycleTarget is { } target && target.Handle == handle
                ? target.CandidateId
                : null;
        CycleSubtitlesAfter(handle, pendingCandidateId);
    }

    private void CycleSubtitlesAfter(
        PlaybackAttachmentHandle handle,
        string? fromCandidateId)
    {
        long sequence = ++subtitleCycleSequence;
        subtitleCycleTarget = null;
        IReadOnlyList<PlaybackSubtitleMenuEntry> entries =
            playbackService.GetSubtitleMenu(handle);
        if (!entries.Any(entry => entry.IsCandidate))
        {
            playbackService.TryCycleSubtitleTrack();
            return;
        }

        int next = PlaybackSubtitleMenu.NextCycleIndex(
            entries,
            PlaybackSubtitleMenu.CurrentCycleIndex(entries, fromCandidateId));
        if (next == PlaybackTrackCyclePolicy.Off)
        {
            SelectSubtitleTrackFromList(handle, null);
            return;
        }

        PlaybackSubtitleMenuEntry entry = entries[next];
        if (entry.Candidate is not { } candidate)
        {
            SelectSubtitleTrackFromList(handle, entry.TrackIndex);
            return;
        }

        subtitleCycleTarget = (handle, candidate.Id);
        _ = SelectCycledSubtitleCandidateAsync(handle, candidate.Id, sequence);
    }

    private async Task SelectCycledSubtitleCandidateAsync(
        PlaybackAttachmentHandle handle,
        string candidateId,
        long sequence)
    {
        PlaybackSubtitleSelectionResult result;
        try
        {
            result = await playbackService.SelectSubtitleCandidateAsync(
                handle,
                candidateId);
        }
        catch (OperationCanceledException)
        {
            result = PlaybackSubtitleSelectionResult.Stale;
        }
        catch (Exception exception)
        {
            await AppendRuntimeDiagnosticAsync(
                "LB subtitle selection failed",
                exception);
            result = PlaybackSubtitleSelectionResult.Unavailable;
        }

        // A later press, a menu choice or another video owns the state now.
        if (sequence != subtitleCycleSequence || handle != playbackAttachmentHandle)
            return;

        subtitleCycleTarget = null;
        if (result is PlaybackSubtitleSelectionResult.Unavailable or
            PlaybackSubtitleSelectionResult.NotFound)
        {
            // Skip the file that could not be loaded, as if LB was pressed again.
            CycleSubtitlesAfter(handle, candidateId);
            ShowPlayerTrackStatus(subtitles: true);
            return;
        }

        RefreshPlayerTrackStatus();
    }

    // Menu choices replace any LB load that is still pending.
    private void CancelSubtitleCycle()
    {
        subtitleCycleSequence++;
        subtitleCycleTarget = null;
    }

    private void SelectSubtitleTrackFromList(
        PlaybackAttachmentHandle handle,
        int? trackIndex)
    {
        if (!playbackService.TrySelectSubtitleTrack(handle, trackIndex))
            playbackService.TrySelectSubtitleTrack(trackIndex);
    }

    private PlaybackSubtitleMenuEntry? PendingSubtitleCycleEntry(
        IReadOnlyList<PlaybackSubtitleMenuEntry> entries)
    {
        if (subtitleCycleTarget is not { } target || target.Handle != playbackAttachmentHandle)
            return null;
        int index = PlaybackSubtitleMenu.IndexOfCandidate(entries, target.CandidateId);
        return index == PlaybackTrackCyclePolicy.Off ? null : entries[index];
    }

    private static string FormatSubtitleMenuEntryLabel(PlaybackSubtitleMenuEntry entry) =>
        entry.Candidate is { } candidate
            ? FormatSubtitleCandidateLabel(candidate)
            : entry.Track!.Label;
}
