using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace Stremio.Networking;

internal sealed class BoundedResourceLeaseCache<TKey, TValue>
    where TKey : notnull
{
    private sealed class Entry
    {
        public Entry(TValue value, long lastUse)
        {
            Value = value;
            LastUse = lastUse;
        }

        public TValue Value { get; }

        public int ActiveLeases { get; set; }

        public long LastUse { get; set; }
    }

    internal sealed class Lease : IDisposable
    {
        private BoundedResourceLeaseCache<TKey, TValue>? owner;
        private readonly TKey key;

        internal Lease(
            BoundedResourceLeaseCache<TKey, TValue> owner,
            TKey key,
            TValue value)
        {
            this.owner = owner;
            this.key = key;
            Value = value;
        }

        public TValue Value { get; }

        public void Dispose()
        {
            BoundedResourceLeaseCache<TKey, TValue>? current =
                Interlocked.Exchange(ref owner, null);
            current?.Release(key);
        }
    }

    private readonly object sync = new();
    private readonly int capacity;
    private readonly Func<TKey, TValue> create;
    private readonly Action<TValue> dispose;
    private readonly Dictionary<TKey, Entry> entries;
    private long useSequence;

    public BoundedResourceLeaseCache(
        int capacity,
        Func<TKey, TValue> create,
        Action<TValue> dispose,
        IEqualityComparer<TKey>? comparer = null)
    {
        if (capacity <= 0)
            throw new ArgumentOutOfRangeException(nameof(capacity));
        ArgumentNullException.ThrowIfNull(create);
        ArgumentNullException.ThrowIfNull(dispose);

        this.capacity = capacity;
        this.create = create;
        this.dispose = dispose;
        entries = new Dictionary<TKey, Entry>(comparer);
    }

    public Lease Acquire(TKey key)
    {
        Entry entry;
        List<TValue>? retired;
        lock (sync)
        {
            if (!entries.TryGetValue(key, out entry!))
            {
                entry = new Entry(create(key), ++useSequence);
                entries.Add(key, entry);
            }

            entry.ActiveLeases++;
            entry.LastUse = ++useSequence;
            retired = TrimIdleEntries();
        }

        DisposeRetired(retired);
        return new Lease(this, key, entry.Value);
    }

    private void Release(TKey key)
    {
        List<TValue>? retired;
        lock (sync)
        {
            if (!entries.TryGetValue(key, out Entry? entry) ||
                entry.ActiveLeases <= 0)
            {
                return;
            }

            entry.ActiveLeases--;
            entry.LastUse = ++useSequence;
            retired = TrimIdleEntries();
        }

        DisposeRetired(retired);
    }

    private List<TValue>? TrimIdleEntries()
    {
        List<TValue>? retired = null;
        while (entries.Count > capacity)
        {
            KeyValuePair<TKey, Entry>? candidate = entries
                .Where(pair => pair.Value.ActiveLeases == 0)
                .OrderBy(pair => pair.Value.LastUse)
                .Cast<KeyValuePair<TKey, Entry>?>()
                .FirstOrDefault();
            if (candidate is null)
                break;

            entries.Remove(candidate.Value.Key);
            retired ??= [];
            retired.Add(candidate.Value.Value.Value);
        }

        return retired;
    }

    private void DisposeRetired(List<TValue>? retired)
    {
        if (retired is null)
            return;
        foreach (TValue value in retired)
            dispose(value);
    }
}
