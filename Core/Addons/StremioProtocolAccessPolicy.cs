using System;

namespace Stremio.Addons;

/// <summary>
/// Keeps the isolated QA protocol available to the repository's known QA
/// package while preventing a future Store/shipping identity from accepting
/// QA deep links through Search or protocol activation.
/// </summary>
public static class StremioProtocolAccessPolicy
{
    public const string QaPackageIdentityName =
        "f154cd76-7a59-4515-a1c7-ef93c1037f43";

    public static bool AllowsQaProtocol(
        string? packageIdentityName,
        bool isDesktopDevelopment)
    {
        return isDesktopDevelopment || string.Equals(
            packageIdentityName,
            QaPackageIdentityName,
            StringComparison.OrdinalIgnoreCase);
    }
}
