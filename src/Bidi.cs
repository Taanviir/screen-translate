using System.Text;

namespace ScreenTranslate;

static class Bidi
{
    /// <summary>The recognizer reads images left to right, so right-to-left text arrives reversed; numbers and Latin words do not.</summary>
    public static string ToLogicalOrder(List<string> visual)
    {
        if (!visual.Any(IsRightToLeft)) return string.Concat(visual);
        var result = new StringBuilder();
        for (int i = visual.Count - 1; i >= 0;)
        {
            if (!IsLeftToRight(visual[i])) { result.Append(Mirror(visual[i--])); continue; }
            int start = i;
            while (start > 0 && !IsRightToLeft(visual[start - 1])) start--;
            while (!IsLeftToRight(visual[start])) start++;
            for (int j = start; j <= i; j++) result.Append(visual[j]);
            i = start - 1;
        }
        return result.ToString();
    }

    /// <summary>Puts words found from left to right in reading order. Neighbouring Latin words keep their own order, numbers do not.</summary>
    public static string JoinWords(IReadOnlyList<string> visual)
    {
        var result = new List<string>();
        for (int i = visual.Count - 1; i >= 0;)
        {
            int start = i;
            while (start >= 0 && !HasRightToLeft(visual[start])) start--;
            var run = visual.Skip(start + 1).Take(i - start);
            result.AddRange((run.Any(w => w.Any(char.IsLetter)) ? [string.Join(' ', run)] : run.Reverse()).Select(PunctuationLast));
            if (start >= 0) result.Add(visual[start]);
            i = start - 1;
        }
        return string.Join(' ', result);
    }

    /// <summary>What stands left of a number or Latin name in a right-to-left line comes after it.</summary>
    static string PunctuationLast(string text)
    {
        var rest = text.TrimStart('.', ',', ':', ';', '!', '?', '،', '؛', '؟');
        return rest + text[..^rest.Length];
    }

    public static bool HasRightToLeft(string text) => text.Any(c => IsRightToLeft(c.ToString()));

    static bool IsRightToLeft(string s) => s.Length > 0 && (s[0] is >= '\u0590' and <= '\u08FF' or >= '\uFB1D' and <= '\uFEFC') && char.IsLetter(s[0]);
    static bool IsLeftToRight(string s) => s.Length > 0 && char.IsLetterOrDigit(s[0]) && !IsRightToLeft(s);
    static string Mirror(string s) => s switch { "(" => ")", ")" => "(", "[" => "]", "]" => "[", "«" => "»", "»" => "«", _ => s };
}
