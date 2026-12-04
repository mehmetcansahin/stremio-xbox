using System;

namespace Stremio.Navigation;

/// <summary>One clock for analog navigation, independent of native key-repeat events.</summary>
internal sealed class ShellAnalogNavigationPolicy
{
    private const double EngageThreshold = 0.70;
    private const double ReleaseThreshold = 0.35;
    private const double AxisSwitchMargin = 0.20;
    private static readonly TimeSpan SettleDelay = TimeSpan.FromMilliseconds(60);
    private static readonly TimeSpan FirstRepeatDelay = TimeSpan.FromMilliseconds(450);
    private static readonly TimeSpan RepeatInterval = TimeSpan.FromMilliseconds(200);
    private ShellNavigationDirection? direction;
    private TimeSpan startedAt;
    private TimeSpan nextRepeatAt;
    private bool hasEmitted;

    public bool IsActive => direction.HasValue;

    public ShellNavigationDirection? Update(
        double x, double y, TimeSpan now, bool dpadPressed = false)
    {
        if (dpadPressed || !double.IsFinite(x) || !double.IsFinite(y))
        {
            Reset();
            return null;
        }

        ShellNavigationDirection? next = ResolveDirection(x, y);
        if (next != direction)
        {
            direction = next;
            startedAt = now;
            hasEmitted = false;
        }

        if (direction is null || now - startedAt < SettleDelay)
            return null;

        if (!hasEmitted)
        {
            hasEmitted = true;
            nextRepeatAt = now + FirstRepeatDelay;
            return direction;
        }

        if (now < nextRepeatAt)
            return null;

        // Never catch up missed repeats after a stalled UI thread.
        nextRepeatAt = now + RepeatInterval;
        return direction;
    }

    public void Reset()
    {
        direction = null;
        startedAt = default;
        nextRepeatAt = default;
        hasEmitted = false;
    }

    private ShellNavigationDirection? ResolveDirection(double x, double y)
    {
        double heldAxis = direction switch
        {
            ShellNavigationDirection.Left => -x,
            ShellNavigationDirection.Right => x,
            ShellNavigationDirection.Up => y,
            ShellNavigationDirection.Down => -y,
            _ => 0,
        };
        double otherAxis = direction is ShellNavigationDirection.Left or
            ShellNavigationDirection.Right ? Math.Abs(y) : Math.Abs(x);

        // Separate engage/release thresholds prevent jitter from making each
        // sample a new press. A diagonal needs a clear axis change to turn.
        if (direction.HasValue && heldAxis >= ReleaseThreshold &&
            otherAxis < heldAxis + AxisSwitchMargin)
        {
            return direction;
        }

        if (Math.Max(Math.Abs(x), Math.Abs(y)) < EngageThreshold)
            return null;

        return Math.Abs(x) > Math.Abs(y)
            ? x < 0 ? ShellNavigationDirection.Left : ShellNavigationDirection.Right
            : y < 0 ? ShellNavigationDirection.Down : ShellNavigationDirection.Up;
    }
}
