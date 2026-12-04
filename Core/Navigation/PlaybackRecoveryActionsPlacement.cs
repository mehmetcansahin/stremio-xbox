using System;

namespace Stremio.Navigation;

/// <summary>
/// Places the root playback-recovery actions (Error details) clear of the
/// header controls. The result holds the top and right margins in
/// view pixels from the top-right corner of the page.
/// </summary>
public static class PlaybackRecoveryActionsPlacement
{
    public const double Gap = 12;

    /// <param name="detailsHeaderMargin">
    /// The applied margin of the media details full screen and profile buttons
    /// while that overlay is the visible page, otherwise null.
    /// </param>
    /// <param name="reservedBounds">
    /// The page bounds of the room the failed page keeps for the actions in its
    /// own header flow (the Search header, right after Retry), otherwise null.
    /// </param>
    public static ShellInsets Resolve(
        ShellLayoutMetrics metrics,
        ShellInsets? detailsHeaderMargin,
        LayoutRect? reservedBounds = null)
    {
        ArgumentNullException.ThrowIfNull(metrics);

        // Media details has no search box, so the actions fit in its header band
        // left of those buttons. Below the band, the TV stream picker would be covered.
        if (detailsHeaderMargin is { } details)
        {
            return new ShellInsets(
                0,
                details.Top,
                details.Right + metrics.HeaderActionsWidth + Gap,
                0);
        }

        ShellInsets safe = metrics.SafeInsets;
        double headerBottom = safe.Top + metrics.HeaderHeight;

        // The Search header wraps its localized title, status and Retry around
        // that room, so the actions cover no label at any width or language.
        if (reservedBounds is { } reserved)
        {
            double pageWidth = safe.Left + metrics.Width + safe.Right;
            return new ShellInsets(
                0,
                Math.Max(headerBottom, reserved.Top),
                Math.Max(safe.Right, pageWidth - reserved.Right),
                0);
        }

        // Shell pages and the player: below the header band, at the content edge.
        // At narrow widths the search box leaves no room beside it.
        return new ShellInsets(
            0,
            headerBottom + metrics.ContentPadding,
            safe.Right + metrics.ContentPadding,
            0);
    }
}
