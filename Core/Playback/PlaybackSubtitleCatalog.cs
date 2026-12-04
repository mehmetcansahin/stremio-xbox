using System;
using System.Collections.Generic;
using System.Linq;

namespace Stremio.Playback;

public readonly record struct PlaybackSubtitleSelectionLease(
    PlaybackAttachmentHandle Handle,
    long Version,
    PlaybackSubtitleCandidate Candidate);

public sealed class PlaybackSubtitleCatalog
{
    private readonly object gate = new();
    private readonly Dictionary<string, PlaybackSubtitleCandidate> candidates =
        new(StringComparer.Ordinal);
    private readonly HashSet<string> unavailableCandidateIds = new(StringComparer.Ordinal);
    private long generation;
    private long selectionVersion;
    private string? selectedCandidateId;

    public PlaybackAttachmentHandle Begin(long playbackGeneration)
    {
        if (playbackGeneration <= 0)
            throw new ArgumentOutOfRangeException(nameof(playbackGeneration));

        lock (gate)
        {
            generation = playbackGeneration;
            selectionVersion = 0;
            selectedCandidateId = null;
            candidates.Clear();
            unavailableCandidateIds.Clear();
            return new PlaybackAttachmentHandle(generation);
        }
    }

    public void Invalidate()
    {
        lock (gate)
        {
            checked
            {
                generation++;
                selectionVersion++;
            }
            selectedCandidateId = null;
            candidates.Clear();
            unavailableCandidateIds.Clear();
        }
    }

    public bool Publish(
        PlaybackAttachmentHandle handle,
        IEnumerable<PlaybackSubtitleCandidate> publishedCandidates)
    {
        ArgumentNullException.ThrowIfNull(publishedCandidates);
        PlaybackSubtitleCandidate[] snapshot = publishedCandidates.ToArray();

        lock (gate)
        {
            if (!IsCurrentCore(handle))
                return false;

            foreach (PlaybackSubtitleCandidate candidate in snapshot)
            {
                if (string.IsNullOrWhiteSpace(candidate.Id))
                    continue;
                candidates[candidate.Id] = candidate;
            }
            return true;
        }
    }

    public IReadOnlyList<PlaybackSubtitleCandidate> Snapshot(
        PlaybackAttachmentHandle handle)
    {
        lock (gate)
        {
            return IsCurrentCore(handle)
                ? candidates.Values.ToArray()
                : [];
        }
    }

    public bool TryBeginSelection(
        PlaybackAttachmentHandle handle,
        string candidateId,
        out PlaybackSubtitleSelectionLease lease)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(candidateId);

        lock (gate)
        {
            if (!IsCurrentCore(handle) ||
                !candidates.TryGetValue(candidateId, out PlaybackSubtitleCandidate? candidate))
            {
                lease = default;
                return false;
            }

            long version = checked(++selectionVersion);
            lease = new PlaybackSubtitleSelectionLease(handle, version, candidate);
            return true;
        }
    }

    public bool IsCurrent(PlaybackSubtitleSelectionLease lease)
    {
        lock (gate)
        {
            return IsCurrentCore(lease.Handle) &&
                lease.Version == selectionVersion &&
                candidates.ContainsKey(lease.Candidate.Id);
        }
    }

    public bool TryComplete(PlaybackSubtitleSelectionLease lease)
    {
        lock (gate)
        {
            if (!IsCurrentCore(lease.Handle) ||
                lease.Version != selectionVersion ||
                !candidates.ContainsKey(lease.Candidate.Id))
            {
                return false;
            }

            selectedCandidateId = lease.Candidate.Id;
            unavailableCandidateIds.Remove(lease.Candidate.Id);
            return true;
        }
    }

    /// <summary>
    /// Records that a candidate could not be loaded for this playback (no
    /// data, attach failure or a source that did not resolve). A selected
    /// candidate is deselected; a later successful selection clears the mark.
    /// </summary>
    public bool MarkUnavailable(PlaybackAttachmentHandle handle, string candidateId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(candidateId);

        lock (gate)
        {
            if (!IsCurrentCore(handle) || !candidates.ContainsKey(candidateId))
                return false;

            unavailableCandidateIds.Add(candidateId);
            if (string.Equals(selectedCandidateId, candidateId, StringComparison.Ordinal))
            {
                checked
                {
                    selectionVersion++;
                }
                selectedCandidateId = null;
            }
            return true;
        }
    }

    public IReadOnlyCollection<string> GetUnavailableCandidateIds(
        PlaybackAttachmentHandle handle)
    {
        lock (gate)
        {
            return IsCurrentCore(handle)
                ? unavailableCandidateIds.ToArray()
                : [];
        }
    }

    public bool ClearSelection(PlaybackAttachmentHandle handle)
    {
        lock (gate)
        {
            if (!IsCurrentCore(handle))
                return false;
            checked
            {
                selectionVersion++;
            }
            selectedCandidateId = null;
            return true;
        }
    }

    public string? GetSelectedCandidateId(PlaybackAttachmentHandle handle)
    {
        lock (gate)
            return IsCurrentCore(handle) ? selectedCandidateId : null;
    }

    private bool IsCurrentCore(PlaybackAttachmentHandle handle) =>
        handle.IsValid && handle.Generation == generation;
}
