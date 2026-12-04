using Stremio.Library;

namespace Stremio.Presentation;

/// <summary>
/// Converts a card to and from the record the local Library and Continue
/// Watching files store.
/// </summary>
internal static class StremioMediaCardLocalRecord
{
    public static StremioLocalMediaRecord ToRecord(StremioMediaCard card) =>
        new StremioLocalMediaRecord(
            card.Metadata,
            card.Progress,
            card.ResumeVideoId,
            card.ResumePosition,
            card.ResumeDuration,
            card.OverallTimeWatched,
            card.TimesWatched,
            card.NoNotifications,
            card.WatchedField,
            card.BehaviorHintsJson,
            card.CreatedAt,
            card.ModifiedAt,
            card.LastWatched,
            card.FlaggedWatched,
            card.TimeWatched);

    public static StremioMediaCard ToCard(StremioLocalMediaRecord record) =>
        new StremioMediaCard(record.Metadata)
        {
            Progress = record.Progress,
            ResumeVideoId = record.ResumeVideoId,
            ResumePosition = record.ResumePosition,
            ResumeDuration = record.ResumeDuration,
            TimeWatched = record.TimeWatched,
            OverallTimeWatched = record.OverallTimeWatched,
            TimesWatched = record.TimesWatched,
            FlaggedWatched = record.FlaggedWatched,
            NoNotifications = record.NoNotifications,
            WatchedField = record.WatchedField,
            BehaviorHintsJson = record.BehaviorHintsJson,
            CreatedAt = record.CreatedAt,
            ModifiedAt = record.ModifiedAt,
            LastWatched = record.LastWatched,
        };
}
