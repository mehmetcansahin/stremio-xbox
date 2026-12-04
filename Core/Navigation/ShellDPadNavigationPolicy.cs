using System;

namespace Stremio.Navigation;

/// <summary>
/// Keeps native keys and raw polling from both repeating one D-pad press.
/// Native keys retain normal control behavior; polling is only a fallback.
/// </summary>
internal sealed class ShellDPadNavigationPolicy<TDirection> where TDirection : struct, Enum
{
    private enum InputOwner { Pending, Native, Polling }
    private static readonly TimeSpan NativeKeyGrace = TimeSpan.FromMilliseconds(40);
    private static readonly TimeSpan FirstRepeatDelay = TimeSpan.FromMilliseconds(450);
    private static readonly TimeSpan RepeatInterval = TimeSpan.FromMilliseconds(250);
    private TDirection? heldDirection;
    private InputOwner owner;
    private TimeSpan observedAt;
    private TimeSpan nextRepeatAt;
    private object? lastNativeEvent;
    private bool lastNativeEventAllowed;

    public bool OnPolledDirection(TDirection? direction, TimeSpan now)
    {
        if (direction is null)
        {
            ResetHold();
            return false;
        }
        if (!Nullable.Equals(heldDirection, direction))
            BeginPress(direction.Value, now);

        // Ownership lasts until release, not just a short timestamp window.
        if (owner == InputOwner.Native)
            return false;
        if (owner == InputOwner.Pending)
        {
            if (now - observedAt < NativeKeyGrace)
                return false;
            owner = InputOwner.Polling;
            nextRepeatAt = now + FirstRepeatDelay;
            return true;
        }
        return TryRepeat(now);
    }

    public bool OnNativeKey(TDirection direction, bool isRepeat, TimeSpan now, object eventIdentity)
    {
        // The same routed event visits the shell and the focused control.
        // Both must see the same decision, without spending two repeat slots.
        if (ReferenceEquals(lastNativeEvent, eventIdentity))
            return lastNativeEventAllowed;
        lastNativeEvent = eventIdentity;
        lastNativeEventAllowed = AcceptNativeKey(direction, isRepeat, now);
        return lastNativeEventAllowed;
    }

    private bool AcceptNativeKey(TDirection direction, bool isRepeat, TimeSpan now)
    {
        if (!Nullable.Equals(heldDirection, (TDirection?)direction))
        {
            // A late key repeat after release must not become a new press.
            if (isRepeat)
                return false;
            BeginPress(direction, now);
        }
        if (owner == InputOwner.Polling)
            return false;
        if (owner == InputOwner.Pending)
        {
            owner = InputOwner.Native;
            nextRepeatAt = now + FirstRepeatDelay;
            return true;
        }
        return TryRepeat(now);
    }

    private bool TryRepeat(TimeSpan now)
    {
        if (now < nextRepeatAt)
            return false;
        // A delayed UI frame emits only one step, never a catch-up burst.
        nextRepeatAt = now + RepeatInterval;
        return true;
    }

    private void BeginPress(TDirection direction, TimeSpan now)
    {
        heldDirection = direction;
        observedAt = now;
        owner = InputOwner.Pending;
    }

    private void ResetHold()
    {
        heldDirection = null;
        owner = InputOwner.Pending;
        observedAt = default;
        nextRepeatAt = default;
    }

    public void Reset()
    {
        ResetHold();
        lastNativeEvent = null;
        lastNativeEventAllowed = false;
    }
}
