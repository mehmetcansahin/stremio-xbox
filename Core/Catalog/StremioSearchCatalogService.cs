using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Stremio.Addons;
using Stremio.Lifecycle;

namespace Stremio.Catalog;

/// <summary>
/// Search's requests and its Retry. A text search, an invalid link and a
/// pasted link that starts playback share Search's request scope: each one
/// cancels the search or link startup before it, never a Board or Discover
/// request, and results that arrive for a replaced search are dropped.
/// </summary>
/// <remarks>
/// The page calls it on the UI thread. Awaits keep the caller's context, so
/// <see cref="SearchAsync"/> returns on the UI thread.
/// </remarks>
internal sealed class StremioSearchCatalogService
{
    /// <summary>How many results Search shows.</summary>
    public const int ResultLimit = 80;

    private readonly LatestRequestCancellation requests = new();

    /// <summary>
    /// Retry is running its search or link. Retry keeps focus meanwhile, so
    /// a new start does not hide it and a second press starts nothing.
    /// </summary>
    public bool RetryActive { get; private set; }

    /// <summary>
    /// Starts a search, an invalid link or a pasted link: cancels the one
    /// before it.
    /// </summary>
    public LatestRequest Begin(CancellationToken cancellationToken) =>
        requests.Begin(cancellationToken);

    /// <summary>
    /// False once a newer search or link began or this one was cancelled.
    /// </summary>
    public bool IsCurrent(LatestRequest request) => requests.IsCurrent(request);

    /// <summary>Cancels the search or link in flight when the shell stops.</summary>
    public void CancelCurrent() => requests.Dispose();

    /// <summary>
    /// Searches the addons' search catalogs for <paramref name="query"/>.
    /// Returns null, dropping the results, when the request was cancelled or
    /// a newer search or link began meanwhile. Any other failure is thrown.
    /// </summary>
    public async Task<IReadOnlyList<AddonMetaPreview>?> SearchAsync(
        LatestRequest request,
        StremioCatalogCoordinator coordinator,
        string query)
    {
        ArgumentNullException.ThrowIfNull(coordinator);
        CancellationToken token = request.CancellationToken;
        try
        {
            IReadOnlyList<AddonMetaPreview> items = await coordinator
                .SearchAsync(query, token);
            token.ThrowIfCancellationRequested();
            return IsCurrent(request) ? items : null;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return null;
        }
    }

    /// <summary>The results Search shows: the first <see cref="ResultLimit"/>.</summary>
    public static IEnumerable<AddonMetaPreview> Shown(
        IReadOnlyList<AddonMetaPreview> items) => items.Take(ResultLimit);

    /// <summary>
    /// Starts a Retry. Returns false, changing nothing, while one runs: the
    /// focused Retry stays enabled, so it can be pressed again.
    /// </summary>
    public bool TryBeginRetry()
    {
        if (RetryActive)
            return false;

        RetryActive = true;
        return true;
    }

    /// <summary>The Retry is done, whatever its search or link did.</summary>
    public void EndRetry() => RetryActive = false;
}
