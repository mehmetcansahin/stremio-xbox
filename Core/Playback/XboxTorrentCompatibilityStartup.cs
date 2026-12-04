using System;
using System.Threading;
using System.Threading.Tasks;
using Stremio.Torrents;

namespace Stremio.Playback;

internal static class XboxTorrentCompatibilityStartupSelection
{
    internal static bool BuildEnabled
    {
        get
        {
#if STREMIO_XBOX_TORRENT_COMPATIBILITY_STARTUP
            return true;
#else
            return false;
#endif
        }
    }

    internal static bool IsEligible(bool enabled, string deviceFamily, TorrentExperimentPreset preset,
        bool hasTorrentBufferSource, TimeSpan? initialPosition, PlaybackSurfaceProbeMode explicitProbeMode) =>
        enabled && string.Equals(deviceFamily, "Windows.Xbox", StringComparison.Ordinal) &&
        preset == TorrentExperimentPreset.Control && hasTorrentBufferSource &&
        (initialPosition is null || initialPosition <= TimeSpan.Zero) &&
        explicitProbeMode == PlaybackSurfaceProbeMode.Ordinary;
}

internal enum XboxTorrentCompatibilityStartupPhase { Pending, Ready, Failed, Retired }
internal enum XboxTorrentCompatibilityCommandSuppression { NotPending, Suppressed, AlreadyHandled, Unavailable }

// Only managed state is protected by this lock. Event args, clocks and player
// callbacks always execute outside it and are checked again after reentry.
internal sealed class XboxTorrentCompatibilityStartup
{
    private readonly object gate = new();
    private readonly object owner;
    private readonly long generation, epoch;
    private XboxTorrentCompatibilityStartupPhase phase;
    private bool pendingCommandFailure;
    private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal XboxTorrentCompatibilityStartup(object owner, long generation, long epoch)
    {
        ArgumentNullException.ThrowIfNull(owner);
        if (generation <= 0 || epoch < 0) throw new ArgumentOutOfRangeException(nameof(generation));
        (this.owner, this.generation, this.epoch) = (owner, generation, epoch);
    }

    private bool Matches(object candidate, long candidateGeneration, long candidateEpoch) =>
        ReferenceEquals(owner, candidate) && generation == candidateGeneration && epoch == candidateEpoch;

    internal bool IsPending(object candidate, long candidateGeneration, long candidateEpoch)
    {
        lock (gate) return Matches(candidate, candidateGeneration, candidateEpoch) &&
            phase == XboxTorrentCompatibilityStartupPhase.Pending;
    }

    internal bool RequiresProgressObservation(object candidate, long candidateGeneration, long candidateEpoch,
        bool mediaOpenedBeforeReads) => mediaOpenedBeforeReads && IsPending(candidate, candidateGeneration, candidateEpoch);

    // An event-argument failure may arrive off the UI thread. Keep only managed
    // failure authority here, so a rejected UI post can still be consumed by the
    // existing playback timer without retaining any event args or COM callbacks.
    internal bool RequestCommandFailure(object candidate, long candidateGeneration, long candidateEpoch)
    {
        lock (gate)
        {
            if (!Matches(candidate, candidateGeneration, candidateEpoch) || phase != XboxTorrentCompatibilityStartupPhase.Pending)
                return false;
            pendingCommandFailure = true;
            return true;
        }
    }

    internal bool HasPendingCommandFailure(object candidate, long candidateGeneration, long candidateEpoch)
    {
        lock (gate) return pendingCommandFailure && Matches(candidate, candidateGeneration, candidateEpoch) &&
            phase == XboxTorrentCompatibilityStartupPhase.Pending;
    }

    internal bool BlocksSeek(object candidate, long candidateGeneration, long candidateEpoch)
    {
        lock (gate) return Matches(candidate, candidateGeneration, candidateEpoch) &&
            phase is XboxTorrentCompatibilityStartupPhase.Pending or XboxTorrentCompatibilityStartupPhase.Failed;
    }

    internal bool TryComplete(object candidate, long candidateGeneration, long candidateEpoch)
    {
        lock (gate)
        {
            if (!Matches(candidate, candidateGeneration, candidateEpoch) || phase != XboxTorrentCompatibilityStartupPhase.Pending || pendingCommandFailure)
                return false;
            phase = XboxTorrentCompatibilityStartupPhase.Ready;
        }
        completion.TrySetResult();
        return true;
    }

    internal bool TryFail(object candidate, long candidateGeneration, long candidateEpoch, Exception? error = null)
    {
        lock (gate)
        {
            if (!Matches(candidate, candidateGeneration, candidateEpoch) || phase != XboxTorrentCompatibilityStartupPhase.Pending)
                return false;
            phase = XboxTorrentCompatibilityStartupPhase.Failed;
        }
        completion.TrySetException(error ?? new InvalidOperationException("Playback could not start."));
        return true;
    }

    internal Task WaitForReadyAsync(object candidate, long candidateGeneration, long candidateEpoch,
        CancellationToken cancellationToken)
    {
        bool matches;
        lock (gate) matches = Matches(candidate, candidateGeneration, candidateEpoch);
        if (!matches) throw new InvalidOperationException("Playback startup ownership changed.");
        return AwaitReadyAsync(cancellationToken);
    }

    private async Task AwaitReadyAsync(CancellationToken cancellationToken)
    {
        await completion.Task.WaitAsync(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        bool ready;
        lock (gate) ready = phase == XboxTorrentCompatibilityStartupPhase.Ready;
        if (!ready) throw new OperationCanceledException("Playback startup retired.", cancellationToken);
    }

    internal void Retire()
    {
        lock (gate) phase = XboxTorrentCompatibilityStartupPhase.Retired;
        completion.TrySetCanceled();
    }

    internal XboxTorrentCompatibilityCommandSuppression SuppressPendingCommand(object candidate,
        long candidateGeneration, long candidateEpoch, Func<bool> ownerCurrent,
        Func<bool> handled, Action suppressDefault)
    {
        bool Current() => BlocksSeek(candidate, candidateGeneration, candidateEpoch) && ownerCurrent() &&
            BlocksSeek(candidate, candidateGeneration, candidateEpoch);
        if (!Current()) return XboxTorrentCompatibilityCommandSuppression.NotPending;
        try
        {
            bool alreadyHandled = handled();
            if (!Current()) return XboxTorrentCompatibilityCommandSuppression.NotPending;
            if (alreadyHandled) return XboxTorrentCompatibilityCommandSuppression.AlreadyHandled;
            suppressDefault();
            return Current() ? XboxTorrentCompatibilityCommandSuppression.Suppressed :
                XboxTorrentCompatibilityCommandSuppression.NotPending;
        }
        catch (Exception)
        {
            return Current() ? XboxTorrentCompatibilityCommandSuppression.Unavailable :
                XboxTorrentCompatibilityCommandSuppression.NotPending;
        }
    }
}
