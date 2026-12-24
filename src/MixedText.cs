using System.Text.RegularExpressions;

namespace ScreenTranslate;

/// <summary>Finds words in another script inside text that is mostly in the target language, such as a Chinese status in an English sentence.</summary>
public static partial class MixedText
{
    /// <returns>The language of those words, or null when there are none.</returns>
    public static Language? SourceIn(string text, Language to)
    {
        if (to.Pack != Languages.Main || to.Code is "zh" or "zh-Hant" or "ja") return null;
        var words = OtherScript().Matches(text);
        if (words.Count == 0 || words.Sum(w => w.Length) >= text.Count(char.IsLetter) - words.Sum(w => w.Length)) return null;
        var word = words[0];
        return Languages.Find(word.Groups["ar"].Success ? "ar" : word.Groups["ko"].Success ? "ko" : word.Groups["ru"].Success ? "ru"
            : word.Value.Any(c => c is >= '\u3040' and <= '\u30FF') ? "ja" : "zh");
    }

    /// <summary>At least two letters, because an icon is easily misread as a single one.</summary>
    [GeneratedRegex(@"(?<ar>[\u0621-\u064A\u066E-\u06D3]{2,})|(?<ko>[\uAC00-\uD7A3]{2,})|(?<ru>[\u0400-\u04FF]{2,})|[\u3040-\u30FA\u30FC-\u30FF\u3400-\u9FFF]{2,}")]
    private static partial Regex OtherScript();
}
