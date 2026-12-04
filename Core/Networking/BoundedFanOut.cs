using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Stremio.Networking;

/// <summary>
/// Loads one result per item with a bounded number of requests in flight.
/// A failed item is left out instead of failing the whole batch, so one
/// unreachable addon response cannot blank a view built from many items.
/// Cancellation of the caller's token still propagates.
/// </summary>
public static class BoundedFanOut
{
    public static async Task<IReadOnlyList<(TItem Item, TResult Result)>> LoadAsync<TItem, TResult>(
        IReadOnlyList<TItem> items,
        int maximumConcurrency,
        Func<TItem, CancellationToken, Task<TResult>> load,
        CancellationToken cancellationToken,
        Action<TItem, Exception>? onFailure = null)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(load);
        ArgumentOutOfRangeException.ThrowIfLessThan(maximumConcurrency, 1);

        using var gate = new SemaphoreSlim(maximumConcurrency, maximumConcurrency);
        var loaded = new (bool Succeeded, TResult Result)[items.Count];
        var requests = new Task[items.Count];
        for (int index = 0; index < items.Count; index++)
            requests[index] = LoadOneAsync(index);
        await Task.WhenAll(requests).ConfigureAwait(false);

        var results = new List<(TItem Item, TResult Result)>(items.Count);
        for (int index = 0; index < items.Count; index++)
        {
            if (loaded[index].Succeeded)
                results.Add((items[index], loaded[index].Result));
        }
        return results;

        async Task LoadOneAsync(int index)
        {
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                loaded[index] = (true, await load(items[index], cancellationToken).ConfigureAwait(false));
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
            {
                // Left out; the caller sees fewer results than items.
                onFailure?.Invoke(items[index], exception);
            }
            finally
            {
                gate.Release();
            }
        }
    }
}
