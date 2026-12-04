using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Stremio.Addons;
using Stremio.Diagnostics;
using Stremio.Lifecycle;

namespace Stremio.Catalog;

/// <summary>
/// One Board request: its place among the Board's requests and, once
/// <see cref="StremioHomeCatalogService.LoadHomeAsync"/> has published it,
/// its rows and outcome.
/// </summary>
internal sealed class StremioHomeCatalogLoad
{
    internal StremioHomeCatalogLoad(LatestRequest request) => Request = request;

    public LatestRequest Request { get; }

    /// <summary>
    /// Places the rows as their catalogs answer. Only a load that shows rows
    /// as they arrive has one.
    /// </summary>
    public StremioHomeCatalogBoard? Board { get; internal set; }

    /// <summary>Every Board catalog's row, in catalog order.</summary>
    public IReadOnlyList<StremioHomeCatalogRow> Rows { get; internal set; } = [];

    public StremioHomeCatalogOutcome Outcome { get; internal set; }
}

/// <summary>
/// Loads the Board's catalog rows. A newer Board request cancels the older
/// one, and an older request never publishes. A load on an empty Board
/// shows each row as soon as its catalog answers, in its own place, like
/// the official Board: one stalled addon no longer holds every row back. A
/// Board that already has rows keeps them until the new set is complete,
/// so a refresh never blanks it.
/// </summary>
/// <remarks>
/// The page calls it on the UI thread. Awaits keep the caller's context (no
/// ConfigureAwait(false)), so <see cref="LoadHomeAsync"/> returns on the UI
/// thread and the page can publish at once.
/// </remarks>
internal sealed class StremioHomeCatalogService
{
    /// <summary>A Board row shows at most this many posters.</summary>
    public const int MaximumRowItems = 18;

    private readonly LatestRequestCancellation requests = new();
    private readonly RuntimeDiagnosticSink appendDiagnosticAsync;

    public StremioHomeCatalogService(
        RuntimeDiagnosticSink appendDiagnosticAsync,
        TimeSpan? rowBudget = null)
    {
        ArgumentNullException.ThrowIfNull(appendDiagnosticAsync);
        if (rowBudget is { } budget)
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(budget, TimeSpan.Zero);
        this.appendDiagnosticAsync = appendDiagnosticAsync;
        RowBudget = rowBudget ?? StremioCatalogCoordinator.HomeCatalogRowBudget;
    }

    /// <summary>
    /// How long one Board row may take: the coordinator's
    /// <see cref="StremioCatalogCoordinator.HomeCatalogRowBudget"/> unless a
    /// test shortens it.
    /// </summary>
    public TimeSpan RowBudget { get; }

    /// <summary>
    /// Starts a Board request linked to <paramref name="cancellationToken"/>
    /// and cancels the one before it.
    /// </summary>
    public StremioHomeCatalogLoad Begin(CancellationToken cancellationToken) =>
        new(requests.Begin(cancellationToken));

    /// <summary>
    /// False once a newer Board request began or this one was cancelled.
    /// </summary>
    public bool IsCurrent(StremioHomeCatalogLoad load)
    {
        ArgumentNullException.ThrowIfNull(load);
        return requests.IsCurrent(load.Request);
    }

    /// <summary>
    /// Cancels the Board request in flight when the shell stops. A later
    /// <see cref="Begin"/> starts afresh.
    /// </summary>
    public void CancelCurrent() => requests.Dispose();

    /// <summary>
    /// Loads every Board catalog on a dedicated thread, at once, with
    /// <see cref="RowBudget"/> per row. When
    /// <paramref name="showRowsAsTheyArrive"/> is set the load gets a
    /// <see cref="StremioHomeCatalogLoad.Board"/>, and
    /// <paramref name="rowArrived"/> receives each row with its catalog index
    /// on the thread that completed it. A load that fails as a whole reports
    /// the exception to <paramref name="recordFailure"/> and ends
    /// <see cref="StremioHomeCatalogOutcome.Failed"/>.
    /// </summary>
    /// <returns>
    /// False, publishing nothing, when a newer Board request replaced this
    /// one or it was cancelled.
    /// </returns>
    public async Task<bool> LoadHomeAsync(
        StremioHomeCatalogLoad load,
        Func<StremioCatalogCoordinator> createCoordinator,
        bool showRowsAsTheyArrive,
        Action<int, StremioHomeCatalogRow> rowArrived,
        Action<Exception> recordFailure)
    {
        ArgumentNullException.ThrowIfNull(load);
        ArgumentNullException.ThrowIfNull(createCoordinator);
        ArgumentNullException.ThrowIfNull(rowArrived);
        ArgumentNullException.ThrowIfNull(recordFailure);

        CancellationToken token = load.Request.CancellationToken;
        IReadOnlyList<StremioHomeCatalogRow> rows = [];
        bool loadFailed = false;
        try
        {
            StremioCatalogCoordinator coordinator = createCoordinator();
            if (showRowsAsTheyArrive)
                load.Board = new StremioHomeCatalogBoard(coordinator.GetHomeCatalogs().Count);
            Action<int, StremioHomeCatalogRow>? rowLoaded = load.Board is null
                ? null
                : rowArrived;
            rows = await Task.Factory.StartNew(
                () => coordinator.LoadHomeCatalogRowsAsync(
                        token,
                        RowBudget,
                        rowLoaded)
                    .GetAwaiter()
                    .GetResult(),
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default);
            await appendDiagnosticAsync(
                $"Home catalog response parsed: rows={rows.Count}, populated={rows.Count(row => row.Items.Count > 0)}, failed={rows.Count(row => row.Failed)}",
                exception: null);
            if (!IsCurrent(load))
                return false;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception exception)
        {
            if (!IsCurrent(load))
                return false;
            loadFailed = true;
            recordFailure(exception);
            System.Diagnostics.Debug.WriteLine(exception);
            await appendDiagnosticAsync("Home catalog load failed", exception);
            if (!IsCurrent(load))
                return false;
        }

        if (!IsCurrent(load))
            return false;
        load.Rows = rows;
        load.Outcome = loadFailed
            ? StremioHomeCatalogOutcome.Failed
            : StremioHomeCatalogOutcomePolicy.Determine(rows);
        return true;
    }

    /// <summary>
    /// Puts a row of a load that shows rows as they arrive into its
    /// catalog-order place among <paramref name="shownRows"/>. Returns false,
    /// changing nothing, when a newer Board request began, the row shows
    /// nothing (no items, or failed) or its catalog has already settled.
    /// Call it on the UI thread.
    /// </summary>
    public bool ShowArrivedRow<TRow>(
        StremioHomeCatalogLoad load,
        int index,
        StremioHomeCatalogRow row,
        IList<TRow> shownRows,
        Func<StremioHomeCatalogRow, TRow> createRow)
    {
        ArgumentNullException.ThrowIfNull(shownRows);
        ArgumentNullException.ThrowIfNull(createRow);
        if (!IsCurrent(load))
            return false;
        StremioHomeCatalogBoard board = load.Board ?? throw new InvalidOperationException(
            "Only a load that shows rows as they arrive has arriving rows.");
        int position = board.Settle(index, row);
        if (position < 0)
            return false;

        // Sign-in clears the rows (ResetLocalAccountState) before its own
        // reload begins, so never insert past the end.
        shownRows.Insert(
            Math.Min(position, shownRows.Count),
            createRow(row));
        return true;
    }

    /// <summary>
    /// Shows the rows of a published load that did not show them as they
    /// arrived: the rows with items, in catalog order. A failed refresh has
    /// no items, so the rows from the last successful load stay under the
    /// retry banner instead of blanking the Board, e.g. when Home is
    /// selected again while the Xbox is offline.
    /// </summary>
    public static void ReplaceShownRows<TRow>(
        StremioHomeCatalogLoad load,
        IList<TRow> shownRows,
        Func<StremioHomeCatalogRow, TRow> createRow)
    {
        ArgumentNullException.ThrowIfNull(load);
        ArgumentNullException.ThrowIfNull(shownRows);
        ArgumentNullException.ThrowIfNull(createRow);
        if (load.Outcome == StremioHomeCatalogOutcome.Failed)
            return;

        shownRows.Clear();
        foreach (StremioHomeCatalogRow row in load.Rows.Where(row => row.Items.Count > 0))
            shownRows.Add(createRow(row));
    }

    /// <summary>
    /// The part of <paramref name="row"/> a Board row shows: its first
    /// <see cref="MaximumRowItems"/> items.
    /// </summary>
    public static StremioHomeCatalogRow ShownPart(StremioHomeCatalogRow row)
    {
        ArgumentNullException.ThrowIfNull(row);
        return new StremioHomeCatalogRow(row.Route, row.Items.Take(MaximumRowItems).ToArray());
    }
}
