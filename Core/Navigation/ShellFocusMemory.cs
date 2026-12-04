using System;
using System.Collections.Generic;

namespace Stremio.Navigation;

public enum ShellFocusTargetKind
{
    /// <summary>A control inside the visible route's content.</summary>
    Content,

    /// <summary>A text entry; refocusing it reopens the Xbox on-screen keyboard.</summary>
    TextInput,

    /// <summary>The navigation rail or header chrome outside the route's content.</summary>
    Chrome,
}

/// <summary>
/// Decides which focus token navigation history keeps for the route being
/// left. It remembers the last content focus per destination, so Back can
/// return to the card the user was on even when they left through the rail
/// or the search box.
/// </summary>
public sealed class ShellFocusMemory
{
    private readonly Dictionary<ShellNavigationDestination, string> lastContentKeys = [];

    /// <summary>Records content focus as it moves inside a route.</summary>
    public void Observe(
        ShellNavigationDestination destination,
        ShellFocusTargetKind kind,
        string? key)
    {
        if (kind == ShellFocusTargetKind.Content && !string.IsNullOrWhiteSpace(key))
            lastContentKeys[destination] = key;
    }

    /// <summary>
    /// Whether a focus move records the content it leaves as the route's
    /// position. Directional moves do. So does a move into a text entry,
    /// although it has no direction: the search shortcut focuses the search
    /// box from code, and arrow keys inside a row move without a direction
    /// too, so the card being left is the only record of where the user was
    /// when the search began. Other moves from code (startup, restore) do not.
    /// </summary>
    public static bool RecordsLeftContent(bool directional, ShellFocusTargetKind enteredKind) =>
        directional || enteredKind == ShellFocusTargetKind.TextInput;

    /// <summary>
    /// The token to store for <paramref name="destination"/> when navigation
    /// leaves it. A text input never comes back. Chrome comes back only when
    /// its control stays visible (an overlay opened from a header button);
    /// a route change from the rail returns to the last content instead.
    /// </summary>
    public string? KeyForHistory(
        ShellNavigationDestination destination,
        ShellFocusTargetKind kind,
        string? key,
        bool openerStaysVisible)
    {
        bool keepFocusedKey = kind switch
        {
            ShellFocusTargetKind.Content => true,
            ShellFocusTargetKind.Chrome => openerStaysVisible,
            _ => false,
        };
        if (keepFocusedKey && !string.IsNullOrWhiteSpace(key))
            return key;
        if (kind == ShellFocusTargetKind.Chrome && openerStaysVisible)
            return null;
        return lastContentKeys.TryGetValue(destination, out string? last) ? last : null;
    }

    /// <summary>
    /// Card routes (Board, Discover, Library) reopen on the card the user last
    /// moved to, whether they arrive by LT/RT, the rail or a shortcut. Other
    /// routes, and Search with its new results, start at their default.
    /// </summary>
    public static bool ReturnsToLastContent(ShellNavigationDestination destination) =>
        destination is ShellNavigationDestination.Board or
            ShellNavigationDestination.Discover or
            ShellNavigationDestination.Library;

    /// <summary>The content to focus when navigation enters <paramref name="destination"/>, or null for its default.</summary>
    public string? KeyForRouteEntry(ShellNavigationDestination destination) =>
        ReturnsToLastContent(destination) &&
            lastContentKeys.TryGetValue(destination, out string? last)
                ? last
                : null;

    /// <summary>
    /// Whether focus goes back to the very control that opened a dialog (X
    /// and the gamepad guide) once it closes. A recycled card container may
    /// show another title by now; its key then differs, and the opener's
    /// key finds the card the same way Back does.
    /// </summary>
    public static bool ReturnsToOpener(bool openerVisible, string? openerKeyNow, string? openerKey) =>
        openerVisible && string.Equals(openerKeyNow, openerKey, StringComparison.Ordinal);
}
