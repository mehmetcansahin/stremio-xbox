using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Stremio.Addons;
using Stremio.Details;
using Stremio.Diagnostics;
using Stremio.Networking;

namespace Stremio.Calendar;

/// <summary>
/// An episode of a library series released on <see cref="Date"/> (local),
/// shown as the series' meta named "Series — S1E2". <see cref="VideoId"/>
/// is the episode's own video, whose sources the release opens.
/// </summary>
internal sealed record StremioCalendarEpisodeRelease(
    DateTime Date,
    AddonMetaPreview Preview,
    string VideoId);

/// <summary>
/// The episodes of the library's series released in the month shown. The
/// series' meta comes from the installed addons; a series whose meta fails
/// is left out instead of emptying the month.
/// </summary>
/// <remarks>
/// Cards are read through <c>metadata</c> when each request starts and when
/// the episodes are named, because the shell may update a card's meta in
/// between. Awaits keep the caller's context (no ConfigureAwait(false)).
/// </remarks>
internal static class StremioCalendarEpisodes
{
    public const int MaximumConcurrentSeries = 4;

    public static TCard[] SelectSeries<TCard>(
        IEnumerable<TCard> library,
        Func<TCard, AddonMetaPreview> metadata)
    {
        ArgumentNullException.ThrowIfNull(library);
        ArgumentNullException.ThrowIfNull(metadata);
        return library
            .Where(item => string.Equals(
                metadata(item).Type,
                "series",
                StringComparison.OrdinalIgnoreCase))
            .ToArray();
    }

    /// <summary>
    /// Loads the meta of every series and returns their episodes released in
    /// <paramref name="month"/>. Throws <see cref="OperationCanceledException"/>
    /// when <paramref name="cancellationToken"/> is cancelled, even after the
    /// last request finished.
    /// </summary>
    public static async Task<IReadOnlyList<StremioCalendarEpisodeRelease>> LoadCalendarEpisodeReleasesAsync<TCard>(
        IReadOnlyList<TCard> series,
        Func<TCard, AddonMetaPreview> metadata,
        Func<AddonMetaPreview, CancellationToken, Task<AddonMetaDetails>> loadDetails,
        DateTime month,
        TimeZoneInfo localZone,
        RuntimeDiagnosticSink appendDiagnosticAsync,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(series);
        ArgumentNullException.ThrowIfNull(metadata);
        ArgumentNullException.ThrowIfNull(loadDetails);
        ArgumentNullException.ThrowIfNull(localZone);
        ArgumentNullException.ThrowIfNull(appendDiagnosticAsync);

        // A large library would otherwise request every series at once,
        // and one unreachable series used to leave the month empty.
        IReadOnlyList<(TCard Card, AddonMetaDetails Details)> details =
            await BoundedFanOut.LoadAsync(
                series,
                MaximumConcurrentSeries,
                (card, token) => loadDetails(metadata(card), token),
                cancellationToken,
                (card, exception) => _ = appendDiagnosticAsync(
                    $"Calendar skipped series {metadata(card).Id}",
                    exception));
        cancellationToken.ThrowIfCancellationRequested();
        return SelectMonthReleases(details, metadata, month, localZone);
    }

    /// <summary>
    /// The episodes released in <paramref name="month"/> in
    /// <paramref name="localZone"/>, in series then video order. An episode
    /// without a season and number is named by its title.
    /// </summary>
    public static IReadOnlyList<StremioCalendarEpisodeRelease> SelectMonthReleases<TCard>(
        IEnumerable<(TCard Card, AddonMetaDetails Details)> details,
        Func<TCard, AddonMetaPreview> metadata,
        DateTime month,
        TimeZoneInfo localZone)
    {
        ArgumentNullException.ThrowIfNull(details);
        ArgumentNullException.ThrowIfNull(metadata);
        ArgumentNullException.ThrowIfNull(localZone);

        var releases = new List<StremioCalendarEpisodeRelease>();
        foreach ((TCard card, AddonMetaDetails meta) in details)
        {
            foreach (AddonVideo video in meta.Videos)
            {
                if (video.Released is not DateTimeOffset released)
                    continue;
                DateTime localTime = TimeZoneInfo.ConvertTime(released, localZone).DateTime;
                if (!StremioCalendarMonth.Contains(month, localTime))
                    continue;

                string episode = StremioEpisodePicker.EpisodeCode(video) ?? video.Title;
                AddonMetaPreview series = metadata(card);
                AddonMetaPreview preview = series with
                {
                    Name = $"{series.Name} — {episode}",
                    ReleaseInfo = released.ToString("O", CultureInfo.InvariantCulture),
                };
                releases.Add(new StremioCalendarEpisodeRelease(localTime.Date, preview, video.Id));
            }
        }
        return releases;
    }

    /// <summary>
    /// The video whose sources a calendar card opens: the episode it shows.
    /// Official Calendar's release list item and month cell poster both go
    /// to core <c>CalendarItemDeepLinks.meta_details_streams</c>,
    /// stremio:///detail/type/id/videoId built from the item's own video,
    /// with no fallback. Null for a card that is not one of
    /// <paramref name="releases"/> (a library title shown on its release
    /// date), which opens the episode list as before.
    /// </summary>
    public static string? SourcesVideoId<TCard>(
        IEnumerable<(DateTime Date, TCard Card, string VideoId)> releases,
        TCard card)
        where TCard : class
    {
        ArgumentNullException.ThrowIfNull(releases);
        ArgumentNullException.ThrowIfNull(card);
        foreach ((_, TCard releaseCard, string videoId) in releases)
        {
            if (ReferenceEquals(releaseCard, card))
                return string.IsNullOrWhiteSpace(videoId) ? null : videoId;
        }
        return null;
    }
}
