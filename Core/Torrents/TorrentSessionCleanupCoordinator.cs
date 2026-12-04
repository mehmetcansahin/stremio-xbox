using System;
using System.Collections.Generic;

namespace Stremio.Torrents;

internal static class TorrentSessionCleanupCoordinator
{
    public static Exception CombineFailures(
        Exception primary,
        Exception? secondary)
    {
        ArgumentNullException.ThrowIfNull(primary);
        if (secondary is null)
            return primary;

        var errors = new List<Exception>();
        AddFlattened(errors, primary);
        AddFlattened(errors, secondary);
        return new AggregateException(errors);
    }

    private static void AddFlattened(List<Exception> errors, Exception error)
    {
        if (error is AggregateException aggregate)
            errors.AddRange(aggregate.InnerExceptions);
        else
            errors.Add(error);
    }
}
