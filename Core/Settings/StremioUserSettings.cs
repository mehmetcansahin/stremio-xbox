using System;
using System.Globalization;

namespace Stremio.Settings;

/// <summary>
/// Platform-neutral settings shared by the Xbox shell and its tests.  The
/// names intentionally follow the user settings exposed by stremio-core/web.
/// </summary>
public sealed record StremioUserSettings
{
    public const string StorageKey = "stremio.settings.v1";

    public const int DefaultCacheSizeMiB = 2048;

    public string InterfaceLanguage { get; init; } = "en-US";

    public bool EscapeExitsFullScreen { get; init; } = true;

    public bool BlurUnwatchedEpisodeImages { get; init; }

    public bool GamepadSupport { get; init; } = true;

    public string DefaultSubtitleLanguage { get; init; } = "eng";

    public string SecondarySubtitleLanguage { get; init; } = string.Empty;

    public int SubtitleSizePercent { get; init; } = 100;

    public string DefaultAudioLanguage { get; init; } = "eng";

    public bool SurroundSound { get; init; }

    public int SeekSeconds { get; init; } = 10;

    public int ShiftSeekSeconds { get; init; } = 3;

    public bool PlayInBackground { get; init; } = true;

    public bool PauseWhenMinimized { get; init; }

    public string SubtitleForegroundColor { get; init; } = "#FFFFFFFF";

    public string SubtitleBackgroundColor { get; init; } = "#00000000";

    public string SubtitleOutlineColor { get; init; } = "#FF000000";

    public string SubtitleStyle { get; init; } = "shadow";

    /// <summary>Draws every cue in bold, like stremio-core's <c>subtitlesBold</c> (off by default).</summary>
    public bool SubtitleBold { get; init; }

    public bool AutoPlayNextEpisode { get; init; } = true;

    public int NextVideoPopupDurationSeconds { get; init; } = 35;

    public int CacheSizeMiB { get; init; } = DefaultCacheSizeMiB;

    public string TorrentProfile { get; init; } = "default";

    public static StremioUserSettings Default { get; } = new();

    public StremioUserSettings Normalize()
    {
        string primarySubtitle = NormalizeSubtitleLanguage(
            DefaultSubtitleLanguage,
            "eng");
        string secondarySubtitle = NormalizeSubtitleLanguage(
            SecondarySubtitleLanguage,
            string.Empty);
        if (secondarySubtitle.Length > 0 &&
            string.Equals(primarySubtitle, secondarySubtitle, StringComparison.Ordinal))
        {
            secondarySubtitle = string.Empty;
        }

        return this with
        {
            InterfaceLanguage = StremioInterfaceLanguageCatalog.NormalizeLocale(
                InterfaceLanguage),
            GamepadSupport = true,
            DefaultSubtitleLanguage = primarySubtitle,
            SecondarySubtitleLanguage = secondarySubtitle,
            SubtitleSizePercent = SubtitleSizePercent switch
            {
                80 => 80,
                120 => 120,
                _ => 100,
            },
            DefaultAudioLanguage = NormalizeMediaLanguage(
                DefaultAudioLanguage,
                "eng"),
            SeekSeconds = SeekSeconds switch
            {
                5 => 5,
                30 => 30,
                _ => 10,
            },
            ShiftSeekSeconds = ShiftSeekSeconds switch
            {
                1 => 1,
                5 => 5,
                _ => 3,
            },
            SubtitleForegroundColor = StremioSubtitleColor.Normalize(
                SubtitleForegroundColor,
                "#FFFFFFFF"),
            SubtitleBackgroundColor = StremioSubtitleColor.Normalize(
                SubtitleBackgroundColor,
                "#00000000"),
            SubtitleOutlineColor = StremioSubtitleColor.Normalize(
                SubtitleOutlineColor,
                "#FF000000"),
            SubtitleStyle = StremioSubtitleStyle.Normalize(SubtitleStyle),
            NextVideoPopupDurationSeconds =
                NextVideoPopupDurationSeconds is >= 0 and <= 90 &&
                NextVideoPopupDurationSeconds % 5 == 0
                    ? NextVideoPopupDurationSeconds
                    : 35,
            CacheSizeMiB = CacheSizeMiB switch
            {
                256 => 256,
                512 => 512,
                700 => 700,
                1024 => 1024,
                2048 => 2048,
                _ => DefaultCacheSizeMiB,
            },
            TorrentProfile = string.Equals(
                TorrentProfile,
                "fast",
                StringComparison.OrdinalIgnoreCase) ? "fast" : "default",
        };
    }

    public int GetSubtitleLanguageRank(string? language)
    {
        string normalized = NormalizeSubtitleLanguage(language, string.Empty);
        // An unknown language must not equal an unset ("None") preference.
        if (normalized.Length == 0)
            return 2;

        StremioUserSettings settings = Normalize();
        if (string.Equals(
                normalized,
                settings.DefaultSubtitleLanguage,
                StringComparison.Ordinal))
        {
            return 0;
        }

        if (string.Equals(
                normalized,
                settings.SecondarySubtitleLanguage,
                StringComparison.Ordinal))
        {
            return 1;
        }

        return 2;
    }

    private static string NormalizeSubtitleLanguage(string? language, string fallback)
    {
        if (language is not null && language.Trim().Length == 0)
            return string.Empty;
        return NormalizeMediaLanguage(language, fallback);
    }

    private static string NormalizeMediaLanguage(string? language, string fallback)
    {
        string normalized = StremioLanguageCatalog.NormalizeCode(
            language,
            string.Empty);
        if (normalized.Length > 0)
            return normalized;

        return language?.Trim().ToLowerInvariant() switch
        {
            "english" => "eng",
            "türkçe" or "turkish" => "tur",
            _ => fallback,
        };
    }

}

/// <summary>
/// A small, AOT-safe codec.  Keeping persistence independent from JSON
/// reflection also lets new fields be added without invalidating old data.
/// </summary>
public static class StremioSettingsCodec
{
    private const string Version = "6";
    private const string LegacyVersionFive = "5";
    private const string LegacyVersionFour = "4";
    private const string LegacyVersionThree = "3";
    private const string LegacyVersionTwo = "2";
    private const string LegacyVersion = "1";

    public static string Serialize(StremioUserSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        StremioUserSettings value = settings.Normalize();
        return string.Join(
            ';',
            Version,
            value.InterfaceLanguage,
            Format(value.EscapeExitsFullScreen),
            Format(value.BlurUnwatchedEpisodeImages),
            Format(value.GamepadSupport),
            value.DefaultSubtitleLanguage,
            value.SecondarySubtitleLanguage,
            value.SubtitleSizePercent.ToString(CultureInfo.InvariantCulture),
            value.DefaultAudioLanguage,
            Format(value.SurroundSound),
            value.SeekSeconds.ToString(CultureInfo.InvariantCulture),
            Format(value.AutoPlayNextEpisode),
            value.CacheSizeMiB.ToString(CultureInfo.InvariantCulture),
            value.TorrentProfile,
            value.ShiftSeekSeconds.ToString(CultureInfo.InvariantCulture),
            Format(value.PlayInBackground),
            Format(value.PauseWhenMinimized),
            value.SubtitleForegroundColor,
            value.SubtitleBackgroundColor,
            value.SubtitleOutlineColor,
            value.NextVideoPopupDurationSeconds.ToString(CultureInfo.InvariantCulture),
            value.SubtitleStyle,
            Format(value.SubtitleBold));
    }

    public static StremioUserSettings Deserialize(string? stored)
    {
        if (string.IsNullOrWhiteSpace(stored))
            return StremioUserSettings.Default;

        string[] fields = stored.Split(';');
        bool isCurrent = fields.Length == 23 &&
            string.Equals(fields[0], Version, StringComparison.Ordinal);
        bool isVersionFive = fields.Length == 22 &&
            string.Equals(fields[0], LegacyVersionFive, StringComparison.Ordinal);
        bool isVersionFour = fields.Length == 21 &&
            string.Equals(fields[0], LegacyVersionFour, StringComparison.Ordinal);
        bool isVersionThree = fields.Length == 20 &&
            string.Equals(fields[0], LegacyVersionThree, StringComparison.Ordinal);
        bool isVersionTwo = fields.Length == 14 &&
            string.Equals(fields[0], LegacyVersionTwo, StringComparison.Ordinal);
        bool isLegacy = fields.Length == 13 &&
            string.Equals(fields[0], LegacyVersion, StringComparison.Ordinal);
        if (!isCurrent && !isVersionFive && !isVersionFour && !isVersionThree && !isVersionTwo && !isLegacy)
            return StremioUserSettings.Default;

        try
        {
            bool hasAudioLanguage = !isLegacy;
            bool hasPlayerSettings = isCurrent || isVersionFive || isVersionFour || isVersionThree;
            bool hasSubtitleStyle = isCurrent || isVersionFive;
            int offset = hasAudioLanguage ? 1 : 0;
            StremioUserSettings settings = new StremioUserSettings
            {
                InterfaceLanguage = fields[1],
                EscapeExitsFullScreen = ParseBoolean(fields[2]),
                BlurUnwatchedEpisodeImages = ParseBoolean(fields[3]),
                GamepadSupport = ParseBoolean(fields[4]),
                DefaultSubtitleLanguage = fields[5],
                SecondarySubtitleLanguage = fields[6],
                SubtitleSizePercent = ParseInteger(fields[7]),
                DefaultAudioLanguage = hasAudioLanguage
                    ? fields[8]
                    : "eng",
                SurroundSound = ParseBoolean(fields[8 + offset]),
                SeekSeconds = ParseInteger(fields[9 + offset]),
                AutoPlayNextEpisode = ParseBoolean(fields[10 + offset]),
                CacheSizeMiB = ParseInteger(fields[11 + offset]),
                TorrentProfile = fields[12 + offset],
                ShiftSeekSeconds = hasPlayerSettings
                    ? ParseInteger(fields[14])
                    : 3,
                PlayInBackground = !hasPlayerSettings ||
                    ParseBoolean(fields[15]),
                PauseWhenMinimized = hasPlayerSettings &&
                    ParseBoolean(fields[16]),
                SubtitleForegroundColor = hasPlayerSettings
                    ? fields[17]
                    : "#FFFFFFFF",
                SubtitleBackgroundColor = hasPlayerSettings
                    ? fields[18]
                    : "#00000000",
                SubtitleOutlineColor = hasPlayerSettings
                    ? fields[19]
                    : "#FF000000",
                NextVideoPopupDurationSeconds = hasSubtitleStyle || isVersionFour
                    ? ParseInteger(fields[20])
                    : 35,
                SubtitleStyle = hasSubtitleStyle ? fields[21] : "shadow",
                SubtitleBold = isCurrent && ParseBoolean(fields[22]),
            }.Normalize();

            if (!hasSubtitleStyle &&
                (settings.SubtitleForegroundColor != StremioUserSettings.Default.SubtitleForegroundColor ||
                 settings.SubtitleBackgroundColor != StremioUserSettings.Default.SubtitleBackgroundColor ||
                 settings.SubtitleOutlineColor != StremioUserSettings.Default.SubtitleOutlineColor))
            {
                settings = settings with { SubtitleStyle = "custom" };
            }

            return settings;
        }
        catch (FormatException)
        {
            return StremioUserSettings.Default;
        }
        catch (OverflowException)
        {
            return StremioUserSettings.Default;
        }
    }

    private static string Format(bool value) => value ? "1" : "0";

    private static bool ParseBoolean(string value) => value switch
    {
        "1" => true,
        "0" => false,
        _ => throw new FormatException("Invalid Boolean setting."),
    };

    private static int ParseInteger(string value) =>
        int.Parse(value, NumberStyles.None, CultureInfo.InvariantCulture);
}
