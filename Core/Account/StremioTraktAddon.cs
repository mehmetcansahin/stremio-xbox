using System;
using Stremio.Addons;

namespace Stremio.Account;

/// <summary>
/// The Stremio web addresses of the Trakt integration: the browser sign-in
/// page and the per-user Trakt addon.
/// </summary>
internal static class StremioTraktAddon
{
    public static bool IsTraktAddon(AddonDescriptor addon) =>
        addon.TransportUrl.Host.EndsWith("strem.io", StringComparison.OrdinalIgnoreCase) &&
        addon.TransportUrl.AbsolutePath.Contains(
            "/trakt/addon/",
            StringComparison.OrdinalIgnoreCase);

    public static Uri BuildTraktAuthUri(string userId) => new(
        "https://www.strem.io/trakt/auth/" + Uri.EscapeDataString(userId),
        UriKind.Absolute);

    public static Uri BuildTraktAddonUri(string userId) => new(
        "https://www.strem.io/trakt/addon/" +
        Uri.EscapeDataString(userId) +
        "/manifest.json",
        UriKind.Absolute);
}
