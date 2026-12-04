using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Stremio.Account;
using Stremio.Addons;
using Stremio.Diagnostics;

namespace Stremio.Library;

/// <summary>
/// The new-episode badges of the series in the Library. A refresh loads
/// each watched series' details and counts the episodes released since it
/// was last watched (<see cref="StremioNotificationCounter"/>). A new
/// refresh cancels the one in flight.
/// </summary>
/// <remarks>
/// The page calls it on the UI thread. Awaits keep the caller's context, so
/// the badges are set on the UI thread.
/// </remarks>
internal sealed class StremioLibraryNotifications
{
    private readonly RuntimeDiagnosticSink appendDiagnosticAsync;
    private readonly TimeProvider clock;
    private CancellationTokenSource? cancellation;

    public StremioLibraryNotifications(
        RuntimeDiagnosticSink appendDiagnosticAsync,
        TimeProvider? clock = null)
    {
        ArgumentNullException.ThrowIfNull(appendDiagnosticAsync);
        this.appendDiagnosticAsync = appendDiagnosticAsync;
        this.clock = clock ?? TimeProvider.System;
    }

    /// <summary>
    /// Cancels the refresh in flight and returns the token of the next one,
    /// linked to <paramref name="cancellationToken"/> (the caller's).
    /// </summary>
    public CancellationToken Begin(CancellationToken cancellationToken)
    {
        cancellation?.Cancel();
        cancellation?.Dispose();
        cancellation = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken);
        return cancellation.Token;
    }

    /// <summary>Cancels the refresh in flight when the shell stops.</summary>
    public void Cancel()
    {
        cancellation?.Cancel();
        cancellation?.Dispose();
        cancellation = null;
    }

    /// <summary>
    /// The series that can have a badge: watched before and with
    /// notifications on.
    /// </summary>
    public static TCard[] SelectSeries<TCard>(IEnumerable<TCard> library)
        where TCard : IStremioAccountMediaCard =>
        library
            .Where(card =>
                string.Equals(card.Type, "series", StringComparison.OrdinalIgnoreCase) &&
                !card.NoNotifications &&
                card.LastWatched is not null)
            .ToArray();

    /// <summary>
    /// Sets the badge of each of <paramref name="series"/>, one series at a
    /// time, and copies it to the series' Continue Watching card. A series
    /// whose details fail to load is logged and left as it is; cancelling
    /// <paramref name="cancellationToken"/> stops the refresh with an
    /// <see cref="OperationCanceledException"/>.
    /// </summary>
    public async Task LoadLibraryNotificationsAsync<TCard>(
        IReadOnlyList<TCard> series,
        Func<AddonMetaPreview, CancellationToken, Task<AddonMetaDetails>> loadDetailsAsync,
        IEnumerable<TCard> continueWatching,
        CancellationToken cancellationToken)
        where TCard : class, IStremioAccountMediaCard
    {
        foreach (TCard card in series)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                AddonMetaDetails details = await loadDetailsAsync(
                    card.Metadata,
                    cancellationToken);
                card.NotificationCount = StremioNotificationCounter.CountNewEpisodes(
                    details,
                    card.LastWatched,
                    clock.GetUtcNow());
                TCard? continueCard = continueWatching.FirstOrDefault(
                    item => StremioLibraryMembership.SameMedia(item, card));
                if (continueCard is not null)
                    continueCard.NotificationCount = card.NotificationCount;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                await appendDiagnosticAsync(
                    $"Notification refresh failed: {card.Id}",
                    exception);
            }
        }
    }

    /// <summary>
    /// The series details page's notification toggle. Turning notifications
    /// off clears the badge. <paramref name="selected"/> is the open card,
    /// <paramref name="libraryCard"/> the Library's card for the title.
    /// Returns whether notifications are now on.
    /// </summary>
    public static bool ToggleNotifications(
        IStremioAccountMediaCard selected,
        IStremioAccountMediaCard libraryCard,
        DateTimeOffset now)
    {
        selected.NoNotifications = !selected.NoNotifications;
        libraryCard.NoNotifications = selected.NoNotifications;
        if (selected.NoNotifications)
        {
            selected.NotificationCount = 0;
            libraryCard.NotificationCount = 0;
        }
        libraryCard.ModifiedAt = now;
        selected.ModifiedAt = libraryCard.ModifiedAt;
        return !selected.NoNotifications;
    }
}
