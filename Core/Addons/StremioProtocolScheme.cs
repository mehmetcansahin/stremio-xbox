using System;

namespace Stremio.Addons;

public static class StremioProtocolScheme
{
    private const string ProductionScheme = "stremio";
    public const string QaScheme = "stremio-xbox-qa";

    public static bool IsSupported(string scheme, bool allowQa) =>
        string.Equals(
            scheme,
            ProductionScheme,
            StringComparison.OrdinalIgnoreCase) ||
        (allowQa && IsQa(scheme));

    public static bool IsQa(string scheme) => string.Equals(
        scheme,
        QaScheme,
        StringComparison.OrdinalIgnoreCase);

    public static Uri Normalize(Uri uri, bool allowQa)
    {
        ArgumentNullException.ThrowIfNull(uri);
        if (!allowQa || !IsQa(uri.Scheme))
            return uri;

        return new Uri(ProductionScheme + uri.AbsoluteUri[uri.Scheme.Length..]);
    }
}
