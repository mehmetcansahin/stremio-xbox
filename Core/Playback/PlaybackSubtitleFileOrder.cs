using System;
using System.Collections.Generic;

namespace Stremio.Playback;

/// <summary>
/// The addon and torrent subtitle files of one playback in the order they
/// were attached, which is the subtitle list's order: the addon order, then
/// each addon's own order. Windows adds a file's tracks to the video once it
/// has decoded the file, so the tracks arrive in any order; the default pick
/// reads the list order from here, as stremio-web picks from its ordered
/// extraSubtitlesTracks. Callers serialize access.
/// </summary>
public sealed class PlaybackSubtitleFileOrder<TFile, TTrack>
    where TFile : class
    where TTrack : class
{
    private readonly List<SubtitleFile> files = [];

    public void Add(TFile file, string id, string? language)
    {
        ArgumentNullException.ThrowIfNull(file);
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        files.Add(new SubtitleFile(file, id, language));
    }

    /// <summary>Windows decoded the file into these tracks.</summary>
    public void Resolve(TFile file, IReadOnlyList<TTrack> tracks)
    {
        ArgumentNullException.ThrowIfNull(tracks);
        if (Find(file) is { } entry)
        {
            entry.Tracks = tracks;
            entry.Failed = false;
        }
    }

    /// <summary>
    /// The file will never have tracks, so it no longer holds back the files
    /// after it. Returns false for a file that is unknown or already decoded.
    /// </summary>
    public bool Fail(TFile file)
    {
        if (Find(file) is not { Tracks: null, Failed: false } entry)
            return false;
        entry.Failed = true;
        return true;
    }

    public void Clear() => files.Clear();

    /// <summary>
    /// The saved-state option of each loaded track, in the loaded order: a
    /// file's track carries the file's id, every other track is the video's
    /// own (EMBEDDED_ and its position among them).
    /// </summary>
    public IReadOnlyList<StremioSubtitleOption> Describe(
        IReadOnlyList<TTrack> tracks,
        IReadOnlyList<string?> languages)
    {
        ArgumentNullException.ThrowIfNull(tracks);
        ArgumentNullException.ThrowIfNull(languages);
        var options = new StremioSubtitleOption[tracks.Count];
        int embedded = 0;
        for (int index = 0; index < tracks.Count; index++)
        {
            options[index] = FindOwner(tracks[index]) is { } file
                ? new StremioSubtitleOption(file.Id, Embedded: false, languages[index])
                : new StremioSubtitleOption(
                    StremioEmbeddedTrackId.Create(embedded++),
                    Embedded: true,
                    languages[index]);
        }
        return options;
    }

    /// <summary>
    /// The same options in list order: the video's own tracks first, as web
    /// lists subtitlesTracks before extraSubtitlesTracks, then each file's
    /// tracks. A file that is still loading, or whose tracks Windows has not
    /// added yet, keeps its place with no loaded track; a failed file has none.
    /// </summary>
    public PlaybackSubtitleOrder Arrange(
        IReadOnlyList<TTrack> tracks,
        IReadOnlyList<string?> languages)
    {
        ArgumentNullException.ThrowIfNull(tracks);
        ArgumentNullException.ThrowIfNull(languages);
        var options = new List<StremioSubtitleOption>(tracks.Count + files.Count);
        var trackIndexes = new List<int>(tracks.Count + files.Count);
        int embedded = 0;
        for (int index = 0; index < tracks.Count; index++)
        {
            if (FindOwner(tracks[index]) is not null)
                continue;
            options.Add(new StremioSubtitleOption(
                StremioEmbeddedTrackId.Create(embedded++),
                Embedded: true,
                languages[index]));
            trackIndexes.Add(index);
        }

        foreach (SubtitleFile file in files)
        {
            if (file.Failed)
                continue;
            if (file.Tracks is null)
            {
                options.Add(new StremioSubtitleOption(file.Id, Embedded: false, file.Language));
                trackIndexes.Add(-1);
                continue;
            }
            foreach (TTrack track in file.Tracks)
            {
                int index = IndexOf(tracks, track);
                options.Add(new StremioSubtitleOption(
                    file.Id,
                    Embedded: false,
                    index >= 0 ? languages[index] : file.Language));
                trackIndexes.Add(index);
            }
        }
        return new PlaybackSubtitleOrder(options, trackIndexes);
    }

    private SubtitleFile? Find(TFile file)
    {
        foreach (SubtitleFile entry in files)
        {
            if (ReferenceEquals(entry.File, file))
                return entry;
        }
        return null;
    }

    private SubtitleFile? FindOwner(TTrack track)
    {
        foreach (SubtitleFile file in files)
        {
            if (file.Tracks is { } tracks && IndexOf(tracks, track) >= 0)
                return file;
        }
        return null;
    }

    private static int IndexOf(IReadOnlyList<TTrack> tracks, TTrack track)
    {
        for (int index = 0; index < tracks.Count; index++)
        {
            if (ReferenceEquals(tracks[index], track))
                return index;
        }
        return -1;
    }

    private sealed class SubtitleFile(TFile file, string id, string? language)
    {
        public TFile File { get; } = file;
        public string Id { get; } = id;
        public string? Language { get; } = language;
        public IReadOnlyList<TTrack>? Tracks { get; set; }
        public bool Failed { get; set; }
    }
}

/// <summary>
/// Subtitle options in list order and, for each, the index of its loaded
/// track, or -1 while its file is still loading.
/// </summary>
public sealed record PlaybackSubtitleOrder(
    IReadOnlyList<StremioSubtitleOption> Options,
    IReadOnlyList<int> TrackIndexes)
{
    /// <summary>
    /// The loaded track to show for a picked option: -1 for none, and also
    /// while the picked file is loading, so a file later in the list is not
    /// shown first.
    /// </summary>
    public int TrackIndex(int option) =>
        option >= 0 && option < TrackIndexes.Count ? TrackIndexes[option] : -1;
}
