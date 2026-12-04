using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Stremio.Addons;
using Stremio.Lifecycle;

namespace Stremio.Catalog;

/// <summary>
/// Discover's catalog requests and paging. Discover has its own request
/// scope: a new first page or next page cancels the Discover request before
/// it, never a Board or Search request, and a page that arrives for a
/// replaced request is dropped. The next page starts after every item the
/// addon returned, duplicates included, like Stremio Core.
/// </summary>
/// <remarks>
/// The page calls it on the UI thread. Awaits keep the caller's context, so
/// <see cref="LoadPageAsync"/> returns on the UI thread.
/// </remarks>
internal sealed class StremioDiscoverCatalogService
{
    private readonly LatestRequestCancellation requests = new();

    /// <summary>The skip extra of the next page.</summary>
    public int NextSkip { get; private set; }

    /// <summary>
    /// Whether reaching the end of the grid loads the next page: the catalog
    /// supports skip and its last page added titles, or the last next page
    /// failed.
    /// </summary>
    public bool CanLoadMore { get; private set; }

    /// <summary>A next page is loading.</summary>
    public bool LoadingMore { get; private set; }

    /// <summary>
    /// The first page failed, so Retry reloads it instead of loading the next
    /// page.
    /// </summary>
    public bool RetryInitial { get; private set; }

    /// <summary>
    /// Starts loading the first page of a catalog: cancels the Discover
    /// request in flight (a next page included) and starts paging again from
    /// skip 0.
    /// </summary>
    public LatestRequest BeginFirstPage(CancellationToken cancellationToken)
    {
        LatestRequest request = requests.Begin(cancellationToken);
        LoadingMore = false;
        NextSkip = 0;
        return request;
    }

    /// <summary>
    /// Starts loading the next page, at <see cref="NextSkip"/>, when one is
    /// offered and none is loading. Returns false, changing nothing,
    /// otherwise. Call <see cref="EndNextPage"/> when the page is done.
    /// </summary>
    public bool TryBeginNextPage(
        CancellationToken cancellationToken,
        out LatestRequest request,
        out int skip)
    {
        if (!CanLoadMore || LoadingMore)
        {
            request = default;
            skip = 0;
            return false;
        }

        LoadingMore = true;
        CanLoadMore = false;
        request = requests.Begin(cancellationToken);
        skip = NextSkip;
        return true;
    }

    /// <summary>
    /// False once a newer Discover request began or this one was cancelled.
    /// </summary>
    public bool IsCurrent(LatestRequest request) => requests.IsCurrent(request);

    /// <summary>
    /// Cancels the Discover request in flight when the shell stops.
    /// </summary>
    public void CancelCurrent() => requests.Dispose();

    /// <summary>
    /// Loads the page of <paramref name="route"/> at <paramref name="skip"/>
    /// for <paramref name="request"/>. Returns null, dropping the page, when
    /// the request was cancelled or a newer Discover request began meanwhile.
    /// Any other failure is thrown.
    /// </summary>
    public async Task<IReadOnlyList<AddonMetaPreview>?> LoadPageAsync(
        LatestRequest request,
        StremioCatalogCoordinator coordinator,
        StremioCatalogRoute route,
        IReadOnlyDictionary<string, string>? extras,
        int skip)
    {
        ArgumentNullException.ThrowIfNull(coordinator);
        ArgumentNullException.ThrowIfNull(route);
        CancellationToken token = request.CancellationToken;
        try
        {
            IReadOnlyList<AddonMetaPreview> page = await coordinator
                .LoadCatalogPageAsync(route, extras, skip, token);
            token.ThrowIfCancellationRequested();
            return IsCurrent(request) ? page : null;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return null;
        }
    }

    /// <summary>
    /// A page loaded at <paramref name="skip"/> returned
    /// <paramref name="returnedCount"/> items: the next page starts after all
    /// of them, also the ones Discover already showed.
    /// </summary>
    public void PageLoaded(int skip, int returnedCount) =>
        NextSkip = StremioCatalogPagination.AdvanceSkip(skip, returnedCount);

    /// <summary>
    /// No page is failed: reaching the end of the grid loads the next page
    /// only when <paramref name="canLoadMore"/>.
    /// </summary>
    public void SetLoadMoreAvailability(bool canLoadMore)
    {
        CanLoadMore = canLoadMore;
        RetryInitial = false;
    }

    /// <summary>
    /// A page failed. Retry reloads the first page when
    /// <paramref name="retryInitial"/>; otherwise it loads the next page
    /// again, as reaching the end of the grid does.
    /// </summary>
    public void ShowRetry(bool retryInitial)
    {
        RetryInitial = retryInitial;
        CanLoadMore = !retryInitial;
    }

    /// <summary>
    /// The next page of the current request is done, loaded or not: another
    /// one may start.
    /// </summary>
    public void EndNextPage() => LoadingMore = false;
}
