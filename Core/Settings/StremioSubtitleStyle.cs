using System;

namespace Stremio.Settings;

public readonly record struct StremioSubtitleAppearance(
    string Foreground,
    string Background,
    string Outline,
    bool ShadowEnabled,
    bool OutlineEnabled);

/// <summary>
/// Subtitle appearance presets shared by settings previews and playback.
/// Custom appearance preserves the user's individual color choices.
/// </summary>
public static class StremioSubtitleStyle
{
    public static string Normalize(string? id) => id?.Trim().ToLowerInvariant() switch
    {
        "dark" => "dark",
        "contrast" => "contrast",
        "light" => "light",
        "custom" => "custom",
        _ => "shadow",
    };

    public static StremioUserSettings Apply(StremioUserSettings settings, string id)
    {
        ArgumentNullException.ThrowIfNull(settings);
        StremioUserSettings selected = settings with { SubtitleStyle = Normalize(id) };
        StremioSubtitleAppearance appearance = Resolve(selected);
        return selected with
        {
            SubtitleForegroundColor = appearance.Foreground,
            SubtitleBackgroundColor = appearance.Background,
            SubtitleOutlineColor = appearance.Outline,
        };
    }

    public static StremioSubtitleAppearance Resolve(StremioUserSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return Normalize(settings.SubtitleStyle) switch
        {
            "dark" => new("#FFFFFFFF", "#FF000000", "#FF000000", false, false),
            "contrast" => new("#FFFFFF00", "#FF000000", "#FF000000", false, false),
            "light" => new("#FF000000", "#FFFFFFFF", "#FF000000", false, false),
            "custom" => new(
                StremioSubtitleColor.Normalize(settings.SubtitleForegroundColor, "#FFFFFFFF"),
                StremioSubtitleColor.Normalize(settings.SubtitleBackgroundColor, "#00000000"),
                StremioSubtitleColor.Normalize(settings.SubtitleOutlineColor, "#FF000000"),
                true,
                true),
            _ => new("#FFFFFFFF", "#00000000", "#FF000000", true, false),
        };
    }
}
