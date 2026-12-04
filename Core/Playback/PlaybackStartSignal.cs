using System;
using System.Threading;
using System.Threading.Tasks;

namespace Stremio.Playback;

public sealed class PlaybackStartSignal
{
    private readonly object gate = new();
    private readonly TaskCompletionSource completion =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool mediaOpened;
    private bool playing;
    private bool pausedByUser;
    private bool bufferingManaged;

    public Task WaitAsync(CancellationToken cancellationToken)
    {
        return completion.Task.WaitAsync(cancellationToken);
    }

    // The failure that ended startup, kept for a waiter that was cancelled
    // before it could observe it.
    public Exception? Failure =>
        completion.Task.IsFaulted ? completion.Task.Exception!.InnerException : null;

    public void MarkMediaOpened()
    {
        lock (gate)
        {
            mediaOpened = true;
            TryComplete();
        }
    }

    public void MarkPlaying()
    {
        lock (gate)
        {
            playing = true;
            TryComplete();
        }
    }

    public void MarkPausedByUser()
    {
        lock (gate)
        {
            pausedByUser = true;
            TryComplete();
        }
    }

    public void MarkFailed(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        // Cleanup started by this failure may cancel the only waiter first.
        // Observe the failure here so the dropped signal is not reported as
        // an unobserved task exception; Failure still exposes it.
        if (completion.TrySetException(exception))
            _ = completion.Task.Exception;
    }

    // An installed buffer controller owns the wait after MediaOpened. Opening
    // failures still fail startup, but filling a live buffer is not an open failure.
    public void MarkBufferingManaged()
    {
        lock (gate)
        {
            bufferingManaged = true;
            TryComplete();
        }
    }

    private void TryComplete()
    {
        if (mediaOpened && (playing || pausedByUser || bufferingManaged))
            completion.TrySetResult();
    }
}
