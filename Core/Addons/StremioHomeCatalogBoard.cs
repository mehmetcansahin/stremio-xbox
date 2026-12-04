using System;
using System.Collections.Generic;
using System.Linq;

namespace Stremio.Addons;

/// <summary>
/// Keeps Board rows in installed-addon/manifest order while their catalogs
/// answer in any order, so each row can be shown as soon as it arrives, in
/// its own place, like the official Board. Indexes follow
/// <see cref="StremioCatalogCoordinator.GetHomeCatalogs"/>. Not thread-safe:
/// settle rows on one thread (the UI thread).
/// </summary>
public sealed class StremioHomeCatalogBoard
{
    private readonly StremioHomeCatalogRow?[] settled;

    public StremioHomeCatalogBoard(int catalogCount)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(catalogCount);
        settled = new StremioHomeCatalogRow?[catalogCount];
    }

    public int CatalogCount => settled.Length;

    public int SettledCount { get; private set; }

    public bool IsComplete => SettledCount == settled.Length;

    public int ShownCount { get; private set; }

    /// <summary>Settled rows that have items, in catalog order.</summary>
    public IReadOnlyList<StremioHomeCatalogRow> ShownRows =>
        settled.OfType<StremioHomeCatalogRow>().Where(row => row.Items.Count > 0).ToArray();

    /// <summary>
    /// Records the row of catalog <paramref name="index"/> and returns where
    /// it goes among <see cref="ShownRows"/>, or -1 when it shows nothing (no
    /// items, or failed) or that catalog has already settled.
    /// </summary>
    public int Settle(int index, StremioHomeCatalogRow row)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(index);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(index, settled.Length);
        ArgumentNullException.ThrowIfNull(row);
        if (settled[index] is not null)
            return -1;

        settled[index] = row;
        SettledCount++;
        if (row.Items.Count == 0)
            return -1;

        ShownCount++;
        int position = 0;
        for (int earlier = 0; earlier < index; earlier++)
        {
            if (settled[earlier] is { Items.Count: > 0 })
                position++;
        }

        return position;
    }
}
