using System;
using System.Collections.Generic;

namespace Stremio.Playback;

public sealed record ActiveMediaRead(
    long ReadId, long ViewId, long Generation, long Position, int RequestedBytes,
    double AgeMilliseconds, string Stage)
{
    public ulong? FirstNativeReadId { get; init; }
    public ulong? LastNativeReadId { get; init; }
    public int NativeReadCount { get; init; }
}

public sealed record CompletedMediaRead(
    long Sequence, long ReadId, long ViewId, long Generation, long Position,
    int RequestedBytes, int ReturnedBytes, long StartedTimestamp,
    long? SourceStartedTimestamp, long CompletedTimestamp, double DurationMilliseconds,
    string Stage, string Outcome, bool StaleCompletion,
    ulong? FirstNativeReadId, ulong? LastNativeReadId, int NativeReadCount,
    long? LastNativePosition, int? LastNativeRequestedBytes);

internal enum MediaReadCancellation
{
    None, Caller, Seek, ViewDisposed, OwnerDisposed, Source,
}

public sealed record MediaReadSnapshot(
    long CompletedReads,
    long CompletedBytes,
    long FailedReads,
    long CanceledReads,
    long SlowReads,
    double MaximumReadMilliseconds,
    int ActiveReads,
    double? OldestActiveReadMilliseconds,
    long? OldestActiveReadPosition,
    double? LastCompletionAgeMilliseconds)
{
    public double? FirstDataCompletionAgeMilliseconds { get; init; }
    // Sum across reads, which may overlap across native reader clones.
    public double TotalReadMilliseconds { get; init; }
    public IReadOnlyList<ActiveMediaRead> ActiveReadDetails { get; init; } = Array.Empty<ActiveMediaRead>();
    public int TruncatedActiveReads { get; init; }
    public long CallerCanceledReads { get; init; }
    public long SeekCanceledReads { get; init; }
    public long ViewDisposedCanceledReads { get; init; }
    public long OwnerDisposedCanceledReads { get; init; }
    public long SourceCanceledReads { get; init; }
    // Subset of canceled reads: the source returned data, but the view rejected
    // that completion after its cursor changed or was disposed.
    public long StaleCompletionReads { get; init; }
    public long TraceOriginTimestamp { get; init; }
    public DateTimeOffset TraceOriginUtc { get; init; }
    public long TraceTimestampFrequency { get; init; }
    public long TraceCapturedTimestamp { get; init; }
    public IReadOnlyList<CompletedMediaRead> RecentCompletedReads { get; init; } = Array.Empty<CompletedMediaRead>();
}

// Shared by all Media Foundation reader clones. Measures consumer reads, not
// torrent traffic; no I/O, logging, or extra serialization of reads happens here.
public sealed class MediaReadDiagnostics
{
    public const int MaximumActiveReadDetails = 8;
    public const int MaximumCompletedReadDetails = 16;
    public const double SlowReadThresholdMilliseconds = 250;
    private readonly object gate = new();
    private readonly TimeProvider clock;
    private readonly record struct PendingRead(long Timestamp, long ViewId, long Generation,
        long Position, int RequestedBytes, string Stage)
    {
        public long? SourceStartedTimestamp { get; init; }
        public ulong? FirstNativeReadId { get; init; }
        public ulong? LastNativeReadId { get; init; }
        public int NativeReadCount { get; init; }
        public long? LastNativePosition { get; init; }
        public int? LastNativeRequestedBytes { get; init; }
    }
    private readonly Dictionary<long, PendingRead> active = new();
    private readonly Queue<CompletedMediaRead> recentCompleted = new(MaximumCompletedReadDetails);
    private readonly long traceOriginTimestamp;
    private readonly DateTimeOffset traceOriginUtc;
    private long completionSequence;
    private long nextId;
    private long completedReads;
    private long completedBytes;
    private long failedReads;
    private long canceledReads;
    private long slowReads;
    private double maximumReadMilliseconds;
    private long? lastCompletion;
    private long? firstDataCompletion;
    private double totalReadMilliseconds;
    private long callerCanceledReads;
    private long seekCanceledReads;
    private long viewDisposedCanceledReads;
    private long ownerDisposedCanceledReads;
    private long sourceCanceledReads;
    private long staleCompletionReads;

    public MediaReadDiagnostics(TimeProvider? clock = null)
    {
        this.clock = clock ?? TimeProvider.System;
        traceOriginTimestamp = this.clock.GetTimestamp();
        traceOriginUtc = this.clock.GetUtcNow();
    }

    internal long Begin(long position, long viewId = 0, long generation = 0, int requestedBytes = 0)
    {
        lock (gate)
        {
            long id = ++nextId;
            active.Add(id, new PendingRead(clock.GetTimestamp(), viewId, generation,
                position, requestedBytes, "queued"));
            return id;
        }
    }

    internal void SourceReadStarted(long id, long position)
    {
        lock (gate)
            if (active.TryGetValue(id, out PendingRead read))
                active[id] = read with
                {
                    Position = position, Stage = "source_read",
                    SourceStartedTimestamp = clock.GetTimestamp(),
                };
    }

    internal void NativeReadStarted(long id, ulong nativeReadId, long position, int requestedBytes)
    {
        lock (gate)
            if (active.TryGetValue(id, out PendingRead read))
                active[id] = read with
                {
                    FirstNativeReadId = read.FirstNativeReadId ?? nativeReadId,
                    LastNativeReadId = nativeReadId,
                    NativeReadCount = read.NativeReadCount + 1,
                    LastNativePosition = position,
                    LastNativeRequestedBytes = requestedBytes,
                };
    }

    internal void End(long id, int bytes, MediaReadCancellation cancellation, bool staleCompletion = false)
    {
        lock (gate)
        {
            if (!active.Remove(id, out var read))
                return;

            long now = clock.GetTimestamp();
            double elapsed = clock.GetElapsedTime(read.Timestamp, now).TotalMilliseconds;
            maximumReadMilliseconds = Math.Max(maximumReadMilliseconds, elapsed);
            totalReadMilliseconds += elapsed;
            if (elapsed >= SlowReadThresholdMilliseconds)
            {
                slowReads++;
                if (recentCompleted.Count == MaximumCompletedReadDetails)
                    recentCompleted.Dequeue();
                string outcome = cancellation != MediaReadCancellation.None
                    ? "canceled_" + cancellation.ToString().ToLowerInvariant()
                    : bytes < 0 ? "failed" : bytes == 0 ? "eof" : "delivered";
                recentCompleted.Enqueue(new CompletedMediaRead(++completionSequence,
                    id, read.ViewId, read.Generation, read.Position, read.RequestedBytes,
                    bytes, read.Timestamp, read.SourceStartedTimestamp, now, elapsed,
                    read.Stage, outcome, staleCompletion, read.FirstNativeReadId,
                    read.LastNativeReadId, read.NativeReadCount,
                    read.LastNativePosition, read.LastNativeRequestedBytes));
            }
            if (cancellation != MediaReadCancellation.None)
            {
                canceledReads++;
                switch (cancellation)
                {
                    case MediaReadCancellation.Caller: callerCanceledReads++; break;
                    case MediaReadCancellation.Seek: seekCanceledReads++; break;
                    case MediaReadCancellation.ViewDisposed: viewDisposedCanceledReads++; break;
                    case MediaReadCancellation.OwnerDisposed: ownerDisposedCanceledReads++; break;
                    case MediaReadCancellation.Source: sourceCanceledReads++; break;
                }
                if (staleCompletion)
                    staleCompletionReads++;
            }
            else if (bytes < 0)
                failedReads++;
            else
            {
                completedReads++;
                completedBytes += bytes;
                lastCompletion = now;
                if (bytes > 0)
                    firstDataCompletion ??= now;
            }
        }
    }

    public MediaReadSnapshot Capture()
    {
        lock (gate)
        {
            long now = clock.GetTimestamp();
            long? oldest = null;
            long? position = null;
            // Keep only the oldest bounded set, even when an unusual native
            // consumer queues many reads. Capture does no source or disk I/O.
            var details = new List<ActiveMediaRead>(MaximumActiveReadDetails);
            foreach (var pair in active)
            {
                PendingRead read = pair.Value;
                if (!oldest.HasValue || read.Timestamp < oldest.Value)
                {
                    oldest = read.Timestamp;
                    position = read.Position;
                }
                int insert = 0;
                while (insert < details.Count && details[insert].ReadId < pair.Key)
                    insert++;
                if (insert < MaximumActiveReadDetails)
                {
                    details.Insert(insert, new ActiveMediaRead(pair.Key, read.ViewId,
                        read.Generation, read.Position, read.RequestedBytes,
                        clock.GetElapsedTime(read.Timestamp, now).TotalMilliseconds, read.Stage)
                    {
                        FirstNativeReadId = read.FirstNativeReadId,
                        LastNativeReadId = read.LastNativeReadId,
                        NativeReadCount = read.NativeReadCount,
                    });
                    if (details.Count > MaximumActiveReadDetails)
                        details.RemoveAt(MaximumActiveReadDetails);
                }
            }

            return new MediaReadSnapshot(
                completedReads, completedBytes, failedReads, canceledReads, slowReads,
                maximumReadMilliseconds, active.Count,
                oldest.HasValue ? clock.GetElapsedTime(oldest.Value, now).TotalMilliseconds : null,
                position,
                lastCompletion.HasValue
                    ? clock.GetElapsedTime(lastCompletion.Value, now).TotalMilliseconds
                    : null)
            {
                FirstDataCompletionAgeMilliseconds = firstDataCompletion.HasValue
                    ? clock.GetElapsedTime(firstDataCompletion.Value, now).TotalMilliseconds : null,
                TotalReadMilliseconds = totalReadMilliseconds,
                ActiveReadDetails = details.AsReadOnly(),
                TruncatedActiveReads = Math.Max(0, active.Count - details.Count),
                CallerCanceledReads = callerCanceledReads,
                SeekCanceledReads = seekCanceledReads,
                ViewDisposedCanceledReads = viewDisposedCanceledReads,
                OwnerDisposedCanceledReads = ownerDisposedCanceledReads,
                SourceCanceledReads = sourceCanceledReads,
                StaleCompletionReads = staleCompletionReads,
                TraceOriginTimestamp = traceOriginTimestamp,
                TraceOriginUtc = traceOriginUtc,
                TraceTimestampFrequency = clock.TimestampFrequency,
                TraceCapturedTimestamp = now,
                RecentCompletedReads = recentCompleted.ToArray(),
            };
        }
    }
}
