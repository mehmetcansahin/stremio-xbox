using System;
using System.Collections.Generic;
namespace Stremio.Torrents
{
    /// <summary>
    /// Bounded request queue evidence. Block receipt is not a successful piece hash
    /// or media timeline progress. Peer numbers are local to this picker session.
    /// </summary>
    public sealed class StreamingRequestDiagnostics
    {
        public int AnchorPieceIndex { get; set; }
        public int RecoveryPieceIndex { get; set; }
        public int RangeStartPieceIndex { get; set; }
        public int RangeEndPieceIndex { get; set; }
        public long CurrentGeneration { get; set; }
        public int OutstandingRequests { get; set; }
        public int RequestsInRange { get; set; }
        public int RequestsOutsideWindow { get; set; }
        public long OldestRequestAgeMilliseconds { get; set; }
        public long OldestInRangeAgeMilliseconds { get; set; }
        public long TotalRequests { get; set; }
        public long TotalRecoveryRequests { get; set; }
        public long TotalReceivedBlocks { get; set; }
        public long TotalCancelledRequests { get; set; }
        public long TotalRejectedRequests { get; set; }
        public long TraceTimestampFrequency { get; set; }
        public long TraceCapturedTimestamp { get; set; }
        public long TraceFirstSequence { get; set; }
        public long TraceLastSequence { get; set; }
        // Cumulative ring overwrites, not necessarily consumer loss. Detect missing sequences against the cursor.
        public long TraceDroppedEvents { get; set; }
        public long TransportDroppedEvents { get; set; }
        public IReadOnlyList<StreamingRequestTraceEvent> TraceEvents { get; set; } = Array.Empty<StreamingRequestTraceEvent> ();
        public IReadOnlyList<StreamingBlockRequestDiagnostics> Requests { get; set; } = Array.Empty<StreamingBlockRequestDiagnostics> ();
    }

    public sealed class StreamingBlockRequestDiagnostics
    {
        public int PieceIndex { get; set; }
        public int BlockIndex { get; set; }
        public int PeerNumber { get; set; }
        public long Generation { get; set; }
        public long AgeMilliseconds { get; set; }
        public int QueueDepth { get; set; }
        public long DownloadSpeed { get; set; }
        public bool IsChoking { get; set; }
        public bool IsDuplicate { get; set; }
        public int CopyCount { get; set; }
        public long RequestId { get; set; }
        public long EnqueuedTimestamp { get; set; }
        public long? SendStartedTimestamp { get; set; }
        public long? SendCompletedTimestamp { get; set; }
    }

    /// <summary>Immutable after capture. Sequence is insertion order; asynchronous transport timestamps may precede it.</summary>
    public sealed class StreamingRequestTraceEvent
    {
        public long Sequence { get; set; }
        public long Timestamp { get; set; }
        public string Kind { get; set; } = "";
        public string Reason { get; set; } = "";
        public long RequestId { get; set; }
        public long HashAttemptId { get; set; }
        public int PieceIndex { get; set; } = -1;
        public int BlockIndex { get; set; } = -1;
        public int PeerNumber { get; set; }
        public long Generation { get; set; }
        public long? EnqueuedTimestamp { get; set; }
        public long? SendStartedTimestamp { get; set; }
        public long? SendCompletedTimestamp { get; set; }
        public int AnchorPieceIndex { get; set; } = -1;
        public int RecoveryPieceIndex { get; set; } = -1;
        public long QuietMilliseconds { get; set; } = -1;
        public long ThresholdMilliseconds { get; set; } = -1;
        public long OldestRequestAgeMilliseconds { get; set; }
        public long OldestRequestId { get; set; }
        public int OldestBlockIndex { get; set; } = -1;
        public int OldestCopies { get; set; }
        public bool PeerOwnsOldest { get; set; }
        public long ProgressTimestamp { get; set; }
        public int QueueDepth { get; set; }
        public int MaxPendingRequests { get; set; }
        public int AdaptiveRequestLimit { get; set; }
        public bool CanRequestMore { get; set; }
        public bool HasPiece { get; set; }
        public bool IsChoking { get; set; }
        public bool SupportsFastPeer { get; set; }
        public bool AllowedFast { get; set; }
        public int RepeatedHashFails { get; set; }
        public int Copies { get; set; }
        public long PeerCooldownMilliseconds { get; set; }
        public int RecoveryBudgetRemaining { get; set; }
        public bool IsDuplicate { get; set; }
        public bool? HashPassed { get; set; }
    }
}
