using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Stremio.Settings;

/// <summary>
/// Official interface-language options from
/// stremio-web/src/common/interfaceLanguages.json.
/// </summary>
public sealed record StremioInterfaceLanguage(
    string Locale,
    string MediaCode,
    string Name);

public static class StremioInterfaceLanguageCatalog
{
    public static IReadOnlyList<StremioInterfaceLanguage> All { get; } =
    [
        new("ar-AR", "ara", "العربية"),
        new("be-BY", "bel", "Беларуская"),
        new("bg-BG", "bul", "Български език"),
        new("bn-BD", "ben", "বাংলা"),
        new("ca-ES", "cat", "Català"),
        new("cs-CZ", "ces", "Čeština"),
        new("da-DK", "dan", "Dansk"),
        new("de-DE", "deu", "Deutsch"),
        new("el-GR", "ell", "Ελληνικά"),
        new("en-US", "eng", "English"),
        // Windows PRI does not recognize Stremio's synthetic eo-EO region.
        new("eo", "epo", "Esperanto"),
        new("es-ES", "spa", "Español"),
        new("et-EE", "est", "Eesti"),
        new("eu-ES", "eus", "Euskara"),
        new("fa-IR", "fas", "فارسی"),
        new("fi-FI", "fin", "Suomi"),
        new("fr-FR", "fre", "Français"),
        new("he-IL", "heb", "עברית"),
        new("hi-IN", "hin", "हिन्दी"),
        new("hr-HR", "hrv", "Hrvatski jezik"),
        new("hu-HU", "hun", "Magyar"),
        new("id-ID", "ind", "Bahasa Indonesia"),
        new("it-IT", "ita", "Italiano"),
        new("ja-JP", "jpn", "日本語 (にほんご)"),
        new("ko-KR", "kor", "한국어"),
        new("lt-LT", "lit", "Lietuvių"),
        new("mk-MK", "mkd", "Македонски јазик"),
        // Stremio's my-BM file is Malay (Bahasa Melayu), not Burmese, despite
        // the tag and the web label; see stremio-translations issue #681.
        new("ms-MY", "msa", "Bahasa Melayu"),
        new("ne-NP", "nep", "नेपाली"),
        new("nb-NO", "nob", "Norsk bokmål"),
        new("nl-NL", "nld", "Nederlands"),
        new("nn-NO", "nno", "Norsk nynorsk"),
        new("pa-IN", "pan", "ਪੰਜਾਬੀ"),
        new("pl-PL", "pol", "Polski"),
        new("pt-BR", "por", "Português Brazil"),
        new("pt-PT", "por", "Português"),
        new("ro-RO", "ron", "Română"),
        new("ru-RU", "rus", "Русский язык"),
        new("sk-SK", "slk", "Slovenčina"),
        new("sl-SL", "slv", "Slovenski jezik"),
        // Explicit script is required by Windows for Serbian resources.
        new("sr-Cyrl-RS", "srp", "Српски језик"),
        new("sv-SE", "swe", "Svenska"),
        new("te-IN", "tel", "తెలుగు"),
        new("ta-IN", "tam", "தமிழ்"),
        new("tr-TR", "tur", "Türkçe"),
        new("uk-UA", "ukr", "Українська мова"),
        new("ur-PK", "urd", "اُرْدُو"),
        new("vi-VN", "vie", "Tiếng Việt"),
        new("zh-CN", "zho", "中文(中华人民共和国)"),
        new("zh-HK", "zho", "中文(香港特别行政區)"),
        new("zh-TW", "zho", "中文(台灣)"),
    ];

    public static string NormalizeLocale(string? value, string fallback = "en-US")
    {
        string normalized = value?.Trim() ?? string.Empty;
        if (normalized.Length == 0)
            return fallback;

        // Accept the official web locale aliases while returning values that
        // Windows can use as resource language qualifiers.
        if (string.Equals(normalized, "eo-EO", StringComparison.OrdinalIgnoreCase))
            normalized = "eo";
        else if (string.Equals(normalized, "sr-RS", StringComparison.OrdinalIgnoreCase))
            normalized = "sr-Cyrl-RS";
        else if (string.Equals(normalized, "my-BM", StringComparison.OrdinalIgnoreCase))
            normalized = "ms-MY";
        else if (string.Equals(normalized, "tl-TM", StringComparison.OrdinalIgnoreCase))
            normalized = "ta-IN";

        StremioInterfaceLanguage? exact = All.FirstOrDefault(option =>
            string.Equals(option.Locale, normalized, StringComparison.OrdinalIgnoreCase));
        if (exact is not null)
            return exact.Locale;

        StremioInterfaceLanguage? byMediaCode = All.FirstOrDefault(option =>
            string.Equals(option.MediaCode, normalized, StringComparison.OrdinalIgnoreCase));
        if (byMediaCode is not null)
            return byMediaCode.Locale;

        if (string.Equals(normalized, "en", StringComparison.OrdinalIgnoreCase))
            return "en-US";
        if (string.Equals(normalized, "tr", StringComparison.OrdinalIgnoreCase))
            return "tr-TR";
        return fallback;
    }

    public static string GetMediaCode(string? locale)
    {
        string normalized = NormalizeLocale(locale);
        return All.First(option =>
            string.Equals(option.Locale, normalized, StringComparison.OrdinalIgnoreCase)).MediaCode;
    }

    public static CultureInfo GetCulture(string? locale)
    {
        string normalized = NormalizeLocale(locale);
        try
        {
            return CultureInfo.GetCultureInfo(normalized);
        }
        catch (CultureNotFoundException)
        {
            int separator = normalized.IndexOf('-');
            if (separator > 0)
            {
                try
                {
                    return CultureInfo.GetCultureInfo(normalized[..separator]);
                }
                catch (CultureNotFoundException)
                {
                }
            }

            return CultureInfo.InvariantCulture;
        }
    }
}
