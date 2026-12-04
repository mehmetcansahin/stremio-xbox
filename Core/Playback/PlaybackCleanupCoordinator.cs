using System;
using System.Collections.Generic;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;

namespace Stremio.Playback;

internal sealed class PlaybackEventDetachment
{
    private Action? detach;

    public PlaybackEventDetachment(params Action[] unsubscribeSteps)
    {
        ArgumentNullException.ThrowIfNull(unsubscribeSteps);
        Action[] steps = (Action[])unsubscribeSteps.Clone();
        for (int index = 0; index < steps.Length; index++)
            ArgumentNullException.ThrowIfNull(steps[index]);

        detach = () => PlaybackCleanupCoordinator.ThrowIfFailed(
            PlaybackCleanupCoordinator.Cleanup(steps));
    }

    public void Detach()
    {
        Action? cleanup = Interlocked.Exchange(ref detach, null);
        cleanup?.Invoke();
    }
}

internal static class PlaybackCleanupCoordinator
{
    public static Exception? Cleanup(params Action?[] cleanupSteps)
    {
        ArgumentNullException.ThrowIfNull(cleanupSteps);
        var errors = new List<Exception>();
        foreach (Action? cleanupStep in cleanupSteps)
        {
            if (cleanupStep is null)
                continue;

            try
            {
                cleanupStep();
            }
            catch (Exception error)
            {
                AddFlattened(errors, error);
            }
        }

        return CreateError(errors);
    }

    public static async ValueTask<Exception?> CleanupAsync(
        Action? detachEvents,
        Action detachSurface,
        Action? disposePlayer,
        Action? disposeSource,
        Func<ValueTask>? disposeStreamAsync)
    {
        ArgumentNullException.ThrowIfNull(detachSurface);
        var errors = new List<Exception>();
        AddIfPresent(
            errors,
            Cleanup(detachEvents, detachSurface, disposePlayer, disposeSource));

        if (disposeStreamAsync is not null)
        {
            try
            {
                await disposeStreamAsync().ConfigureAwait(false);
            }
            catch (Exception error)
            {
                AddFlattened(errors, error);
            }
        }

        return CreateError(errors);
    }

    public static void ThrowIfFailed(Exception? error)
    {
        if (error is not null)
            ExceptionDispatchInfo.Capture(error).Throw();
    }

    public static Exception CombineFailures(Exception primary, Exception cleanup)
    {
        ArgumentNullException.ThrowIfNull(primary);
        ArgumentNullException.ThrowIfNull(cleanup);
        var errors = new List<Exception>();
        AddFlattened(errors, primary);
        AddFlattened(errors, cleanup);
        return new AggregateException(errors);
    }

    private static void AddIfPresent(List<Exception> errors, Exception? error)
    {
        if (error is not null)
            AddFlattened(errors, error);
    }

    private static void AddFlattened(List<Exception> errors, Exception error)
    {
        if (error is AggregateException aggregate)
            errors.AddRange(aggregate.InnerExceptions);
        else
            errors.Add(error);
    }

    private static Exception? CreateError(List<Exception> errors)
    {
        return errors.Count switch
        {
            0 => null,
            1 => errors[0],
            _ => new AggregateException(errors),
        };
    }
}
