using System;

namespace Stremio.Ratings;

/// <summary>
/// The details page's Like and Love buttons. The button's Tag names the
/// rating; choosing the rating the title already has clears it.
/// </summary>
internal static class StremioRatingSelection
{
    /// <summary>"loved" is Love; any other tag is Like.</summary>
    public static StremioRatingStatus FromTag(string tag) =>
        string.Equals(tag, "loved", StringComparison.Ordinal)
            ? StremioRatingStatus.Loved
            : StremioRatingStatus.Liked;

    /// <summary>
    /// The rating to save: <paramref name="selected"/>, or none when it is
    /// the <paramref name="current"/> one.
    /// </summary>
    public static StremioRatingStatus? Next(
        StremioRatingStatus? current,
        StremioRatingStatus selected) =>
        current == selected ? null : selected;
}
