using System;
using System.Globalization;
using Stremio.Account;
using Stremio.Addons;

namespace Stremio.Library;

/// <summary>
/// One Library or Continue Watching card as stored in LocalState. Older
/// formats lack the later fields; they restore with the card defaults,
/// except <see cref="FlaggedWatched"/>, which they take from their state
/// (<see cref="StremioWatchedState.CountedBeforeTheFlag"/>), and
/// <see cref="TimeWatched"/>, which they take from the resume position as
/// the builds that wrote them pushed it.
/// </summary>
public sealed record StremioLocalMediaRecord(
    AddonMetaPreview Metadata,
    double Progress,
    string ResumeVideoId,
    TimeSpan ResumePosition,
    TimeSpan ResumeDuration,
    TimeSpan OverallTimeWatched,
    int TimesWatched,
    bool NoNotifications,
    string WatchedField,
    string BehaviorHintsJson,
    DateTimeOffset CreatedAt,
    DateTimeOffset ModifiedAt,
    DateTimeOffset? LastWatched,
    bool FlaggedWatched = false,
    TimeSpan TimeWatched = default);

/// <summary>
/// Line codec for the local Library, Continue Watching and tombstone files:
/// one record per line, URI-escaped fields separated by commas. Media lines
/// have 11, 12, 14, 22, 23, 24 or 25 fields as the format grew, tombstone
/// lines 7, 17 or 18; all are still read. Builds up to 546 read media lines
/// of at most 23 fields and skip a 24-field line; builds up to 574 read at
/// most 24 and skip a 25-field line.
/// </summary>
public static class StremioLocalLibraryCodec
{
    private const char GenreSeparator = '\u001f';

    public static string SerializeMedia(StremioLocalMediaRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        AddonMetaPreview item = record.Metadata;
        return string.Join(",", new[]
        {
            Encode(item.Type),
            Encode(item.Id),
            Encode(item.Name),
            Encode(item.PosterUri?.AbsoluteUri ?? ""),
            Encode(item.BackgroundUri?.AbsoluteUri ?? ""),
            Encode(item.LogoUri?.AbsoluteUri ?? ""),
            Encode(item.Description),
            Encode(item.ReleaseInfo),
            Encode(item.Runtime),
            Encode(item.Rating?.ToString(CultureInfo.InvariantCulture) ?? ""),
            Encode(string.Join(GenreSeparator, item.Genres)),
            Encode(record.Progress.ToString(CultureInfo.InvariantCulture)),
            Encode(record.ResumeVideoId),
            Encode(record.ResumePosition.Ticks.ToString(CultureInfo.InvariantCulture)),
            Encode(record.ResumeDuration.Ticks.ToString(CultureInfo.InvariantCulture)),
            Encode(record.OverallTimeWatched.Ticks.ToString(CultureInfo.InvariantCulture)),
            Encode(record.TimesWatched.ToString(CultureInfo.InvariantCulture)),
            Encode(record.NoNotifications ? "1" : "0"),
            Encode(record.WatchedField),
            Encode(record.BehaviorHintsJson),
            Encode(record.CreatedAt.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture)),
            Encode(record.ModifiedAt.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture)),
            Encode(record.LastWatched?.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture) ?? ""),
            Encode(record.FlaggedWatched ? "1" : "0"),
            Encode(record.TimeWatched.Ticks.ToString(CultureInfo.InvariantCulture)),
        });
    }

    /// <summary>
    /// Parses one media line, or returns null for an unknown field count.
    /// <paramref name="now"/> is the creation time of a record that predates
    /// stored timestamps, matching a newly created card.
    /// </summary>
    public static StremioLocalMediaRecord? ParseMedia(string line, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(line);
        string[] fields = line.Split(',');
        if (fields.Length is not (11 or 12 or 14 or 22 or 23 or 24 or 25))
            return null;

        var record = new StremioLocalMediaRecord(
            new AddonMetaPreview(
                Decode(fields[1]),
                Decode(fields[0]),
                Decode(fields[2]),
                ParseOptionalUri(Decode(fields[3])),
                ParseOptionalUri(Decode(fields[4])),
                ParseOptionalUri(Decode(fields[5])),
                Decode(fields[6]),
                Decode(fields[7]),
                Decode(fields[8]),
                double.TryParse(
                    Decode(fields[9]),
                    NumberStyles.Float,
                    CultureInfo.InvariantCulture,
                    out double rating) ? rating : null,
                Decode(fields[10]).Split(GenreSeparator, StringSplitOptions.RemoveEmptyEntries)),
            // Older lines restore with StremioMediaCard's defaults; keep these
            // in step with its property initializers.
            Progress: 0,
            ResumeVideoId: "",
            ResumePosition: TimeSpan.Zero,
            ResumeDuration: TimeSpan.Zero,
            OverallTimeWatched: TimeSpan.Zero,
            TimesWatched: 0,
            NoNotifications: false,
            WatchedField: "",
            BehaviorHintsJson: "{}",
            CreatedAt: now,
            ModifiedAt: now,
            LastWatched: null);

        if (fields.Length >= 12 && double.TryParse(
                Decode(fields[11]),
                NumberStyles.Float,
                CultureInfo.InvariantCulture,
                out double progress))
        {
            record = record with { Progress = progress };
        }
        if (fields.Length >= 14)
        {
            record = record with
            {
                ResumeVideoId = Decode(fields[12]),
                ResumePosition = ParseTimeSpanTicks(fields[13]),
            };
        }
        if (fields.Length >= 22)
        {
            DateTimeOffset createdAt = ParseUnixMilliseconds(fields[20], now);
            DateTimeOffset modifiedAt = ParseUnixMilliseconds(fields[21], createdAt);
            record = record with
            {
                ResumeDuration = ParseTimeSpanTicks(fields[14]),
                OverallTimeWatched = ParseTimeSpanTicks(fields[15]),
                TimesWatched = int.TryParse(
                    Decode(fields[16]),
                    NumberStyles.None,
                    CultureInfo.InvariantCulture,
                    out int timesWatched) ? Math.Max(0, timesWatched) : 0,
                NoNotifications = string.Equals(Decode(fields[17]), "1", StringComparison.Ordinal),
                WatchedField = Decode(fields[18]),
                BehaviorHintsJson = Decode(fields[19]),
                CreatedAt = createdAt,
                ModifiedAt = modifiedAt,
                // The 22-field format predates LastWatched and used ModifiedAt.
                LastWatched = fields.Length >= 23
                    ? ParseOptionalUnixMilliseconds(fields[22])
                    : modifiedAt,
            };
        }
        // Lines saved before the 24th field keep no flag; their state tells
        // whether their video's watch was counted already. Lines saved before
        // the 25th field pushed the resume position as the watch time.
        return record with
        {
            FlaggedWatched = fields.Length >= 24
                ? string.Equals(Decode(fields[23]), "1", StringComparison.Ordinal)
                : StremioWatchedState.CountedBeforeTheFlag(
                    record.Metadata.Type,
                    record.Progress,
                    record.TimesWatched),
            TimeWatched = fields.Length == 25
                ? ParseTimeSpanTicks(fields[24])
                : record.ResumePosition,
        };
    }

    /// <summary>
    /// Writes one removed-item line with its watch state, as the official
    /// storage keeps the whole removed LibraryItem: a later add or details
    /// change takes that state back after a restart.
    /// A temporary record (played or marked, never added) adds an 18th
    /// field. Builds that read only 7 or 17 fields skip its line, so none
    /// of them takes the record for a title removed from the Library.
    /// </summary>
    public static string SerializeTombstone(StremioLibraryItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        StremioLibraryItemState state = item.State;
        string line = string.Join(",", new[]
        {
            Encode(item.Type),
            Encode(item.Id),
            Encode(item.Name),
            Encode(item.PosterUri?.AbsoluteUri ?? ""),
            Encode((item.CreatedAt ?? item.ModifiedAt).ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture)),
            Encode(item.ModifiedAt.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture)),
            Encode(item.BehaviorHintsJson),
            Encode(state.LastWatched?.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture) ?? ""),
            Encode(state.TimeWatched.ToString(CultureInfo.InvariantCulture)),
            Encode(state.TimeOffset.ToString(CultureInfo.InvariantCulture)),
            Encode(state.OverallTimeWatched.ToString(CultureInfo.InvariantCulture)),
            Encode(state.TimesWatched.ToString(CultureInfo.InvariantCulture)),
            Encode(state.FlaggedWatched.ToString(CultureInfo.InvariantCulture)),
            Encode(state.Duration.ToString(CultureInfo.InvariantCulture)),
            Encode(state.VideoId),
            Encode(state.Watched),
            Encode(state.NoNotifications ? "1" : "0"),
        });
        return item.Temporary ? line + ",1" : line;
    }

    /// <summary>
    /// Parses one removed-item line, or returns null for an unknown field count.
    /// The 7-field format predates the watch state; it restores without one,
    /// and a sync fills it from the account (StremioLibrarySyncPlanner).
    /// An 18-field line is a temporary record.
    /// </summary>
    public static StremioLibraryItem? ParseTombstone(string line, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(line);
        string[] fields = line.Split(',');
        if (fields.Length is not (7 or 17 or 18))
            return null;
        DateTimeOffset createdAt = ParseUnixMilliseconds(fields[4], now);
        DateTimeOffset modifiedAt = ParseUnixMilliseconds(fields[5], createdAt);
        StremioLibraryItemState state = fields.Length >= 17
            ? new StremioLibraryItemState(
                ParseOptionalUnixMilliseconds(fields[7]),
                ParseNonNegativeInt64(fields[8]),
                ParseNonNegativeInt64(fields[9]),
                ParseNonNegativeInt64(fields[10]),
                (int)Math.Min(ParseNonNegativeInt64(fields[11]), int.MaxValue),
                (int)Math.Min(ParseNonNegativeInt64(fields[12]), int.MaxValue),
                ParseNonNegativeInt64(fields[13]),
                Decode(fields[14]),
                Decode(fields[15]),
                string.Equals(Decode(fields[16]), "1", StringComparison.Ordinal))
            : StremioLibraryItemState.Empty;
        return new StremioLibraryItem(
            Decode(fields[1]),
            Decode(fields[2]),
            Decode(fields[0]),
            ParseOptionalUri(Decode(fields[3])),
            "poster",
            Removed: true,
            Temporary: fields.Length == 18 &&
                string.Equals(Decode(fields[17]), "1", StringComparison.Ordinal),
            createdAt,
            modifiedAt,
            state,
            Decode(fields[6]));
    }

    private static string Encode(string value) => Uri.EscapeDataString(value ?? "");

    private static string Decode(string value) => Uri.UnescapeDataString(value);

    private static Uri? ParseOptionalUri(string value) =>
        Uri.TryCreate(value, UriKind.Absolute, out Uri? uri) ? uri : null;

    private static TimeSpan ParseTimeSpanTicks(string encoded) =>
        long.TryParse(
            Decode(encoded),
            NumberStyles.Integer,
            CultureInfo.InvariantCulture,
            out long ticks)
            ? TimeSpan.FromTicks(Math.Max(0, ticks))
            : TimeSpan.Zero;

    // Account state values are never negative (StremioAccountApiClient);
    // a signed or unreadable value restores as zero.
    private static long ParseNonNegativeInt64(string encoded) =>
        long.TryParse(
            Decode(encoded),
            NumberStyles.None,
            CultureInfo.InvariantCulture,
            out long value)
            ? value
            : 0;

    private static DateTimeOffset ParseUnixMilliseconds(string encoded, DateTimeOffset fallback) =>
        ParseOptionalUnixMilliseconds(encoded) ?? fallback;

    private static DateTimeOffset? ParseOptionalUnixMilliseconds(string encoded)
    {
        if (!long.TryParse(
                Decode(encoded),
                NumberStyles.Integer,
                CultureInfo.InvariantCulture,
                out long milliseconds))
        {
            return null;
        }
        try
        {
            return DateTimeOffset.FromUnixTimeMilliseconds(milliseconds);
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }
    }
}
