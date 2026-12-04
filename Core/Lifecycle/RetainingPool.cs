using System;
using System.Collections.Generic;

namespace Stremio.Lifecycle;

/// <summary>
/// Lends items by key and keeps every item it ever created: a returned item
/// is lent again before a new one is made, and nothing is ever dropped. UI
/// thread only.
/// </summary>
/// <remarks>
/// Holds the flyouts MainPage creates in code (MainPage.Flyouts.cs). XAML's
/// Popup of a closed flyout still calls into that flyout when the window is
/// deactivated, and fails once the flyout's managed wrapper is collected
/// (QA 436/466), so such a wrapper must never become garbage. A second item
/// for a key exists only while the first is still out, e.g. a menu reopened
/// before its close finished.
/// </remarks>
internal sealed class RetainingPool<TKey, TItem>
    where TKey : notnull
    where TItem : class
{
    private readonly Dictionary<TKey, List<Lease>> leases = new();

    /// <summary>
    /// Lends a returned item of <paramref name="key"/>, or one made by
    /// <paramref name="create"/> when every item of that key is still out.
    /// </summary>
    public TItem Rent(TKey key, Func<TItem> create, out bool created)
    {
        ArgumentNullException.ThrowIfNull(create);
        if (!leases.TryGetValue(key, out List<Lease>? keyLeases))
        {
            keyLeases = [];
            leases.Add(key, keyLeases);
        }

        foreach (Lease lease in keyLeases)
        {
            if (lease.IsOut)
                continue;
            lease.IsOut = true;
            created = false;
            return lease.Item;
        }

        var newLease = new Lease(create()) { IsOut = true };
        keyLeases.Add(newLease);
        created = true;
        return newLease.Item;
    }

    /// <summary>
    /// Makes <paramref name="item"/> available again. False when it did not
    /// come from this pool or was already returned.
    /// </summary>
    public bool Return(TItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        foreach (List<Lease> keyLeases in leases.Values)
        {
            foreach (Lease lease in keyLeases)
            {
                if (!ReferenceEquals(lease.Item, item))
                    continue;
                if (!lease.IsOut)
                    return false;
                lease.IsOut = false;
                return true;
            }
        }

        return false;
    }

    /// <summary>How many items of <paramref name="key"/> the pool holds.</summary>
    public int CountCreated(TKey key) =>
        leases.TryGetValue(key, out List<Lease>? keyLeases) ? keyLeases.Count : 0;

    /// <summary>How many items the pool holds for every key together.</summary>
    public int TotalCreated
    {
        get
        {
            int total = 0;
            foreach (List<Lease> keyLeases in leases.Values)
                total += keyLeases.Count;
            return total;
        }
    }

    private sealed class Lease(TItem item)
    {
        public TItem Item { get; } = item;

        public bool IsOut { get; set; }
    }
}
