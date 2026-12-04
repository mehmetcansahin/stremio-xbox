using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace Stremio.Torrents;

// Bounds source admission, not concurrent network requests. Native libtorrent
// owns announces and their completion; a slow tracker cannot delay later batches.
// Only the caller-supplied list is eligible while torrent privacy is unknown.
internal sealed class TorrentMetadataTrackerAdmission
{
    internal const int InitialCount = 3;
    internal const int BatchSize = 2;
    internal static readonly TimeSpan BatchInterval = TimeSpan.FromSeconds(2);

    private readonly string[] candidates;
    private readonly TimeProvider clock;
    private int used;
    private long lastAdmission;

    internal TorrentMetadataTrackerAdmission(IReadOnlyList<string> sourceTrackers, TimeProvider? clock = null)
    {
        candidates = sourceTrackers.ToArray();
        this.clock = clock ?? TimeProvider.System;
        used = Math.Min(InitialCount, candidates.Length);
        lastAdmission = this.clock.GetTimestamp();
    }

    internal string[] TakeNextBatch(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        long now = clock.GetTimestamp();
        if (used >= candidates.Length || clock.GetElapsedTime(lastAdmission, now) < BatchInterval)
            return [];
        string[] batch = candidates.Skip(used).Take(BatchSize).ToArray();
        used += batch.Length;
        lastAdmission = now;
        return batch;
    }
}
