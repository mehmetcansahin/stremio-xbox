using System;

namespace Stremio.Playback;

public sealed class UiCallbackDispatcher
{
    private readonly Func<bool> hasThreadAccess;
    private readonly Action<Action> enqueue;

    public UiCallbackDispatcher(
        Func<bool> hasThreadAccess,
        Action<Action> enqueue)
    {
        ArgumentNullException.ThrowIfNull(hasThreadAccess);
        ArgumentNullException.ThrowIfNull(enqueue);
        this.hasThreadAccess = hasThreadAccess;
        this.enqueue = enqueue;
    }

    public void Invoke(Action callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        if (hasThreadAccess())
        {
            callback();
            return;
        }

        enqueue(callback);
    }

    public void Post(Action callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        enqueue(callback);
    }
}
