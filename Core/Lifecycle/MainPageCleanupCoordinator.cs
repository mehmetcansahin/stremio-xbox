using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Stremio.Lifecycle;

internal static class MainPageCleanupCoordinator
{
    public static async Task<Exception?> CleanupAsync(
        params Func<Task>?[] cleanupSteps)
    {
        ArgumentNullException.ThrowIfNull(cleanupSteps);
        var errors = new List<Exception>();

        foreach (Func<Task>? cleanupStep in cleanupSteps)
        {
            if (cleanupStep is null)
                continue;

            try
            {
                await cleanupStep();
            }
            catch (Exception error)
            {
                AddFlattened(errors, error);
            }
        }

        return errors.Count switch
        {
            0 => null,
            1 => errors[0],
            _ => new AggregateException(errors),
        };
    }

    private static void AddFlattened(List<Exception> errors, Exception error)
    {
        if (error is AggregateException aggregate)
            errors.AddRange(aggregate.InnerExceptions);
        else
            errors.Add(error);
    }
}
