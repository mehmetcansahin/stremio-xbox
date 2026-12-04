using System;
using System.Collections.Generic;
using System.Globalization;

namespace Stremio.Settings;

/// <summary>
/// Official Stremio media-language catalog, mirrored from
/// stremio-web/src/common/languageNames.json.
/// </summary>
public sealed record StremioLanguageOption(string Code, string Name);

public static class StremioLanguageCatalog
{
    public static IReadOnlyList<StremioLanguageOption> All { get; } =
    [
        new("abk", "Аҧсуа бызшәа"),
        new("aar", "Afaraf"),
        new("afr", "Afrikaans"),
        new("aka", "Akan"),
        new("sqi", "Gjuha shqipe"),
        new("amh", "አማርኛ"),
        new("ara", "العربية"),
        new("arg", "Aragonés"),
        new("hye", "Հայերեն"),
        new("asm", "অসমীয়া"),
        new("ava", "Авар мацӀ"),
        new("ave", "Avesta"),
        new("aym", "Aymar aru"),
        new("aze", "Azərbaycan dili"),
        new("bam", "Bamanankan"),
        new("bak", "Башҡорт теле"),
        new("eus", "Euskara"),
        new("bel", "Беларуская мова"),
        new("ben", "বাংলা"),
        new("bih", "भोजपुरी"),
        new("bis", "Bislama"),
        new("bos", "Bosanski jezik"),
        new("bre", "Brezhoneg"),
        new("bul", "Български език"),
        new("mya", "ဗမာစာ"),
        new("cat", "Català"),
        new("cha", "Chamoru"),
        new("che", "Нохчийн мотт"),
        new("nya", "ChiCheŵa"),
        new("zho", "中文 (Zhōngwén)"),
        new("chv", "Чӑваш чӗлхи"),
        new("cor", "Kernewek"),
        new("cos", "Corsu"),
        new("cre", "ᓀᐦᐃᔭᐍᐏᐣ"),
        new("hrv", "Hrvatski jezik"),
        new("ces", "Čeština"),
        new("dan", "Dansk"),
        new("div", "ދިވެހި"),
        new("nld", "Nederlands"),
        new("dzo", "རྫོང་ཁ"),
        new("eng", "English"),
        new("epo", "Esperanto"),
        new("est", "Eesti"),
        new("ewe", "Eʋegbe"),
        new("fao", "Føroyskt"),
        new("fij", "Vosa Vakaviti"),
        new("fin", "Suomi"),
        new("fre", "Français"),
        new("ful", "Fulfulde"),
        new("glg", "Galego"),
        new("kat", "ქართული"),
        new("ger", "Deutsch"),
        new("ell", "Ελληνικά"),
        new("grn", "Avañe'ẽ"),
        new("guj", "ગુજરાતી"),
        new("hat", "Kreyòl ayisyen"),
        new("hau", "Hausa"),
        new("heb", "עברית"),
        new("her", "Otjiherero"),
        new("hin", "हिन्दी"),
        new("hmo", "Hiri Motu"),
        new("hun", "Magyar"),
        new("ina", "Interlingua"),
        new("ind", "Bahasa Indonesia"),
        new("ile", "Interlingue"),
        new("gle", "Gaeilge"),
        new("ibo", "Asụsụ Igbo"),
        new("ipk", "Iñupiaq"),
        new("ido", "Ido"),
        new("isl", "Íslenska"),
        new("ita", "Italiano"),
        new("iku", "ᐃᓄᒃᑎᑐᑦ"),
        new("jpn", "日本語 (にほんご)"),
        new("jav", "Basa Jawa"),
        new("kal", "Kalaallisut"),
        new("kan", "ಕನ್ನಡ"),
        new("kau", "Kanuri"),
        new("kas", "कश्मीरी"),
        new("kaz", "Қазақ тілі"),
        new("khm", "ខ្មែរ"),
        new("kik", "Gĩkũyũ"),
        new("kin", "Ikinyarwanda"),
        new("kir", "Кыргызча"),
        new("kom", "Коми кыв"),
        new("kon", "KiKongo"),
        new("kor", "한국어 (韓國語)"),
        new("kur", "Kurdî"),
        new("kua", "Kuanyama"),
        new("lat", "Latine"),
        new("ltz", "Lëtzebuergesch"),
        new("lug", "Luganda"),
        new("lim", "Limburgs"),
        new("lin", "Lingála"),
        new("lao", "ພາສາລາວ"),
        new("lit", "Lietuvių kalba"),
        new("lub", "Tshiluba"),
        new("lav", "Latviešu valoda"),
        new("glv", "Gaelg"),
        new("mkd", "Македонски јазик"),
        new("mlg", "Fiteny malagasy"),
        new("msa", "Bahasa Melayu"),
        new("mal", "മലയാളം"),
        new("mlt", "Malti"),
        new("mri", "Te reo Māori"),
        new("mar", "मराठी"),
        new("mah", "Kajin M̧ajeļ"),
        new("mon", "Монгол"),
        new("nau", "Ekakairũ Naoero"),
        new("nav", "Diné bizaad"),
        new("nob", "Norsk bokmål"),
        new("nde", "IsiNdebele"),
        new("nep", "नेपाली"),
        new("ndo", "Owambo"),
        new("nno", "Norsk nynorsk"),
        new("nor", "Norsk"),
        new("iii", "ꆈꌠ꒿ Nuosuhxop"),
        new("nbl", "IsiNdebele"),
        new("oci", "Occitan"),
        new("oji", "ᐊᓂᔑᓈᐯᒧᐎᓐ"),
        new("chu", "Ѩзыкъ словѣньскъ"),
        new("orm", "Afaan Oromoo"),
        new("ori", "ଓଡ଼ିଆ"),
        new("oss", "Ирон æвзаг"),
        new("pan", "ਪੰਜਾਬੀ"),
        new("pli", "पाऴि"),
        new("fas", "فارسی"),
        new("pol", "Polski"),
        new("pus", "پښتو"),
        new("por", "Português"),
        new("pob", "Português Brazil"),
        new("que", "Runa Simi"),
        new("roh", "Rumantsch grischun"),
        new("run", "Ikirundi"),
        new("ron", "Limba română"),
        new("rus", "Русский язык"),
        new("san", "संस्कृतम्"),
        new("srd", "Sardu"),
        new("snd", "सिन्धी"),
        new("sme", "Davvisámegiella"),
        new("smo", "Gagana fa'a Samoa"),
        new("sag", "Yângâ tî sängö"),
        new("srp", "Српски језик"),
        new("gla", "Gàidhlig"),
        new("sna", "ChiShona"),
        new("sin", "සිංහල"),
        new("slk", "Slovenčina"),
        new("slv", "Slovenski jezik"),
        new("som", "Soomaaliga"),
        new("sot", "Sesotho"),
        new("spa", "Español"),
        new("sun", "Basa Sunda"),
        new("swa", "Kiswahili"),
        new("ssw", "SiSwati"),
        new("swe", "Svenska"),
        new("tam", "தமிழ்"),
        new("tel", "తెలుగు"),
        new("tgk", "Тоҷикӣ"),
        new("tha", "ไทย"),
        new("tir", "ትግርኛ"),
        new("bod", "བོད་ཡིག"),
        new("tuk", "Türkmen"),
        new("tgl", "Wikang Tagalog"),
        new("tsn", "Setswana"),
        new("ton", "Faka Tonga"),
        new("tur", "Türkçe"),
        new("tso", "Xitsonga"),
        new("tat", "Татар теле"),
        new("twi", "Twi"),
        new("tah", "Reo Tahiti"),
        new("uig", "Uyƣurqə"),
        new("ukr", "Українська мова"),
        new("urd", "اردو"),
        new("uzb", "O'zbek"),
        new("ven", "Tshivenḓa"),
        new("vie", "Tiếng Việt"),
        new("vol", "Volapük"),
        new("wln", "Walon"),
        new("cym", "Cymraeg"),
        new("wol", "Wollof"),
        new("fry", "Frysk"),
        new("xho", "IsiXhosa"),
        new("yid", "ייִדיש"),
        new("yor", "Yorùbá"),
        new("zha", "Saɯ cueŋƅ"),
        new("zul", "IsiZulu"),
    ];

    private static readonly HashSet<string> Codes = new(
        System.Linq.Enumerable.Select(All, option => option.Code),
        StringComparer.OrdinalIgnoreCase);

    private static readonly Dictionary<string, string> NamesByCode =
        System.Linq.Enumerable.ToDictionary(
            All,
            option => option.Code,
            option => option.Name,
            StringComparer.OrdinalIgnoreCase);

    private static readonly IReadOnlyDictionary<string, string> TerminologyAliases =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["alb"] = "sqi",
            ["arm"] = "hye",
            ["baq"] = "eus",
            ["bur"] = "mya",
            ["chi"] = "zho",
            ["cze"] = "ces",
            ["deu"] = "ger",
            ["dut"] = "nld",
            ["fra"] = "fre",
            ["geo"] = "kat",
            ["gre"] = "ell",
            ["ice"] = "isl",
            ["mac"] = "mkd",
            ["mao"] = "mri",
            ["may"] = "msa",
            ["per"] = "fas",
            ["rum"] = "ron",
            ["slo"] = "slk",
            ["tib"] = "bod",
            ["wel"] = "cym",
        };

    public static string NormalizeCode(string? value, string fallback)
    {
        string normalized = value?.Trim().ToLowerInvariant() ?? string.Empty;
        if (normalized.Length == 0)
            return fallback;

        if (Codes.Contains(normalized))
            return normalized;
        if (TerminologyAliases.TryGetValue(normalized, out string? alias) &&
            Codes.Contains(alias))
        {
            return alias;
        }

        try
        {
            CultureInfo culture = CultureInfo.GetCultureInfo(
                normalized.Replace('_', '-'));
            string alpha3 = culture.ThreeLetterISOLanguageName.ToLowerInvariant();
            if (TerminologyAliases.TryGetValue(alpha3, out alias))
                alpha3 = alias;
            if (Codes.Contains(alpha3))
                return alpha3;
        }
        catch (CultureNotFoundException)
        {
        }

        return fallback;
    }

    /// <summary>
    /// The catalog's name for a language code in any form NormalizeCode
    /// accepts ("en", "eng", "pt-BR"), or null when the catalog has none.
    /// </summary>
    public static string? FindName(string? value)
    {
        string code = NormalizeCode(value, string.Empty);
        return code.Length > 0 && NamesByCode.TryGetValue(code, out string? name)
            ? name
            : null;
    }
}

