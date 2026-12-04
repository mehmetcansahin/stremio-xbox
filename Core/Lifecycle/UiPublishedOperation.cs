using System;
using System.Threading;
using System.Threading.Tasks;

namespace Stremio.Lifecycle;

internal sealed class UiPublishedOperation
{
    private readonly object gate = new();
    private readonly Action<Action> schedule;
    private Task? current;

    public UiPublishedOperation(Action<Action> schedule)
    {
        ArgumentNullException.ThrowIfNull(schedule);
        this.schedule = schedule;
    }

    public Task? Current
    {
        get
        {
            lock (gate)
                return current;
        }
    }

    public Task RunAsync(Func<Task> operation)
    {
        ArgumentNullException.ThrowIfNull(operation);
        TaskCompletionSource completion;
        lock (gate)
        {
            if (current is not null)
                return current;

            completion = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            current = completion.Task;
        }

        try
        {
            schedule(() => _ = ExecuteAsync(operation, completion));
        }
        catch (Exception error)
        {
            completion.TrySetException(error);
        }

        return completion.Task;
    }

    public bool TryReset(Task operation)
    {
        ArgumentNullException.ThrowIfNull(operation);
        lock (gate)
        {
            if (!operation.IsCompleted || !ReferenceEquals(current, operation))
                return false;

            current = null;
            return true;
        }
    }

    private static async Task ExecuteAsync(
        Func<Task> operation,
        TaskCompletionSource completion)
    {
        try
        {
            await operation();
            completion.TrySetResult();
        }
        catch (Exception error)
        {
            completion.TrySetException(error);
        }
    }
}

internal static class SuspensionCleanupTimeout
{
    public static readonly TimeSpan MaximumCleanup = TimeSpan.FromSeconds(4);

    /// <summary>
    /// Kept free before the suspend deadline for the QA log flush and
    /// <c>SuspendingDeferral.Complete</c>.
    /// </summary>
    public static readonly TimeSpan CompletionReserve = TimeSpan.FromMilliseconds(500);

    /// <summary>
    /// How long suspension may wait for cleanup: at most
    /// <see cref="MaximumCleanup"/>, and never into the reserve before
    /// <paramref name="deadline"/>, so the deferral completes in time.
    /// </summary>
    public static TimeSpan GetBudget(DateTimeOffset deadline, DateTimeOffset now)
    {
        TimeSpan remaining = deadline - now - CompletionReserve;
        if (remaining <= TimeSpan.Zero)
            return TimeSpan.Zero;

        return remaining < MaximumCleanup ? remaining : MaximumCleanup;
    }

    public static async Task WaitAsync(Task cleanup, Task timeout)
    {
        ArgumentNullException.ThrowIfNull(cleanup);
        ArgumentNullException.ThrowIfNull(timeout);

        Task completed = await Task.WhenAny(cleanup, timeout).ConfigureAwait(false);
        if (ReferenceEquals(completed, cleanup))
            await cleanup.ConfigureAwait(false);
    }
}

internal sealed class LatestRequestGate
{
    private int generation;

    public int Begin() => Interlocked.Increment(ref generation);

    public bool IsCurrent(int candidate, CancellationToken cancellationToken) =>
        !cancellationToken.IsCancellationRequested &&
        Volatile.Read(ref generation) == candidate;
}

internal readonly record struct LatestRequest(
    int Generation,
    CancellationToken CancellationToken);

internal sealed class LatestRequestCancellation : IDisposable
{
    private readonly object synchronization = new();
    private readonly LatestRequestGate requestGate = new();
    private CancellationTokenSource? current;

    public LatestRequest Begin(CancellationToken cancellationToken)
    {
        var replacement = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken);
        int generation;
        CancellationTokenSource? retired;
        lock (synchronization)
        {
            generation = requestGate.Begin();
            retired = current;
            current = replacement;
        }
        retired?.Cancel();
        retired?.Dispose();
        return new LatestRequest(generation, replacement.Token);
    }

    public bool IsCurrent(LatestRequest request) =>
        requestGate.IsCurrent(request.Generation, request.CancellationToken);

    public void Dispose()
    {
        CancellationTokenSource? retired;
        lock (synchronization)
        {
            retired = current;
            current = null;
        }
        retired?.Cancel();
        retired?.Dispose();
    }
}
