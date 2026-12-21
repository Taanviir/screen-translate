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

    static bool IsRightToLeft(string s) => s.Length > 0 && (s[0] is >= '\u0590' and <= '\u08FF' or >= '\uFB1D' and <= '\uFEFC') && !char.IsDigit(s[0]);
    static bool IsLeftToRight(string s) => s.Length > 0 && char.IsLetterOrDigit(s[0]) && !IsRightToLeft(s);
    static string Mirror(string s) => s switch { "(" => ")", ")" => "(", "[" => "]", "]" => "[", "«" => "»", "»" => "«", _ => s };
}
