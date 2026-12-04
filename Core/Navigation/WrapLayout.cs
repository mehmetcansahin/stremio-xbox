using System;
using System.Collections.Generic;

namespace Stremio.Navigation;

/// <summary>A rectangle in view pixels.</summary>
public readonly record struct LayoutRect(double Left, double Top, double Width, double Height)
{
    public double Right => Left + Width;
}

public readonly record struct WrapLayoutResult(LayoutRect[] Bounds, double Width, double Height);

/// <summary>
/// The row layout of VariableWrapPanel. Items keep their measured size and go
/// left to right; an item that does not fit after the previous one starts a
/// new row. Empty (collapsed) items take neither room nor spacing.
/// </summary>
public static class WrapLayout
{
    /// <param name="centerRowItems">
    /// Centers each item vertically in its row instead of aligning it to the row top.
    /// </param>
    public static WrapLayoutResult Arrange(
        IReadOnlyList<(double Width, double Height)> items,
        double availableWidth,
        double horizontalSpacing,
        double verticalSpacing,
        bool centerRowItems = false)
    {
        ArgumentNullException.ThrowIfNull(items);

        var bounds = new LayoutRect[items.Count];
        var rows = new int[items.Count];
        var rowHeights = new List<double>();
        double rowWidth = 0;
        double rowHeight = 0;
        bool rowHasItems = false;
        for (int i = 0; i < items.Count; i++)
        {
            (double width, double height) = items[i];
            rows[i] = rowHeights.Count;
            if (width <= 0 && height <= 0)
            {
                bounds[i] = new LayoutRect(rowWidth, 0, 0, 0);
                continue;
            }

            if (rowHasItems && rowWidth + horizontalSpacing + width > availableWidth)
            {
                rowHeights.Add(rowHeight);
                rows[i] = rowHeights.Count;
                rowWidth = 0;
                rowHeight = 0;
                rowHasItems = false;
            }

            double left = rowHasItems ? rowWidth + horizontalSpacing : 0;
            bounds[i] = new LayoutRect(left, 0, width, height);
            rowWidth = left + width;
            rowHeight = Math.Max(rowHeight, height);
            rowHasItems = true;
        }
        rowHeights.Add(rowHeight);

        var rowTops = new double[rowHeights.Count];
        for (int row = 1; row < rowTops.Length; row++)
            rowTops[row] = rowTops[row - 1] + rowHeights[row - 1] + verticalSpacing;

        double extentWidth = 0;
        double extentHeight = 0;
        for (int i = 0; i < bounds.Length; i++)
        {
            LayoutRect item = bounds[i];
            double top = rowTops[rows[i]] +
                (centerRowItems ? (rowHeights[rows[i]] - item.Height) / 2 : 0);
            bounds[i] = item with { Top = top };
            if (item.Width <= 0 && item.Height <= 0)
                continue;
            extentWidth = Math.Max(extentWidth, item.Right);
            extentHeight = Math.Max(extentHeight, rowTops[rows[i]] + rowHeights[rows[i]]);
        }

        return new WrapLayoutResult(bounds, extentWidth, extentHeight);
    }
}
