using System;

namespace Stremio.Addons;

public static class StremioCatalogPagination
{
    public const int PageSize = 18;
    public const double LoadAheadThreshold = 240;

    public static int AdvanceSkip(int currentSkip, int returnedCount)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(currentSkip);
        ArgumentOutOfRangeException.ThrowIfNegative(returnedCount);
        return checked(currentSkip + returnedCount);
    }

    public static bool ShouldOfferLoadMore(
        bool supportsSkip,
        int returnedCount,
        int newlyAddedCount)
    {
        // Stremio Core advances skip after every non-empty page. Addons are not
        // required to use this shell's visible-card count as their page size.
        return supportsSkip &&
            returnedCount > 0 &&
            newlyAddedCount > 0;
    }

    public static bool ShouldLoadNextPage(
        bool canLoadMore,
        bool isLoading,
        double verticalOffset,
        double scrollableHeight)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(verticalOffset);
        ArgumentOutOfRangeException.ThrowIfNegative(scrollableHeight);

        return canLoadMore &&
            !isLoading &&
            verticalOffset > 0 &&
            scrollableHeight > 0 &&
            verticalOffset >= Math.Max(0, scrollableHeight - LoadAheadThreshold);
    }
}
