using System;
using System.Collections.Generic;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;

namespace Stremio.Lifecycle;

internal static class CancellationSourceCleanup
{
    public static Task CancelAsync(CancellationTokenSource? source)
    {
        source?.Cancel();
        return Task.CompletedTask;
    }

    public static Task DisposeAsync(CancellationTokenSource? source)
    {
        source?.Dispose();
        return Task.CompletedTask;
    }

    public static Exception? Cleanup(CancellationTokenSource? source)
    {
        if (source is null)
            return null;
        var errors = new List<Exception>();
        try
        {
            source.Cancel();
        }
        catch (AggregateException aggregate)
        {
            errors.AddRange(aggregate.Flatten().InnerExceptions);
        }
        catch (Exception error)
        {
            errors.Add(error);
        }
        try
        {
            source.Dispose();
        }
        catch (Exception error)
        {
            errors.Add(error);
        }
        return errors.Count switch
        {
            0 => null,
            1 => errors[0],
            _ => new AggregateException(errors),
        };
    }

    public static Task CleanupAsync(CancellationTokenSource? source)
    {
        Exception? error = Cleanup(source);
        if (error is not null)
            ExceptionDispatchInfo.Capture(error).Throw();
        return Task.CompletedTask;
    }
}
