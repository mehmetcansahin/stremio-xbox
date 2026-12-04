using System;

namespace Stremio.Addons;

/// <summary>A content type that official Stremio translates.</summary>
internal enum StremioTypeTranslation
{
    /// <summary>"movie": TYPE_movie.</summary>
    Movie,

    /// <summary>"series": TYPE_series.</summary>
    Series,

    /// <summary>"channel": TYPE_channel.</summary>
    Channel,

    /// <summary>"tv": TYPE_tv.</summary>
    Tv,

    /// <summary>"other": TYPE_other.</summary>
    Other,
}

/// <summary>
/// How official stremio-web names an addon or catalog type in the Addons,
/// Discover and Library type pickers and in catalog titles:
/// <c>t.stringWithPrefix(type, 'TYPE_')</c> (src/common/useTranslate.js).
/// The page looks the translation up in its resources.
/// </summary>
internal static class StremioTypeLabel
{
    /// <summary>
    /// The translation <paramref name="type"/> has, or null. The key is
    /// "TYPE_" + the type as written and i18next keys are case-sensitive,
    /// so only these lower-case spellings have one ("Movie" and "TV" do not).
    /// </summary>
    public static StremioTypeTranslation? Translation(string type) => type switch
    {
        "movie" => StremioTypeTranslation.Movie,
        "series" => StremioTypeTranslation.Series,
        "channel" => StremioTypeTranslation.Channel,
        "tv" => StremioTypeTranslation.Tv,
        "other" => StremioTypeTranslation.Other,
        _ => null,
    };

    /// <summary>
    /// The label of a type without a translation: stringWithPrefix's default,
    /// the first character upper-cased and the rest as written ("anime" →
    /// "Anime", "youTube" → "YouTube"). JavaScript's toUpperCase ignores the
    /// UI language, so a Turkish UI shows "Iptv", not "İptv".
    /// </summary>
    public static string Untranslated(string type)
    {
        ArgumentNullException.ThrowIfNull(type);
        return type.Length == 0
            ? type
            : char.ToUpperInvariant(type[0]) + type[1..];
    }
}
