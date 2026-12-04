using System;

namespace Stremio.Playback;

public enum PlaybackSurfaceProbeOwnedCommandKind
{
    InitialPlay, Toggle, Pause, SystemPlay, SystemPause, Other,
}
public enum PlaybackSurfaceProbeOwnedCommandPhase
{
    Unknown, Queued, Boundary, Pending, Returned, Failed, Superseded, Retired,
}
public enum PlaybackSurfaceProbeOwnedCommandFailure
{
    AlreadyHandled, DispositionUnavailable, DispatchRejected, ActionFailed, UnsafeClock,
    OrdinalOverflow, OtherSystemCommand, Seek, Stop,
}
public readonly record struct PlaybackSurfaceProbeOwnedCommandObservation(
    long Generation, long BufferObservationGeneration, long TimestampFrequency, bool Retired,
    long LatestArrivalOrdinal, PlaybackSurfaceProbeOwnedCommandKind? LatestArrivalKind, long? LatestArrivalTimestamp,
    long LatestExecutionOrdinal, PlaybackSurfaceProbeOwnedCommandPhase ExecutionPhase,
    long? CommandStartedTimestamp, long? CommandCompletedTimestamp, long? ObservedTimestamp,
    bool AutomaticAttemptConsumed, bool PendingPause, PlaybackSurfaceProbeOwnedCommandFailure? FailureReason);

// One QA owner. Locks protect only copied managed state; no callback, WinRT
// getter, clock, publication or dispatcher operation runs while the lock is held.
internal sealed class PlaybackSurfaceProbeOwnedCommandCoordinator<TOwner> where TOwner : class
{
    private readonly object gate = new();
    private readonly TOwner owner;
    private readonly long generation, frequency;
    private long epoch, ordinal, executionOrdinal;
    private Receipt? latest;
    private Lease? active;
    private DispatchTicket? dispatchTicket;
    private bool retired, automaticConsumed;
    private bool compatibilityRestorationReplayConsumed;
    private PlaybackSurfaceProbeOwnedCommandPhase phase;
    private PlaybackSurfaceProbeOwnedCommandFailure? failure;
    private long? started, completed, observed;

    internal sealed class Receipt
    {
        internal Receipt(TOwner owner, long epoch, long ordinal, PlaybackSurfaceProbeOwnedCommandKind kind,
            PlaybackSurfaceProbeRequestedPlayback request, PlaybackSurfaceProbeRequestReason? reason)
            => (Owner, Epoch, Ordinal, Kind, Request, Reason) = (owner, epoch, ordinal, kind, request, reason);
        internal TOwner Owner { get; }
        internal long Epoch { get; }
        internal long Ordinal { get; }
        internal PlaybackSurfaceProbeOwnedCommandKind Kind { get; }
        internal PlaybackSurfaceProbeRequestedPlayback Request { get; private set; }
        internal PlaybackSurfaceProbeRequestReason? Reason { get; }
        internal PlaybackSurfaceProbeOwnedCommandPhase Phase { get; private set; }
        internal long? Timestamp { get; private set; }
        internal bool Claimed { get; private set; }
        internal PlaybackSurfaceProbeOwnedCommandFailure? Failure { get; private set; }
        internal void Select(PlaybackSurfaceProbeRequestedPlayback request) => Request = request;
        internal void Disposition(bool claimed, PlaybackSurfaceProbeOwnedCommandPhase value,
            PlaybackSurfaceProbeOwnedCommandFailure? reason = null) => (Claimed, Phase, Failure) = (claimed, value, reason);
        internal void Stamp(long value) => Timestamp = value;
    }

    internal sealed class Lease : IDisposable
    {
        private readonly PlaybackSurfaceProbeOwnedCommandCoordinator<TOwner> coordinator;
        internal Lease(PlaybackSurfaceProbeOwnedCommandCoordinator<TOwner> coordinator, Receipt? receipt, bool automatic)
            => (this.coordinator, Receipt, Automatic) = (coordinator, receipt, automatic);
        internal Receipt? Receipt { get; }
        internal bool Automatic { get; }
        public void Dispose() => coordinator.Exit(this);
    }

    private sealed record DispatchTicket(Receipt Receipt);

    internal PlaybackSurfaceProbeOwnedCommandCoordinator(TOwner owner, long generation, long epoch, long frequency)
    {
        ArgumentNullException.ThrowIfNull(owner);
        if (generation <= 0 || epoch < 0 || frequency <= 0) throw new ArgumentOutOfRangeException(nameof(generation));
        (this.owner, this.generation, this.epoch, this.frequency) = (owner, generation, epoch, frequency);
    }

    // This is the first operation for a received system command. It does not
    // discover ownership through delegates or access the event args or a clock.
    internal Receipt? ReserveArrival(TOwner capturedOwner, PlaybackSurfaceProbeOwnedCommandKind kind,
        PlaybackSurfaceProbeRequestedPlayback request = PlaybackSurfaceProbeRequestedPlayback.Unknown,
        PlaybackSurfaceProbeRequestReason? reason = null)
    {
        lock (gate) return Reserve(capturedOwner, kind, request, reason);
    }

    private Receipt? Reserve(TOwner capturedOwner, PlaybackSurfaceProbeOwnedCommandKind kind,
        PlaybackSurfaceProbeRequestedPlayback request, PlaybackSurfaceProbeRequestReason? reason)
    {
        if (retired || !ReferenceEquals(capturedOwner, owner)) return null;
        if (ordinal == long.MaxValue)
        {
            RetireCore(PlaybackSurfaceProbeOwnedCommandFailure.OrdinalOverflow);
            return null;
        }
        if (latest is { Phase: PlaybackSurfaceProbeOwnedCommandPhase.Unknown or PlaybackSurfaceProbeOwnedCommandPhase.Queued } old)
            old.Disposition(false, PlaybackSurfaceProbeOwnedCommandPhase.Superseded);
        latest = new(owner, epoch, ++ordinal, kind, request, reason);
        failure = null;
        phase = PlaybackSurfaceProbeOwnedCommandPhase.Unknown;
        if (request == PlaybackSurfaceProbeRequestedPlayback.Pause || kind == PlaybackSurfaceProbeOwnedCommandKind.Other)
            automaticConsumed = true;
        return latest;
    }

    internal bool IsBaseCurrent(Receipt receipt)
    {
        lock (gate) return BaseCurrent(receipt);
    }
    private bool BaseCurrent(Receipt receipt) => !retired && ReferenceEquals(receipt.Owner, owner) && receipt.Epoch == epoch;
    internal bool IsCurrent(Receipt receipt)
    {
        lock (gate) return Current(receipt);
    }
    private bool Current(Receipt receipt) => BaseCurrent(receipt) && ReferenceEquals(receipt, latest);
    internal bool IsOwner(TOwner capturedOwner, long capturedEpoch)
    {
        lock (gate) return !retired && ReferenceEquals(capturedOwner, owner) && capturedEpoch == epoch;
    }
    internal long Epoch { get { lock (gate) return epoch; } }

    // The delegates exist only on this synchronous stack. None is retained.
    // A superseded event must still suppress its own default action, while its
    // old result must never retire or overwrite the newer pending command.
    internal void DispositionSystem(Receipt receipt, Func<bool> baseOwnerCurrent,
        Func<bool> handled, Action suppressDefault)
    {
        bool Base()
        {
            if (!IsBaseCurrent(receipt)) return false;
            bool value = baseOwnerCurrent();
            return value && IsBaseCurrent(receipt);
        }
        try
        {
            if (!Base()) { Fail(receipt, PlaybackSurfaceProbeOwnedCommandFailure.DispositionUnavailable); return; }
            bool alreadyHandled = handled();
            if (!Base()) { Fail(receipt, PlaybackSurfaceProbeOwnedCommandFailure.DispositionUnavailable); return; }
            if (alreadyHandled) { Fail(receipt, PlaybackSurfaceProbeOwnedCommandFailure.AlreadyHandled); return; }
            suppressDefault();
            if (!Base()) { Fail(receipt, PlaybackSurfaceProbeOwnedCommandFailure.DispositionUnavailable); return; }
            Claim(receipt, receipt.Request);
        }
        catch (Exception) { Fail(receipt, PlaybackSurfaceProbeOwnedCommandFailure.DispositionUnavailable); }
    }

    internal bool Claim(Receipt receipt, PlaybackSurfaceProbeRequestedPlayback request)
    {
        lock (gate)
        {
            if (!Current(receipt)) { receipt.Disposition(false, PlaybackSurfaceProbeOwnedCommandPhase.Superseded); return false; }
            if (request == PlaybackSurfaceProbeRequestedPlayback.Unknown && receipt.Kind != PlaybackSurfaceProbeOwnedCommandKind.Toggle) return false;
            receipt.Select(request);
            receipt.Disposition(true, PlaybackSurfaceProbeOwnedCommandPhase.Queued);
            phase = PlaybackSurfaceProbeOwnedCommandPhase.Queued;
            if (request == PlaybackSurfaceProbeRequestedPlayback.Pause) automaticConsumed = true;
            return true;
        }
    }

    internal bool SelectActive(Lease lease, PlaybackSurfaceProbeRequestedPlayback request)
    {
        lock (gate)
        {
            if (!ReferenceEquals(active, lease) || lease.Receipt is not { } receipt || !Current(receipt) ||
                request == PlaybackSurfaceProbeRequestedPlayback.Unknown) return false;
            receipt.Select(request);
            if (request == PlaybackSurfaceProbeRequestedPlayback.Pause) automaticConsumed = true;
            return true;
        }
    }

    internal void Fail(Receipt receipt, PlaybackSurfaceProbeOwnedCommandFailure reason)
    {
        lock (gate)
        {
            receipt.Disposition(false, PlaybackSurfaceProbeOwnedCommandPhase.Failed, reason);
            if (!Current(receipt)) return;
            phase = PlaybackSurfaceProbeOwnedCommandPhase.Failed;
            failure = reason;
            automaticConsumed = true;
        }
    }

    internal bool StampArrival(Receipt receipt, long timestamp)
    {
        lock (gate)
        {
            if (!Current(receipt)) return false;
            if (receipt.Timestamp is not null) return false;
            if (!SafeTimestamp(timestamp)) { Fail(receipt, PlaybackSurfaceProbeOwnedCommandFailure.UnsafeClock); return false; }
            receipt.Stamp(timestamp);
            observed = timestamp;
            return true;
        }
    }
    private bool SafeTimestamp(long timestamp) => timestamp >= 0 && timestamp < long.MaxValue && (observed is null || timestamp >= observed);

    internal bool TryEnterBoundary(TOwner capturedOwner, out Lease? lease)
    {
        lock (gate)
        {
            lease = null;
            if (retired || !ReferenceEquals(capturedOwner, owner) || active is not null) return false;
            active = lease = new(this, null, false);
            phase = PlaybackSurfaceProbeOwnedCommandPhase.Boundary;
            return true;
        }
    }
    internal bool TryEnterPending(out Lease? lease)
    {
        lock (gate)
        {
            lease = null;
            if (active is not null || latest is not { Claimed: true, Phase: PlaybackSurfaceProbeOwnedCommandPhase.Queued } receipt ||
                !Current(receipt)) return false;
            active = lease = new(this, receipt, false);
            receipt.Disposition(true, PlaybackSurfaceProbeOwnedCommandPhase.Pending);
            phase = PlaybackSurfaceProbeOwnedCommandPhase.Pending;
            executionOrdinal = receipt.Ordinal;
            started = completed = null;
            return true;
        }
    }

    internal bool TryEnterAutomatic(out Lease? lease)
    {
        lock (gate)
        {
            lease = null;
            if (active is not null || automaticConsumed || latest is not { Claimed: true,
                Phase: PlaybackSurfaceProbeOwnedCommandPhase.Returned, Request: PlaybackSurfaceProbeRequestedPlayback.Play } receipt ||
                !Current(receipt)) return false;
            automaticConsumed = true; // Before any outward callback.
            active = lease = new(this, receipt, true);
            phase = PlaybackSurfaceProbeOwnedCommandPhase.Pending;
            executionOrdinal = receipt.Ordinal;
            started = completed = null;
            return true;
        }
    }

    // A compatibility startup may receive Pause then a new explicit Play
    // before its surface exists. Keep the QA token intact and consume one
    // distinct source-restoration replay from that actual current Play receipt.
    internal bool TryEnterCompatibilityRestorationReplay(out Lease? lease)
    {
        lock (gate)
        {
            lease = null;
            if (active is not null || compatibilityRestorationReplayConsumed || latest is not { Claimed: true,
                Phase: PlaybackSurfaceProbeOwnedCommandPhase.Returned, Request: PlaybackSurfaceProbeRequestedPlayback.Play } receipt ||
                !Current(receipt)) return false;
            compatibilityRestorationReplayConsumed = true;
            active = lease = new(this, receipt, true);
            phase = PlaybackSurfaceProbeOwnedCommandPhase.Pending;
            executionOrdinal = receipt.Ordinal;
            started = completed = null;
            return true;
        }
    }
    internal bool StampStarted(Lease lease, long timestamp)
    {
        lock (gate)
        {
            if (!ReferenceEquals(active, lease) || lease.Receipt is not { } receipt || !Current(receipt)) return false;
            if (receipt.Timestamp is null || timestamp < receipt.Timestamp || !SafeTimestamp(timestamp))
            { Fail(receipt, PlaybackSurfaceProbeOwnedCommandFailure.UnsafeClock); return false; }
            started = observed = timestamp;
            return true;
        }
    }
    internal bool Complete(Lease lease, bool genuinelyReturned, long timestamp)
    {
        lock (gate)
        {
            if (!ReferenceEquals(active, lease) || lease.Receipt is not { } receipt) return false;
            if (!Current(receipt))
            {
                receipt.Disposition(false, PlaybackSurfaceProbeOwnedCommandPhase.Superseded);
                phase = latest?.Phase ?? PlaybackSurfaceProbeOwnedCommandPhase.Retired;
                return false;
            }
            if (!SafeTimestamp(timestamp) || started is null) { Fail(receipt, PlaybackSurfaceProbeOwnedCommandFailure.UnsafeClock); return false; }
            completed = observed = timestamp;
            phase = genuinelyReturned ? PlaybackSurfaceProbeOwnedCommandPhase.Returned : PlaybackSurfaceProbeOwnedCommandPhase.Failed;
            if (!lease.Automatic) receipt.Disposition(true, phase,
                genuinelyReturned ? null : PlaybackSurfaceProbeOwnedCommandFailure.ActionFailed);
            if (!genuinelyReturned) { failure = PlaybackSurfaceProbeOwnedCommandFailure.ActionFailed; automaticConsumed = true; }
            return genuinelyReturned;
        }
    }
    private void Exit(Lease lease)
    {
        lock (gate)
        {
            if (!ReferenceEquals(active, lease)) return;
            active = null;
            if (retired) phase = PlaybackSurfaceProbeOwnedCommandPhase.Retired;
            else if (lease.Receipt is null) phase = latest?.Phase ?? PlaybackSurfaceProbeOwnedCommandPhase.Unknown;
            else if (latest?.Phase == PlaybackSurfaceProbeOwnedCommandPhase.Pending)
                Fail(latest, PlaybackSurfaceProbeOwnedCommandFailure.ActionFailed);
        }
    }

    internal bool TryReserveDispatch(out object? ticket)
    {
        lock (gate)
        {
            ticket = null;
            if (retired || active is not null || dispatchTicket is not null || latest is not { Claimed: true,
                Phase: PlaybackSurfaceProbeOwnedCommandPhase.Queued }) return false;
            dispatchTicket = new DispatchTicket(latest);
            ticket = dispatchTicket;
            return true;
        }
    }
    internal bool TakeDispatch(object ticket)
    {
        lock (gate)
        {
            if (!ReferenceEquals(dispatchTicket, ticket)) return false;
            dispatchTicket = null;
            return !retired;
        }
    }
    internal bool RejectDispatch(object ticket)
    {
        lock (gate)
        {
            if (!ReferenceEquals(dispatchTicket, ticket)) return false;
            var failed = dispatchTicket.Receipt;
            dispatchTicket = null;
            Fail(failed, PlaybackSurfaceProbeOwnedCommandFailure.DispatchRejected);
            // A newer input that shared this in-flight dispatch gets its own
            // attempt. Never retry the same failed command.
            return latest is { Claimed: true, Phase: PlaybackSurfaceProbeOwnedCommandPhase.Queued } current &&
                !ReferenceEquals(current, failed) && Current(current);
        }
    }
    internal void AdvanceEpoch(long value)
    {
        lock (gate)
        {
            if (retired) return;
            automaticConsumed = true;
            dispatchTicket = null;
            if (latest is { } receipt) receipt.Disposition(false, PlaybackSurfaceProbeOwnedCommandPhase.Retired);
            latest = null;
            failure = PlaybackSurfaceProbeOwnedCommandFailure.Seek;
            phase = PlaybackSurfaceProbeOwnedCommandPhase.Retired;
            if (value < epoch || value < 0) RetireCore(PlaybackSurfaceProbeOwnedCommandFailure.Seek);
            else epoch = value;
            // The in-flight action lease survives the epoch change. Fresh
            // controls cannot nest inside old native work.
        }
    }
    internal void Retire(PlaybackSurfaceProbeOwnedCommandFailure reason)
    {
        lock (gate) RetireCore(reason);
    }
    private void RetireCore(PlaybackSurfaceProbeOwnedCommandFailure reason)
    {
        retired = automaticConsumed = true;
        dispatchTicket = null;
        if (latest is { } receipt) receipt.Disposition(false, PlaybackSurfaceProbeOwnedCommandPhase.Retired);
        phase = PlaybackSurfaceProbeOwnedCommandPhase.Retired;
        failure = reason;
    }
    internal PlaybackSurfaceProbeOwnedCommandObservation Capture()
    {
        lock (gate) return new(generation, epoch, frequency, retired, ordinal, latest?.Kind, latest?.Timestamp,
            executionOrdinal, phase, started, completed, observed, automaticConsumed,
            latest is { Claimed: true, Request: PlaybackSurfaceProbeRequestedPlayback.Pause,
                Phase: PlaybackSurfaceProbeOwnedCommandPhase.Queued or PlaybackSurfaceProbeOwnedCommandPhase.Pending }, failure);
    }
}
