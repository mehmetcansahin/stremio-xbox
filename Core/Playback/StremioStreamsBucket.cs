using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Stremio.Addons;

namespace Stremio.Playback;

/// <summary>
/// The stream last played for one video of a title, as stremio-core's
/// StreamsItem holds it: the stream, the addon that served it, when, and the
/// player state the user chose for it.
/// </summary>
public sealed record StremioStreamsItem(
    AddonStream Stream,
    string Type,
    string MetaId,
    string VideoId,
    Uri StreamTransportUrl,
    DateTimeOffset ModifiedAt)
{
    public StremioStreamItemState? State { get; init; }

    /// <summary>
    /// The part of this item's state a newly loaded stream starts with, as
    /// core's StreamsItem::adjusted_state: all of it for the same source; for
    /// the same binge group (the next episode of a release) everything but
    /// the delays and an addon or file subtitle; otherwise only the playback
    /// speed and player type, which this player does not keep.
    /// </summary>
    public StremioStreamItemState? AdjustedState(AddonStream newStream)
    {
        ArgumentNullException.ThrowIfNull(newStream);
        if (State is not { } state)
            return null;
        if (StremioStreamMatch.IsSourceMatch(Stream, newStream))
            return state.IsEmpty ? null : state;
        if (!StremioStreamMatch.IsBingeMatch(Stream, newStream))
            return null;
        StremioStreamItemState adjusted = state with
        {
            SubtitleTrack = state.SubtitleTrack is { Embedded: true } track ? track : null,
            SubtitleDelay = null,
        };
        return adjusted.IsEmpty ? null : adjusted;
    }

    /// <summary>
    /// The stream as a source to play: from the installed addon at its
    /// transport URL, else from that URL alone, which plays the same but
    /// names no addon for the next episode's stream.
    /// </summary>
    public AddonStreamResult ToStreamResult(IEnumerable<AddonDescriptor> installedAddons)
    {
        ArgumentNullException.ThrowIfNull(installedAddons);
        AddonDescriptor addon = installedAddons.FirstOrDefault(candidate =>
            string.Equals(
                candidate.StreamProviderKey,
                StreamTransportUrl.AbsoluteUri,
                StringComparison.Ordinal)) ??
            new AddonDescriptor(
                new AddonManifest(
                    Id: string.Empty,
                    Version: string.Empty,
                    Name: string.Empty,
                    Description: string.Empty,
                    LogoUri: null,
                    Types: [],
                    IdPrefixes: [],
                    Resources: [],
                    Catalogs: []),
                StreamTransportUrl,
                IsOfficial: false);
        return new AddonStreamResult(addon, Stream);
    }
}

/// <summary>
/// Local equivalent of stremio-core's StreamsBucket: the last played stream
/// per title and video, kept on this device only. Core records the stream
/// each time the player loads one from an addon, keys it by the title's meta
/// id and the video id the streams were requested for, and keeps every key:
/// the bucket has no size limit. It empties on sign-in and sign-out and drops
/// an addon's streams when that addon is uninstalled. Each stream also keeps
/// the player state chosen while it played.
/// </summary>
public sealed class StremioStreamsBucket
{
    private const char FieldSeparator = ',';
    // A line without player state keeps the first format's six fields; a
    // seventh holds the state.
    private const int FieldCount = 6;
    private const int StateFieldCount = 7;
    // core's last_stream_item looks this many videos back.
    private const int SearchedVideoCount = 30;
    private readonly Dictionary<(string MetaId, string VideoId), StremioStreamsItem> items = [];

    public int Count => items.Count;

    /// <summary>
    /// Saves <paramref name="item"/> as the last stream for its title and
    /// video, replacing the one before.
    /// </summary>
    public void Record(StremioStreamsItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        items[(item.MetaId, item.VideoId)] = item;
    }

    /// <summary>
    /// The last stream for exactly this title and video, as core's Library
    /// and Continue Watching deep links read it with the item's
    /// state.video_id; null without a video id or a recorded stream.
    /// </summary>
    public StremioStreamsItem? Find(string metaId, string? videoId)
    {
        if (string.IsNullOrEmpty(metaId) || string.IsNullOrEmpty(videoId))
            return null;
        return items.GetValueOrDefault((metaId, videoId));
    }

    /// <summary>
    /// Records <paramref name="stream"/> as loaded by the player, as core's
    /// update_streams on StreamLoaded: the new item starts with the adjusted
    /// state of the last stream played for this video or, in a title with
    /// videos, for up to 30 videos before it. Without the title's videos (its
    /// meta did not load) only this video's own item counts.
    /// </summary>
    public StremioStreamsItem RecordLoaded(
        AddonStream stream,
        string type,
        string metaId,
        string videoId,
        Uri streamTransportUrl,
        IReadOnlyList<AddonVideo>? metaVideos,
        DateTimeOffset loadedAt)
    {
        ArgumentNullException.ThrowIfNull(stream);
        var item = new StremioStreamsItem(
            stream,
            type,
            metaId,
            videoId,
            streamTransportUrl,
            loadedAt)
        {
            State = LastStreamItem(metaId, videoId, metaVideos)?.AdjustedState(stream),
        };
        Record(item);
        return item;
    }

    /// <summary>
    /// core's StreamsBucket::last_stream_item: the item of this video, else
    /// of the nearest earlier video in core's video order. A video the title
    /// does not list has none.
    /// </summary>
    public StremioStreamsItem? LastStreamItem(
        string metaId,
        string videoId,
        IReadOnlyList<AddonVideo>? metaVideos)
    {
        if (metaVideos is null || metaVideos.Count == 0)
            return Find(metaId, videoId);
        IReadOnlyList<AddonVideo> videos = StremioMetaVideoOrder.Sort(metaVideos);
        int position = -1;
        for (int index = 0; index < videos.Count && position < 0; index++)
        {
            if (string.Equals(videos[index].Id, videoId, StringComparison.Ordinal))
                position = index;
        }
        for (int index = position; index >= 0 && index >= position - SearchedVideoCount; index--)
        {
            if (Find(metaId, videos[index].Id) is StremioStreamsItem item)
                return item;
        }
        return null;
    }

    /// <summary>
    /// Saves the player state of the stream recorded for this title and
    /// video, as core's StreamStateChanged; false when no stream is recorded
    /// for it (a link played outside an addon has none).
    /// </summary>
    public bool UpdateState(string metaId, string videoId, StremioStreamItemState? state)
    {
        if (Find(metaId, videoId) is not StremioStreamsItem item)
            return false;
        items[(metaId, videoId)] = item with { State = state is { IsEmpty: false } ? state : null };
        return true;
    }

    /// <summary>
    /// Drops the streams served by the addon at <paramref name="transportUrl"/>;
    /// true when any was dropped.
    /// </summary>
    public bool RemoveAddonStreams(Uri transportUrl)
    {
        ArgumentNullException.ThrowIfNull(transportUrl);
        (string, string)[] keys = items
            .Where(item => string.Equals(
                item.Value.StreamTransportUrl.AbsoluteUri,
                transportUrl.AbsoluteUri,
                StringComparison.Ordinal))
            .Select(item => item.Key)
            .ToArray();
        foreach ((string, string) key in keys)
            items.Remove(key);
        return keys.Length > 0;
    }

    public void Clear() => items.Clear();

    /// <summary>
    /// One line per stream, newest first: URI-escaped meta id, video id,
    /// type, stream transport URL, Unix milliseconds and the stream's JSON,
    /// then the player state's JSON when there is one.
    /// </summary>
    public string Serialize() => string.Join(
        "\n",
        items.Values
            .OrderByDescending(item => item.ModifiedAt)
            .ThenBy(item => item.MetaId, StringComparer.Ordinal)
            .ThenBy(item => item.VideoId, StringComparer.Ordinal)
            .Select(item => string.Join(FieldSeparator, new[]
            {
                Uri.EscapeDataString(item.MetaId),
                Uri.EscapeDataString(item.VideoId),
                Uri.EscapeDataString(item.Type),
                Uri.EscapeDataString(item.StreamTransportUrl.AbsoluteUri),
                item.ModifiedAt.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture),
                Uri.EscapeDataString(AddonStreamJson.Serialize(item.Stream)),
            }.Concat(item.State is { IsEmpty: false } state
                ? [Uri.EscapeDataString(state.Serialize())]
                : Array.Empty<string>()))));

    /// <summary>
    /// The bucket <see cref="Serialize"/> wrote, lines of the first format
    /// (no player state) included. A line that does not parse is skipped and
    /// a state that does not parse is dropped; of two lines for one key, the
    /// first (newer) one is kept.
    /// </summary>
    public static StremioStreamsBucket Parse(string? serialized)
    {
        var bucket = new StremioStreamsBucket();
        if (string.IsNullOrWhiteSpace(serialized))
            return bucket;
        foreach (string line in serialized.Split(
            '\n',
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (ParseLine(line) is StremioStreamsItem item &&
                bucket.Find(item.MetaId, item.VideoId) is null)
            {
                bucket.Record(item);
            }
        }
        return bucket;
    }

    private static StremioStreamsItem? ParseLine(string line)
    {
        string[] fields = line.Split(FieldSeparator);
        if (fields.Length is not (FieldCount or StateFieldCount))
            return null;
        try
        {
            string metaId = Uri.UnescapeDataString(fields[0]);
            string videoId = Uri.UnescapeDataString(fields[1]);
            if (metaId.Length == 0 ||
                videoId.Length == 0 ||
                !Uri.TryCreate(
                    Uri.UnescapeDataString(fields[3]),
                    UriKind.Absolute,
                    out Uri? transportUrl) ||
                !long.TryParse(
                    fields[4],
                    NumberStyles.Integer,
                    CultureInfo.InvariantCulture,
                    out long unixMilliseconds) ||
                AddonProtocolParser.ParseStream(Uri.UnescapeDataString(fields[5])) is not AddonStream stream)
            {
                return null;
            }
            return new StremioStreamsItem(
                stream,
                Uri.UnescapeDataString(fields[2]),
                metaId,
                videoId,
                transportUrl,
                DateTimeOffset.FromUnixTimeMilliseconds(unixMilliseconds))
            {
                State = fields.Length == StateFieldCount &&
                    StremioStreamItemState.Parse(Uri.UnescapeDataString(fields[6])) is { IsEmpty: false } state
                        ? state
                        : null,
            };
        }
        catch (Exception exception) when (
            exception is FormatException or UriFormatException or ArgumentOutOfRangeException)
        {
            return null;
        }
    }
}
