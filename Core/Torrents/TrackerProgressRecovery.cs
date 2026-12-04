using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Stremio.Torrents;

/// <summary>Try the permitted remaining trackers in bounded batches while payload progress stalls.</summary>
internal static class TrackerProgressRecovery
{
    internal static async Task RunAsync(
        IReadOnlyList<string> candidates,
        Func<CancellationToken, Task<long>> readProgress,
        Func<bool> completed,
        Func<string, CancellationToken, Task> announce,
        Action<string, string> record,
        CancellationToken cancellationToken,
        Func<TimeSpan, CancellationToken, Task>? delay = null,
        TimeSpan? attemptTimeout = null)
    {
        delay ??= Task.Delay;
        var remaining = new Queue<string>(candidates.Distinct(StringComparer.OrdinalIgnoreCase));
        long progress = await readProgress(cancellationToken).ConfigureAwait(false);
        while (remaining.Count > 0 && !completed())
        {
            await delay(TimeSpan.FromSeconds(10), cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (completed())
                return;
            long current = await readProgress(cancellationToken).ConfigureAwait(false);
            if (current > progress)
            {
                progress = current;
                continue;
            }

            var batch = new List<Task>(2);
            while (batch.Count < 2 && remaining.TryDequeue(out string? tracker))
                batch.Add(TryAnnounceAsync(tracker));
            await Task.WhenAll(batch).ConfigureAwait(false);
        }

        async Task TryAnnounceAsync(string tracker)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (completed())
                return;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(attemptTimeout ?? TimeSpan.FromSeconds(8));
            record(tracker, "started");
            try
            {
                await announce(tracker, timeout.Token).ConfigureAwait(false);
                record(tracker, "finished");
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                record(tracker, timeout.IsCancellationRequested ? "timeout" : "canceled");
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                record(tracker, error.GetType().Name);
            }
        }
    }
}
