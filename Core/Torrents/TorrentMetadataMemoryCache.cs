using System;
using System.Collections.Generic;

namespace Stremio.Torrents;

/// <summary>
/// Process-local metadata cache. Entries are copied into managed memory and are
/// intentionally never written to disk.
/// </summary>
public sealed class TorrentMetadataMemoryCache
{
    public const int DefaultCapacityBytes = 32 * 1024 * 1024;
    public const int DefaultMaximumEntryBytes = 4 * 1024 * 1024;

    private readonly object gate = new();
    private readonly int capacityBytes;
    private readonly int maximumEntryBytes;
    private readonly Dictionary<string, LinkedListNode<Entry>> entries =
        new(StringComparer.Ordinal);
    private readonly LinkedList<Entry> lru = new();
    private int usedBytes;

    public TorrentMetadataMemoryCache(
        int capacityBytes = DefaultCapacityBytes,
        int maximumEntryBytes = DefaultMaximumEntryBytes)
    {
        if (capacityBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(capacityBytes));
        if (maximumEntryBytes <= 0 || maximumEntryBytes > capacityBytes)
            throw new ArgumentOutOfRangeException(nameof(maximumEntryBytes));
        this.capacityBytes = capacityBytes;
        this.maximumEntryBytes = maximumEntryBytes;
    }

    public bool TryGet(InfoHashes infoHashes, out ReadOnlyMemory<byte> metadata)
    {
        ArgumentNullException.ThrowIfNull(infoHashes);
        string key = CreateKey(infoHashes);
        lock (gate)
        {
            if (!entries.TryGetValue(key, out LinkedListNode<Entry>? node))
            {
                metadata = default;
                return false;
            }

            lru.Remove(node);
            lru.AddFirst(node);
            metadata = node.Value.Metadata;
            return true;
        }
    }

    public bool TryAdd(InfoHashes infoHashes, ReadOnlyMemory<byte> metadata)
    {
        ArgumentNullException.ThrowIfNull(infoHashes);
        if (metadata.IsEmpty || metadata.Length > maximumEntryBytes)
            return false;

        string key = CreateKey(infoHashes);
        byte[] owned = metadata.ToArray();
        try
        {
            if (!TorrentDescriptor.Load(owned).InfoHashes.Matches(infoHashes))
                return false;
        }
        catch (FormatException) { return false; }
        lock (gate)
        {
            if (entries.Remove(key, out LinkedListNode<Entry>? existing))
            {
                lru.Remove(existing);
                usedBytes -= existing.Value.Metadata.Length;
            }

            while (usedBytes + owned.Length > capacityBytes && lru.Last is not null)
            {
                LinkedListNode<Entry> victim = lru.Last;
                lru.RemoveLast();
                entries.Remove(victim.Value.Key);
                usedBytes -= victim.Value.Metadata.Length;
            }

            var node = new LinkedListNode<Entry>(new Entry(key, owned));
            lru.AddFirst(node);
            entries.Add(key, node);
            usedBytes += owned.Length;
            return true;
        }
    }

    private static string CreateKey(InfoHashes infoHashes) =>
        $"{infoHashes.V1?.ToHex() ?? "-"}:{infoHashes.V2?.ToHex() ?? "-"}";

    private sealed record Entry(string Key, byte[] Metadata);
}
