using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Stremio.Networking;

/// <summary>
/// Runs a request whose worker cannot be stopped once started (a blocking
/// WinHTTP call on its own thread). Each attempt waits at most
/// <c>attemptTimeout</c>; an <see cref="HttpRequestException"/> before the
/// last attempt and a timed-out attempt are retried, the caller's
/// cancellation is not.
/// </summary>
public static class TimedAttemptRetry
{
    public static async Task<TResult> RunAsync<TResult>(
        int attempts,
        TimeSpan attemptTimeout,
        Func<CancellationToken, Task<TResult>> startWorker,
        CancellationToken cancellationToken,
        Action<int, HttpRequestException>? onRetry = null,
        Action<int>? onTimeout = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(attempts, 1);
        ArgumentNullException.ThrowIfNull(startWorker);

        for (int attempt = 1; attempt <= attempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Task<TResult> worker = startWorker(cancellationToken);
            Task timeout = Task.Delay(attemptTimeout, cancellationToken);
            Task completed = await Task.WhenAny(worker, timeout).ConfigureAwait(false);
            if (completed == worker)
            {
                try
                {
                    return await worker.ConfigureAwait(false);
                }
                catch (HttpRequestException exception) when (attempt < attempts)
                {
                    onRetry?.Invoke(attempt, exception);
                    continue;
                }
            }
            ObserveAbandonedWorker(worker);
            cancellationToken.ThrowIfCancellationRequested();
            onTimeout?.Invoke(attempt);
        }

        throw new TimeoutException(
            $"The HTTP request timed out after {attempts} attempts.");
    }

    // The abandoned worker still finishes on its own thread, usually faulted
    // (a WinHTTP error, or the OperationCanceledException of its own request
    // timeout). Nobody awaits it, so observe the fault here; otherwise it is
    // reported to TaskScheduler.UnobservedTaskException when collected.
    private static void ObserveAbandonedWorker(Task worker) =>
        _ = worker.ContinueWith(
            static task => _ = task.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
}
