using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;

namespace Stremio.Playback;

/// <summary>
/// The cues cached for one application-presented subtitle track. A platform can
/// hand out a new object for a cue it already delivered (an HLS track turned Off
/// and on again re-parses its segment), so a cue with the same start, duration,
/// text runs and placement joins the cached entry instead of being drawn again.
/// Simultaneous cues that differ in any of those still get their own entries.
/// Open-ended cues (in-band CEA-608 captions) have no duration to test, so they
/// follow what the platform lists as active and where it ended them; the last
/// caption on screen is held a little after the platform erases it.
/// </summary>
internal sealed class SubtitleCueCache<TCue> where TCue : class
{
    // A null value is a cue seen and retired (RetireEnded).
    private readonly Dictionary<TCue, Entry?> entriesByCue = new(ReferenceEqualityComparer.Instance);
    private Dictionary<Content, Entry> entriesByContent = new();
    private HashSet<Entry> platformActive = new();

    /// <summary>True when this object was offered before, whether it was added or matched a cached cue.</summary>
    public bool Contains(TCue cue) => entriesByCue.ContainsKey(cue);

    /// <summary>True when this object was cached once and its entry has since been retired.</summary>
    public bool IsRetired(TCue cue) => entriesByCue.TryGetValue(cue, out Entry? entry) && entry is null;

    /// <summary>
    /// Adds a cue. Returns false when the object is already known, the cue has no
    /// text, or an equal cue is cached; the object then refers to that entry. A
    /// retired cue is added anew.
    /// </summary>
    public bool TryAdd(TCue cue, SubtitleCuePresentation presentation, TimeSpan duration)
    {
        ArgumentNullException.ThrowIfNull(cue);
        ArgumentNullException.ThrowIfNull(presentation);
        if (presentation.Runs.IsDefaultOrEmpty ||
            entriesByCue.TryGetValue(cue, out Entry? known) && known is not null)
        {
            return false;
        }

        var content = new Content(presentation.StartTime, duration, presentation.IsTop, presentation.Runs);
        if (entriesByContent.TryGetValue(content, out Entry? cached))
        {
            entriesByCue[cue] = cached;
            return false;
        }

        var entry = new Entry(cue, presentation, duration);
        if (entry.IsOpenEnded)
        {
            foreach (Entry earlier in entriesByContent.Values)
                EndIfReplaced(earlier, presentation.StartTime);
        }
        entriesByCue[cue] = entry;
        entriesByContent.Add(content, entry);
        return true;
    }

    /// <summary>
    /// Takes the cues the platform lists as active now. Open-ended cues are shown
    /// from this list; cues with a duration do not depend on it.
    /// </summary>
    public void SetPlatformActive(IEnumerable<TCue> activeCues)
    {
        ArgumentNullException.ThrowIfNull(activeCues);
        var active = new HashSet<Entry>();
        foreach (TCue cue in activeCues)
        {
            if (entriesByCue.TryGetValue(cue, out Entry? entry) && entry is { IsOpenEnded: true })
                active.Add(entry);
        }
        if (active.Count > 1)
        {
            foreach (Entry entry in active)
                entry.SharedScreen = true;
        }
        platformActive = active;
    }

    /// <summary>
    /// Records the position where the platform ended an open-ended cue. The caller
    /// passes only exits that a seek or a track change did not cause. When nothing
    /// else is on screen, the caption is held until the next one starts, at most
    /// <see cref="SubtitleCueTimingPolicy.CaptionHold"/>.
    /// </summary>
    public void RecordPlatformEnd(TCue cue, TimeSpan position)
    {
        ArgumentNullException.ThrowIfNull(cue);
        if (!entriesByCue.TryGetValue(cue, out Entry? entry) || entry is not { IsOpenEnded: true } ||
            position < entry.Presentation.StartTime)
        {
            return;
        }

        entry.End = position;
        entry.HoldEnd = platformActive.Any(other => !ReferenceEquals(other, entry))
            ? null
            : SubtitleCueTimingPolicy.HoldEnd(position);
        foreach (Entry next in entriesByContent.Values)
        {
            if (next.IsOpenEnded)
                EndIfReplaced(entry, next.Presentation.StartTime);
        }
    }

    /// <summary>Drops every held caption: a seek, a track change or the end of playback clears the screen.</summary>
    public void ReleaseHeldCaptions()
    {
        foreach (Entry entry in entriesByContent.Values)
            entry.HoldEnd = null;
    }

    /// <summary>
    /// Drops open-ended cues the platform ended that can no longer show at this
    /// position or later. Their objects stay known, so they are not read again;
    /// one the platform lists as active again is added anew.
    /// </summary>
    public void RetireEnded(TimeSpan position, TimeSpan delay)
    {
        TimeSpan horizon = position - delay - SubtitleCueTimingPolicy.EndedCaptionRetention;
        HashSet<Entry>? retired = null;
        foreach (Entry entry in entriesByContent.Values)
        {
            // A cue with a duration is never retired: a subtitle file is not
            // delivered again after a seek back.
            if (entry.IsOpenEnded && entry.End is { } end && !platformActive.Contains(entry) &&
                (entry.HoldEnd ?? end) <= horizon)
            {
                (retired ??= new()).Add(entry);
            }
        }
        if (retired is null)
            return;

        foreach (Entry entry in retired)
            entriesByContent.Remove(entry.Content);
        foreach (KeyValuePair<TCue, Entry?> pair in entriesByCue.ToArray())
        {
            if (pair.Value is { } entry && retired.Contains(entry))
                entriesByCue[pair.Key] = null;
        }
    }

    /// <summary>
    /// Re-reads each cue's placement, for example once video dimensions resolve
    /// pixel regions. Cues that become equal are merged into one entry.
    /// </summary>
    public void UpdatePlacement(Func<TCue, bool> isTop)
    {
        ArgumentNullException.ThrowIfNull(isTop);
        // Every placement is read before anything changes, so a failed native
        // read leaves the cache as it was for the next attempt.
        Entry[] entries = entriesByContent.Values.ToArray();
        bool[] placements = Array.ConvertAll(entries, entry => isTop(entry.Cue));

        var rebuilt = new Dictionary<Content, Entry>(entries.Length);
        Dictionary<Entry, Entry>? merged = null;
        for (int index = 0; index < entries.Length; index++)
        {
            Entry entry = entries[index];
            if (entry.Presentation.IsTop != placements[index])
                entry.Presentation = entry.Presentation with { IsTop = placements[index] };
            if (rebuilt.TryGetValue(entry.Content, out Entry? kept))
            {
                (merged ??= new())[entry] = kept;
                kept.End ??= entry.End;
                kept.HoldEnd ??= entry.HoldEnd;
                kept.SharedScreen |= entry.SharedScreen;
            }
            else
                rebuilt.Add(entry.Content, entry);
        }
        entriesByContent = rebuilt;

        if (merged is null)
            return;
        foreach (var pair in entriesByCue.ToArray())
        {
            if (pair.Value is { } entry && merged.TryGetValue(entry, out Entry? kept))
                entriesByCue[pair.Key] = kept;
        }
        var active = new HashSet<Entry>();
        foreach (Entry entry in platformActive)
            active.Add(merged.TryGetValue(entry, out Entry? kept) ? kept : entry);
        platformActive = active;
    }

    /// <summary>The cues active at the playback position, in start order.</summary>
    public ImmutableArray<SubtitleCuePresentation> GetActive(TimeSpan position, TimeSpan delay)
    {
        // Without a delay the platform's list is the screen: a held caption gives
        // way as soon as it lists another one, even a few milliseconds early.
        bool holdsVisible = delay != TimeSpan.Zero || platformActive.Count == 0;
        return entriesByContent.Values
            .Where(entry => entry.IsOpenEnded
                ? SubtitleCueTimingPolicy.IsOpenEndedActive(
                        entry.Presentation.StartTime, entry.End, platformActive.Contains(entry), position, delay) ||
                    (holdsVisible && entry.End is { } end && entry.HoldEnd is { } holdEnd &&
                        SubtitleCueTimingPolicy.IsHeld(end, holdEnd, position, delay))
                : SubtitleCueTimingPolicy.IsActive(
                    entry.Presentation.StartTime, entry.Duration, position, delay))
            .OrderBy(entry => entry.Presentation.StartTime)
            .ThenBy(entry => entry.Presentation.Id, StringComparer.Ordinal)
            .Select(entry => entry.Presentation)
            .ToImmutableArray();
    }

    // The platform reports a replaced caption's exit a few milliseconds after the
    // start of the caption that replaces it (every roll-up row and paint-on
    // character is a new cue). An ended cue that never shared the screen ends
    // where the next one starts, so a delayed window does not show both. A held
    // caption gives way to the next one that starts after it ended.
    private static void EndIfReplaced(Entry entry, TimeSpan nextStart)
    {
        if (entry.Presentation.StartTime >= nextStart || entry.End is not { } end)
            return;
        if (!entry.SharedScreen && nextStart < end)
            entry.End = end = nextStart;
        if (entry.HoldEnd is { } holdEnd && nextStart >= end && nextStart < holdEnd)
            entry.HoldEnd = nextStart;
    }

    private sealed class Entry(TCue cue, SubtitleCuePresentation presentation, TimeSpan duration)
    {
        public TCue Cue { get; } = cue;
        public SubtitleCuePresentation Presentation { get; set; } = presentation;
        public TimeSpan Duration { get; } = duration;
        public bool IsOpenEnded { get; } = SubtitleCueTimingPolicy.IsOpenEnded(duration);
        /// <summary>Where the platform ended an open-ended cue; null until it does.</summary>
        public TimeSpan? End { get; set; }
        /// <summary>Where the hold after the end runs out; null when the caption is not held.</summary>
        public TimeSpan? HoldEnd { get; set; }
        /// <summary>True once the platform listed this open-ended cue together with another.</summary>
        public bool SharedScreen { get; set; }
        public Content Content => new(Presentation.StartTime, Duration, Presentation.IsTop, Presentation.Runs);
    }

    // The presentation Id is per object, so it is not part of a cue's content.
    private readonly record struct Content(
        TimeSpan Start,
        TimeSpan Duration,
        bool IsTop,
        ImmutableArray<SubtitleTextRun> Runs)
    {
        public bool Equals(Content other) =>
            Start == other.Start && Duration == other.Duration && IsTop == other.IsTop &&
            Runs.AsSpan().SequenceEqual(other.Runs.AsSpan());

        public override int GetHashCode()
        {
            var hash = new HashCode();
            hash.Add(Start);
            hash.Add(Duration);
            hash.Add(IsTop);
            foreach (SubtitleTextRun run in Runs)
                hash.Add(run);
            return hash.ToHashCode();
        }
    }
}
