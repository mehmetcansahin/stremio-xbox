using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;

namespace Stremio.Images;

/// <summary>
/// A least-recently-used cache bounded by the total size of its entries
/// rather than their count. Not synchronized: callers keep it on one thread.
/// </summary>
internal sealed class ByteBudgetLruCache<TValue>
    where TValue : class
{
    private readonly Dictionary<string, LinkedListNode<Entry>> entries =
        new(StringComparer.Ordinal);
    // Least recently used first.
    private readonly LinkedList<Entry> recency = new();

    public ByteBudgetLruCache(long byteBudget)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(byteBudget);
        ByteBudget = byteBudget;
    }

    public long ByteBudget { get; }

    public long CachedBytes { get; private set; }

    public bool TryGetValue(string key, [MaybeNullWhen(false)] out TValue value)
    {
        if (!entries.TryGetValue(key, out LinkedListNode<Entry>? node))
        {
            value = null;
            return false;
        }

        recency.Remove(node);
        recency.AddLast(node);
        value = node.Value.Value;
        return true;
    }

    /// <summary>
    /// Stores <paramref name="value"/> as the most recently used entry and
    /// evicts the least recently used ones until the budget holds again. A
    /// value larger than the whole budget is not stored.
    /// </summary>
    public void Set(string key, TValue value, long sizeInBytes)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(value);
        ArgumentOutOfRangeException.ThrowIfNegative(sizeInBytes);

        Remove(key);
        if (sizeInBytes > ByteBudget)
            return;

        entries[key] = recency.AddLast(new Entry(key, value, sizeInBytes));
        CachedBytes += sizeInBytes;
        while (CachedBytes > ByteBudget && recency.First is { } oldest)
            Remove(oldest.Value.Key);
    }

    public bool Remove(string key)
    {
        if (!entries.Remove(key, out LinkedListNode<Entry>? node))
            return false;

        recency.Remove(node);
        CachedBytes -= node.Value.SizeInBytes;
        return true;
    }

    public void Clear()
    {
        entries.Clear();
        recency.Clear();
        CachedBytes = 0;
    }

    private sealed record Entry(string Key, TValue Value, long SizeInBytes);
}
