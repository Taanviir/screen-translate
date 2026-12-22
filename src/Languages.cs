namespace ScreenTranslate;

/// <param name="Pack">OCR model that reads this language, or null when none does and it can only be a target.</param>
public sealed record Language(string Name, string Code, string? Pack)
{
    public string GoogleCode => Code switch { "zh" => "zh-CN", "zh-Hant" => "zh-TW", "nb" => "no", _ => Code };

    public string DeepLSource => Code.Split('-')[0].ToUpperInvariant();

    public string DeepLTarget => Code switch
    {
        "en" => "EN-US",
        "pt" => "PT-BR",
        "zh" => "ZH-HANS",
        _ => Code.ToUpperInvariant(),
    };

    public bool IsRightToLeft => Code is "ar" or "fa" or "ur" or "ug" or "he" or "yi" or "ps" or "sd" or "ckb";

    public override string ToString() => Name;
}

public static class Languages
{
    public const string Main = "PP-OCRv6_rec_small";
    const string Korean = "korean_PP-OCRv5_rec_mobile", EastSlavic = "eslav_PP-OCRv5_rec_mobile",
        Cyrillic = "cyrillic_PP-OCRv5_rec_mobile", Arabic = "arabic_PP-OCRv5_rec_mobile",
        Devanagari = "devanagari_PP-OCRv5_rec_mobile", Thai = "th_PP-OCRv5_rec_mobile",
        Greek = "el_PP-OCRv5_rec_mobile", Tamil = "ta_PP-OCRv5_rec_mobile", Telugu = "te_PP-OCRv5_rec_mobile";

    public static readonly string[] ScriptPacks =
        [Korean, EastSlavic, Cyrillic, Arabic, Devanagari, Thai, Greek, Tamil, Telugu];

    public static bool IsRightToLeftPack(string pack) => pack == Arabic;

    public static readonly Language[] All = Build().OrderBy(l => l.Name, StringComparer.Ordinal).ToArray();

    public static readonly Language[] Readable = All.Where(l => l.Pack != null).ToArray();

    public static Language? Find(string? code) => All.FirstOrDefault(l => l.Code == code);

    static IEnumerable<Language> Build()
    {
        (string? Pack, string List)[] groups =
        [
            (Main, "English:en,Chinese:zh,Traditional Chinese:zh-Hant,Japanese:ja,French:fr,German:de,Spanish:es," +
                "Portuguese:pt,Italian:it,Dutch:nl,Polish:pl,Czech:cs,Slovak:sk,Slovenian:sl,Croatian:hr,Romanian:ro," +
                "Hungarian:hu,Turkish:tr,Azerbaijani:az,Uzbek:uz,Vietnamese:vi,Indonesian:id,Malay:ms,Filipino:tl," +
                "Swedish:sv,Norwegian:nb,Danish:da,Finnish:fi,Estonian:et,Latvian:lv,Lithuanian:lt,Icelandic:is," +
                "Irish:ga,Welsh:cy,Catalan:ca,Galician:gl,Basque:eu,Albanian:sq,Afrikaans:af,Swahili:sw,Maltese:mt," +
                "Luxembourgish:lb"),
            (Korean, "Korean:ko"),
            (EastSlavic, "Russian:ru,Ukrainian:uk,Belarusian:be"),
            (Cyrillic, "Bulgarian:bg,Serbian:sr,Macedonian:mk,Kyrgyz:ky,Tajik:tg,Tatar:tt,Bashkir:ba"),
            (Arabic, "Arabic:ar,Persian:fa,Urdu:ur,Uyghur:ug,Pashto:ps,Sindhi:sd"),
            (Devanagari, "Hindi:hi,Marathi:mr,Nepali:ne,Sanskrit:sa"),
            (Thai, "Thai:th"),
            (Greek, "Greek:el"),
            (Tamil, "Tamil:ta"),
            (Telugu, "Telugu:te"),
            (null, "Hebrew:he,Bengali:bn,Gujarati:gu,Punjabi:pa,Kannada:kn,Malayalam:ml,Sinhala:si,Odia:or," +
                "Assamese:as,Khmer:km,Lao:lo,Burmese:my,Georgian:ka,Armenian:hy,Amharic:am,Central Kurdish:ckb," +
                "Yiddish:yi,Somali:so,Javanese:jv,Sundanese:su,Cebuano:ceb,Malagasy:mg,Haitian Creole:ht,Esperanto:eo"),
        ];
        foreach (var (pack, list) in groups)
            foreach (var entry in list.Split(','))
                yield return new Language(entry.Split(':')[0], entry.Split(':')[1], pack);
    }
}
