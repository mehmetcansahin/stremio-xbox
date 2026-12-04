using System;
using System.Threading;

namespace Stremio.Playback;

/// <summary>
/// A start of the player still waiting on an addon or the network: the next
/// episode's stream lookup, or a source opening. A close cancels it and
/// waits for it to end. A shutdown (a suspend or a hidden window) retires
/// it: its token is cancelled and it is no longer current, so its answer,
/// even one that ignored the token, cannot open the player, and a later
/// start neither waits for it nor is cleared by its end. UI thread only.
/// </summary>
internal sealed class PendingPlayerStart
{
    private Lease? current;

    /// <summary>Whether a start began that has neither ended nor been retired.</summary>
    public bool IsPending => current is not null;

    /// <summary>Whether the pending start was cancelled and has not ended yet.</summary>
    public bool IsCancellationRequested => current?.Token.IsCancellationRequested == true;

    /// <summary>
    /// Begins a start that <paramref name="token"/> cancels too. A start
    /// still pending is retired first.
    /// </summary>
    public Lease Begin(CancellationToken token)
    {
        Retire();
        current = new Lease(this, token);
        return current;
    }

    /// <summary>Cancels the pending start; it stays pending until it ends.</summary>
    public void Cancel() => current?.Cancel();

    /// <summary>Cancels the pending start and lets it go.</summary>
    public void Retire()
    {
        Lease? retired = current;
        current = null;
        retired?.Cancel();
    }

    public sealed class Lease : IDisposable
    {
        private readonly PendingPlayerStart owner;
        private readonly CancellationTokenSource cancellation;

        internal Lease(PendingPlayerStart owner, CancellationToken token)
        {
            this.owner = owner;
            cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        }

        public CancellationToken Token => cancellation.Token;

        /// <summary>
        /// Whether no shutdown or later start retired this one: only a
        /// current start may act on what it waited for.
        /// </summary>
        public bool IsCurrent => ReferenceEquals(owner.current, this);

        internal void Cancel() => cancellation.Cancel();

        /// <summary>Ends the start; a later start stays pending.</summary>
        public void Dispose()
        {
            if (IsCurrent)
                owner.current = null;
            cancellation.Dispose();
        }
    }
}
