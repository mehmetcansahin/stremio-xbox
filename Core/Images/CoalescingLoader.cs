using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Stremio.Images;

/// <summary>
/// Runs one load per key at a time and shares it with every caller that asks
/// for the same key meanwhile. Each caller waits with its own cancellation
/// token. The shared load is cancelled only once every caller waiting on it
/// has cancelled, so one caller giving up does not fail the others.
/// </summary>
/// <remarks>
/// Awaits keep the caller's context: the image pipeline starts loads on the
/// UI thread, and cancelling there keeps the load's cancellation callbacks
/// on the thread they ran on before.
/// </remarks>
internal sealed class CoalescingLoader<TValue>
{
    private readonly object synchronization = new();
    private readonly Dictionary<string, SharedLoad> loads =
        new(StringComparer.Ordinal);

    public Task<TValue> LoadAsync(
        string key,
        Func<CancellationToken, Task<TValue>> load,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(load);

        SharedLoad? shared;
        bool start = false;
        lock (synchronization)
        {
            if (!loads.TryGetValue(key, out shared))
            {
                shared = new SharedLoad();
                loads.Add(key, shared);
                start = true;
            }
            shared.Waiters++;
        }

        if (start)
            _ = RunAsync(key, shared, load);
        return WaitAsync(key, shared, cancellationToken);
    }

    private async Task RunAsync(
        string key,
        SharedLoad shared,
        Func<CancellationToken, Task<TValue>> load)
    {
        TValue? value = default;
        Exception? failure = null;
        try
        {
            value = await load(shared.Cancellation.Token);
        }
        catch (Exception error)
        {
            failure = error;
        }

        // Retire the entry before publishing, so a caller that arrives now
        // starts a new load instead of joining a finished or failed one.
        lock (synchronization)
            RemoveIfCurrent(key, shared);

        if (failure is OperationCanceledException cancellation)
            shared.Completion.TrySetCanceled(cancellation.CancellationToken);
        else if (failure is not null)
            shared.Completion.TrySetException(failure);
        else
            shared.Completion.TrySetResult(value!);
    }

    private async Task<TValue> WaitAsync(
        string key,
        SharedLoad shared,
        CancellationToken cancellationToken)
    {
        try
        {
            return await shared.Completion.Task.WaitAsync(cancellationToken);
        }
        finally
        {
            bool abandoned;
            lock (synchronization)
            {
                shared.Waiters--;
                abandoned = shared.Waiters == 0 &&
                    !shared.Completion.Task.IsCompleted;
                // A new caller must not join a load that is being cancelled.
                if (abandoned)
                    RemoveIfCurrent(key, shared);
            }

            // Outside the lock: cancellation callbacks run synchronously.
            if (abandoned)
                shared.Cancellation.Cancel();
        }
    }

    private void RemoveIfCurrent(string key, SharedLoad shared)
    {
        if (loads.TryGetValue(key, out SharedLoad? current) &&
            ReferenceEquals(current, shared))
        {
            loads.Remove(key);
        }
    }

    private sealed class SharedLoad
    {
        public TaskCompletionSource<TValue> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        // Never disposed: with no timer or linked token it holds nothing to
        // release, and disposing it could race the last waiter's Cancel.
        public CancellationTokenSource Cancellation { get; } = new();

        public int Waiters { get; set; }
    }
}
