using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Stremio.Settings;

/// <summary>The status line a saved Settings change shows.</summary>
internal enum StremioSettingsSaveNotice
{
    /// <summary>The change applies now.</summary>
    Saved,

    /// <summary>The interface language applies after a restart.</summary>
    RestartForLanguage,

    /// <summary>A streaming change (cache size, torrent profile) applies after a restart.</summary>
    RestartForStreaming,
}

/// <summary>
/// The Settings form's rules: the order of the language pickers, reading a
/// picker's number, which notice a save shows and where a section scrolls
/// to. The page keeps the controls and the localized text.
/// </summary>
internal static class StremioSettingsForm
{
    /// <summary>
    /// How far below the top of the form a selected section's heading stops,
    /// like the official pinned section offset.
    /// </summary>
    public const double SectionTopOffset = 44;

    /// <summary>
    /// The TV offset: below the 32 px TV gap between sections (ApplySettingsLayout), so no
    /// part of the section above shows over the heading (QA 567 showed a cut picker edge).
    /// </summary>
    public const double TelevisionSectionTopOffset = 28;

    /// <summary>
    /// The form's scroll offset that puts a section at <paramref name="topOffset"/>
    /// (<see cref="SectionTopOffset"/>, or <see cref="TelevisionSectionTopOffset"/> on TV):
    /// <paramref name="sectionTop"/> is the section's top relative to the form's viewport,
    /// never above the start.
    /// </summary>
    public static double SectionScrollOffset(double currentOffset, double sectionTop,
        double topOffset = SectionTopOffset) =>
        Math.Max(0, currentOffset + sectionTop - topOffset);

    /// <summary>
    /// A picker item's number tag, or <paramref name="fallback"/> when the
    /// tag is not a plain non-negative number.
    /// </summary>
    public static int ParseInteger(string tag, int fallback) =>
        int.TryParse(tag, NumberStyles.None, CultureInfo.InvariantCulture, out int value)
            ? value
            : fallback;

    /// <summary>
    /// The notice a save shows: the interface language and streaming changes
    /// apply after a restart, the language first.
    /// </summary>
    public static StremioSettingsSaveNotice SaveNotice(
        bool languageChanged,
        bool streamingChanged) =>
        languageChanged
            ? StremioSettingsSaveNotice.RestartForLanguage
            : streamingChanged
                ? StremioSettingsSaveNotice.RestartForStreaming
                : StremioSettingsSaveNotice.Saved;

    /// <summary>
    /// The subtitle and audio language pickers' languages: the interface
    /// language's own first, then by name in <paramref name="culture"/>.
    /// </summary>
    public static IReadOnlyList<StremioLanguageOption> MediaLanguages(
        string interfaceLanguage,
        CultureInfo culture)
    {
        string preferredCode = StremioInterfaceLanguageCatalog.GetMediaCode(interfaceLanguage);
        return StremioLanguageCatalog.All
            .OrderBy(
                option => string.Equals(
                    option.Code,
                    preferredCode,
                    StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .ThenBy(option => option.Name, StringComparer.Create(culture, ignoreCase: true))
            .ToArray();
    }

    /// <summary>
    /// The interface language picker's languages: the current one first,
    /// then by name in <paramref name="culture"/>.
    /// </summary>
    public static IReadOnlyList<StremioInterfaceLanguage> InterfaceLanguages(
        string interfaceLanguage,
        CultureInfo culture)
    {
        string currentLocale = StremioInterfaceLanguageCatalog.NormalizeLocale(interfaceLanguage);
        return StremioInterfaceLanguageCatalog.All
            .OrderBy(
                option => string.Equals(
                    option.Locale,
                    currentLocale,
                    StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .ThenBy(option => option.Name, StringComparer.Create(culture, ignoreCase: true))
            .ToArray();
    }
}
