using System;
using System.Collections.Generic;

namespace Stremio.Navigation;

/// <summary>What a direction does on a navigation rail item.</summary>
public enum ShellRailMove
{
    /// <summary>Native focus navigation (Left, which has nothing to its left).</summary>
    None,
    PreviousItem,
    NextItem,

    /// <summary>Into the route's first content control.</summary>
    EnterContent,
}

/// <summary>The rail's sections, which LB/RB, LT/RT and the rail itself step through.</summary>
internal static class ShellSectionNavigationPolicy
{
    /// <summary>The sections in rail order.</summary>
    public static IReadOnlyList<ShellNavigationDestination> Sections { get; } =
    [
        ShellNavigationDestination.Board,
        ShellNavigationDestination.Discover,
        ShellNavigationDestination.Library,
        ShellNavigationDestination.Calendar,
        ShellNavigationDestination.Addons,
        ShellNavigationDestination.Settings,
    ];

    /// <summary>
    /// The section one step from <paramref name="current"/>, or null at
    /// either end. Search is not a section: it steps as Board does.
    /// </summary>
    public static ShellNavigationDestination? Step(ShellNavigationDestination current, int direction)
    {
        int currentIndex = IndexOf(current);
        if (currentIndex < 0)
            currentIndex = 0;
        int nextIndex = Math.Clamp(
            currentIndex + Math.Sign(direction),
            0,
            Sections.Count - 1);
        return nextIndex == currentIndex ? null : Sections[nextIndex];
    }

    /// <summary>
    /// Up and Down stay in the rail: Xbox XY focus picks the geometrically
    /// nearest element, which on Board can be a poster to the lower right.
    /// Right enters the route's content, so a closed ComboBox there never
    /// receives the same key and changes its selection.
    /// </summary>
    public static ShellRailMove ResolveRailMove(ShellNavigationDirection direction) => direction switch
    {
        ShellNavigationDirection.Up => ShellRailMove.PreviousItem,
        ShellNavigationDirection.Down => ShellRailMove.NextItem,
        ShellNavigationDirection.Right => ShellRailMove.EnterContent,
        _ => ShellRailMove.None,
    };

    private static int IndexOf(ShellNavigationDestination destination)
    {
        for (int index = 0; index < Sections.Count; index++)
        {
            if (Sections[index] == destination)
                return index;
        }
        return -1;
    }
}
