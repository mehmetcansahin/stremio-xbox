using System;
using System.Globalization;

namespace Stremio.Settings;

/// <summary>
/// Stremio-compatible subtitle color value.  stremio-core stores subtitle
/// colors as #AARRGGBB strings; six-digit #RRGGBB values are accepted for
/// compatibility with the outline-color default.
/// </summary>
public readonly record struct StremioSubtitleColor(
    byte Alpha,
    byte Red,
    byte Green,
    byte Blue)
{
    public static StremioSubtitleColor White { get; } =
        new(byte.MaxValue, byte.MaxValue, byte.MaxValue, byte.MaxValue);

    public static StremioSubtitleColor Black { get; } =
        new(byte.MaxValue, 0, 0, 0);

    public static StremioSubtitleColor Transparent { get; } =
        new(0, 0, 0, 0);

    public string ToArgbHex() => string.Format(
        CultureInfo.InvariantCulture,
        "#{0:X2}{1:X2}{2:X2}{3:X2}",
        Alpha,
        Red,
        Green,
        Blue);

    public static bool TryParse(
        string? value,
        out StremioSubtitleColor color)
    {
        string normalized = value?.Trim() ?? string.Empty;
        switch (normalized.ToLowerInvariant())
        {
            case "white":
                color = White;
                return true;
            case "yellow":
                color = new StremioSubtitleColor(
                    byte.MaxValue,
                    byte.MaxValue,
                    byte.MaxValue,
                    0);
                return true;
            case "black":
                color = Black;
                return true;
            case "transparent":
                color = Transparent;
                return true;
        }

        if (normalized.Length == 7 && normalized[0] == '#')
        {
            if (TryParseByte(normalized, 1, out byte red) &&
                TryParseByte(normalized, 3, out byte green) &&
                TryParseByte(normalized, 5, out byte blue))
            {
                color = new StremioSubtitleColor(
                    byte.MaxValue,
                    red,
                    green,
                    blue);
                return true;
            }
        }
        else if (normalized.Length == 9 && normalized[0] == '#')
        {
            if (TryParseByte(normalized, 1, out byte alpha) &&
                TryParseByte(normalized, 3, out byte red) &&
                TryParseByte(normalized, 5, out byte green) &&
                TryParseByte(normalized, 7, out byte blue))
            {
                color = new StremioSubtitleColor(alpha, red, green, blue);
                return true;
            }
        }

        color = default;
        return false;
    }

    public static string Normalize(string? value, string fallback)
    {
        if (TryParse(value, out StremioSubtitleColor parsed))
            return parsed.ToArgbHex();
        if (TryParse(fallback, out StremioSubtitleColor fallbackColor))
            return fallbackColor.ToArgbHex();
        return White.ToArgbHex();
    }

    private static bool TryParseByte(
        string value,
        int startIndex,
        out byte result) =>
        byte.TryParse(
            value.AsSpan(startIndex, 2),
            NumberStyles.HexNumber,
            CultureInfo.InvariantCulture,
            out result);
}
