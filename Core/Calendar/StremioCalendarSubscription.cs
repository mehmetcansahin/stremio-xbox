using System;

namespace Stremio.Calendar;

/// <summary>
/// The account's calendar feed on strem.io, which a calendar app subscribes to.
/// </summary>
internal static class StremioCalendarSubscription
{
    public static Uri BuildSubscriptionUri(string userId) => new(
        "https://www.strem.io/calendar/" +
        Uri.EscapeDataString(userId) +
        ".ics",
        UriKind.Absolute);
}
