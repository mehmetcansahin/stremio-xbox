using System;
using System.Collections.Generic;

namespace Stremio.Navigation;

/// <summary>
/// The destinations the Xbox shell can show. Board is the shell's home view;
/// overlays deliberately remain distinct from routes so Back can restore the
/// control which opened them.
/// </summary>
public enum ShellNavigationDestination
{
    Board,
    Discover,
    Search,
    Library,
    Calendar,
    Addons,
    Settings,
    DetailsOverlay,
    ErrorOverlay,
    ProfileOverlay,
}

public enum ShellNavigationMode
{
    Push,
    Replace,
}

public enum ShellNavigationTransitionKind
{
    None,
    Pushed,
    Replaced,
    Popped,
    UpdatedCurrent,
}

/// <summary>
/// A UI-agnostic focus token. The shell owns how a token maps to a control;
/// this policy only preserves it while a destination is in history.
/// </summary>
public sealed record ShellNavigationEntry(
    ShellNavigationDestination Destination,
    string? FocusRestoreKey);

public sealed record ShellNavigationTransition(
    ShellNavigationTransitionKind Kind,
    ShellNavigationEntry? Previous,
    ShellNavigationEntry? Current)
{
    /// <summary>
    /// The focus token the shell should restore after a successful pop.
    /// It is null for non-pop transitions and when the returned destination
    /// did not have a focusable origin.
    /// </summary>
    public string? FocusRestoreKey =>
        Kind == ShellNavigationTransitionKind.Popped
            ? Current?.FocusRestoreKey
            : null;
}

/// <summary>
/// Bounded, deterministic navigation history for the Stremio shell.
///
/// The current entry is held separately from the back stack. Consequently a
/// capacity of N retains at most N entries in total, including the current
/// destination. The oldest back entry is evicted when a push would exceed
/// that bound. Navigating to the current destination updates its focus token
/// in place instead of introducing adjacent duplicate entries.
/// </summary>
public sealed class ShellNavigationHistory
{
    public const int DefaultCapacity = 32;
    private const int MaximumFocusRestoreKeyLength = 256;

    private readonly List<ShellNavigationEntry> backStack = [];

    public ShellNavigationHistory(
        ShellNavigationDestination initialDestination,
        int capacity = DefaultCapacity,
        string? initialFocusRestoreKey = null)
    {
        if (capacity < 1)
            throw new ArgumentOutOfRangeException(nameof(capacity), capacity, "Capacity must be at least one.");

        Capacity = capacity;
        Current = CreateEntry(initialDestination, initialFocusRestoreKey);
    }

    public int Capacity { get; }

    public ShellNavigationEntry Current { get; private set; }

    public static bool IsOverlay(ShellNavigationDestination destination) =>
        destination is ShellNavigationDestination.DetailsOverlay or
            ShellNavigationDestination.ErrorOverlay or
            ShellNavigationDestination.ProfileOverlay;

    /// <summary>
    /// Records the presently focused shell control. Call this immediately
    /// before navigating away, or whenever focus changes on the current view.
    /// </summary>
    public void CaptureFocus(string? focusRestoreKey) =>
        Current = Current with { FocusRestoreKey = NormalizeFocusRestoreKey(focusRestoreKey) };

    /// <summary>
    /// Changes the current destination. Push keeps the current entry for Back;
    /// replace discards only the current entry and preserves its prior history.
    /// A navigation to the current destination is always an in-place focus
    /// update, regardless of mode.
    /// </summary>
    public ShellNavigationTransition Navigate(
        ShellNavigationDestination destination,
        ShellNavigationMode mode = ShellNavigationMode.Push,
        string? initialFocusRestoreKey = null)
    {
        ShellNavigationEntry previous = Current;
        ShellNavigationEntry next = CreateEntry(destination, initialFocusRestoreKey);

        if (previous.Destination == destination)
        {
            Current = next;
            return new ShellNavigationTransition(
                ShellNavigationTransitionKind.UpdatedCurrent,
                previous,
                Current);
        }

        if (mode == ShellNavigationMode.Replace)
        {
            Current = next;
            return new ShellNavigationTransition(
                ShellNavigationTransitionKind.Replaced,
                previous,
                Current);
        }

        backStack.Add(previous);
        TrimToCapacity();
        Current = next;
        return new ShellNavigationTransition(
            ShellNavigationTransitionKind.Pushed,
            previous,
            Current);
    }

    /// <summary>
    /// Restores the most recent historical destination and its captured focus
    /// token. At the root it is a no-op so the shell can let the platform own
    /// any further Back behavior.
    /// </summary>
    public ShellNavigationTransition GoBack()
    {
        if (backStack.Count == 0)
            return new ShellNavigationTransition(
                ShellNavigationTransitionKind.None,
                Current,
                Current);

        ShellNavigationEntry previous = Current;
        int lastIndex = backStack.Count - 1;
        Current = backStack[lastIndex];
        backStack.RemoveAt(lastIndex);
        return new ShellNavigationTransition(
            ShellNavigationTransitionKind.Popped,
            previous,
            Current);
    }

    private void TrimToCapacity()
    {
        // The current destination occupies one of the retained slots.
        int maximumBackEntries = Capacity - 1;
        int excess = backStack.Count - maximumBackEntries;
        if (excess > 0)
            backStack.RemoveRange(0, excess);
    }

    private static ShellNavigationEntry CreateEntry(
        ShellNavigationDestination destination,
        string? focusRestoreKey) =>
        new(destination, NormalizeFocusRestoreKey(focusRestoreKey));

    /// <summary>
    /// Whether <paramref name="key"/> can be remembered for focus restore:
    /// at most 256 characters once trimmed and no control character. A
    /// caller holding a key built from addon data checks it first, since
    /// capturing an invalid key throws.
    /// </summary>
    public static bool IsValidFocusRestoreKey(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        string normalized = key.Trim();
        if (normalized.Length > MaximumFocusRestoreKeyLength)
            return false;
        foreach (char character in normalized)
        {
            if (char.IsControl(character))
                return false;
        }

        return true;
    }

    private static string? NormalizeFocusRestoreKey(string? focusRestoreKey)
    {
        if (string.IsNullOrWhiteSpace(focusRestoreKey))
            return null;

        string normalized = focusRestoreKey.Trim();
        if (IsValidFocusRestoreKey(normalized))
            return normalized;
        if (normalized.Length > MaximumFocusRestoreKeyLength)
        {
            throw new ArgumentOutOfRangeException(
                nameof(focusRestoreKey),
                focusRestoreKey,
                $"Focus restore keys cannot exceed {MaximumFocusRestoreKeyLength} characters.");
        }

        throw new ArgumentException(
            "Focus restore keys cannot contain control characters.",
            nameof(focusRestoreKey));
    }
}
