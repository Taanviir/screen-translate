using System.Text.RegularExpressions;

namespace ScreenTranslate;

/// <summary>Text to translate as one unit: a label, or a paragraph that wrapped over several lines.</summary>
public sealed record TextBlock(string Text, Box Box, int LineHeight, int Lines)
{
    public bool IsRightToLeft => Text.Count(c => Bidi.HasRightToLeft(c.ToString())) * 2 > Text.Count(char.IsLetter);
}

public static partial class Layout
{
    const int MostTogether = 10;

    /// <summary>Puts menu items and buttons that sit near each other together, and everything else on its own.</summary>
    public static List<List<T>> Batch<T>(IEnumerable<T> items, Func<T, TextBlock> blockOf)
    {
        var batches = new List<List<T>>();
        foreach (var item in items)
        {
            var block = blockOf(item);
            var near = IsLabel(block) ? batches.Where(b => b.Any(o => AreNeighbours(blockOf(o), block))).ToList() : [];
            batches.RemoveAll(near.Contains);
            batches.Add([.. near.SelectMany(b => b), item]);
        }
        return batches.SelectMany(b => InReadingOrder(b, blockOf).Chunk(MostTogether)).Select(b => b.ToList()).ToList();
    }

    /// <summary>Row by row. Text on one row can differ by a few pixels in height, so sorting by position alone would shuffle it.</summary>
    public static List<T> InReadingOrder<T>(IEnumerable<T> items, Func<T, TextBlock> blockOf)
    {
        var rows = new List<List<T>>();
        foreach (var item in items.OrderBy(i => blockOf(i).Box.Y))
        {
            var box = blockOf(item).Box;
            if (rows.Count > 0 && box.Y < blockOf(rows[^1][0]).Box.Y + blockOf(rows[^1][0]).LineHeight / 2) rows[^1].Add(item);
            else rows.Add([item]);
        }
        return rows.SelectMany(r => r.OrderBy(i => blockOf(i).Box.X)).ToList();
    }

    static bool AreNeighbours(TextBlock a, TextBlock b)
    {
        int reach = Math.Min(a.LineHeight, b.LineHeight) * 4;
        return IsLabel(a) && !ChangesScript(a.Text, b.Text)
            && new Box(a.Box.X - reach, a.Box.Y - reach, a.Box.W + 2 * reach, a.Box.H + 2 * reach).Intersects(b.Box);
    }

    static bool IsLabel(TextBlock block)
    {
        var text = block.Text;
        if (block.Lines > 1 || text.AsSpan().ContainsAny(".,;!?。、！？，；") && !text.EndsWith("...")) return false;
        return IsUnspaced(text) ? text.Length <= 14 : text.Length <= 36 && text.Count(c => c == ' ') < 4;
    }

    public static List<TextBlock> Group(IEnumerable<TextLine> lines)
    {
        var columns = new List<List<TextLine>>();
        foreach (var line in lines.OrderBy(l => l.Box.Y).ThenBy(l => l.Box.X))
        {
            var column = columns.Where(c => Follows(c[^1].Box, line.Box) && !ChangesScript(c[^1].Text, line.Text)).MinBy(c => line.Box.Y - c[^1].Box.Bottom);
            if (column != null) column.Add(line);
            else columns.Add([line]);
        }
        return columns.SelectMany(SplitAtLargerGaps).SelectMany(SplitWhereNotWrapped).OrderBy(b => b.Box.Y).ToList();
    }

    /// <summary>Lines that could be one paragraph, going by their places alone. Each group can be read and put together without the others.</summary>
    public static List<List<Box>> Connected(IEnumerable<Box> lines)
    {
        var groups = new List<List<Box>>();
        foreach (var line in lines.OrderBy(l => l.Y).ThenBy(l => l.X))
        {
            var above = groups.Where(g => g.Any(l => Follows(l, line))).ToList();
            groups.RemoveAll(above.Contains);
            groups.Add([.. above.SelectMany(g => g), line]);
        }
        return groups;
    }

    /// <summary>One line is mostly in a script the other does not use at all, so they are not one paragraph.</summary>
    static bool ChangesScript(string a, string b)
    {
        int inA = a.Count(IsNotLatin), inB = b.Count(IsNotLatin);
        return inA == 0 && inB * 2 > b.Count(char.IsLetter) || inB == 0 && inA * 2 > a.Count(char.IsLetter);
    }

    static bool IsNotLatin(char c) => c >= '\u0370' && char.IsLetter(c);

    static bool Follows(Box above, Box below)
    {
        int height = Math.Min(above.H, below.H);
        // The last characters of a paragraph can wrap alone, and such short text gets a taller box than a long line.
        bool isRemainder = above.W > above.H * 8 && below.W < below.H * 3 && (Math.Abs(above.X - below.X) < height / 2 || Math.Abs(above.Right - below.Right) < height / 2);
        bool sameSize = Math.Max(above.H, below.H) < height * (isRemainder ? 1.7 : 1.4);
        int gap = below.Y - above.Bottom;
        bool aligned = Math.Abs(above.X - below.X) < height || Math.Abs(above.Right - below.Right) < height
            || Math.Abs(above.X + above.Right - below.X - below.Right) < height * 2;
        return sameSize && gap > -height * 0.6 && gap < height * 1.2 && aligned && below.W > below.H && above.W > above.H;
    }

    /// <summary>The lines of one paragraph are evenly spaced, so a larger gap separates a heading or the next paragraph.</summary>
    static IEnumerable<List<TextLine>> SplitAtLargerGaps(List<TextLine> column)
    {
        var part = new List<TextLine> { column[0] };
        if (column.Count > 1)
        {
            var gaps = column.Zip(column.Skip(1), (a, b) => b.Box.Y + b.Box.H / 2.0 - a.Box.Y - a.Box.H / 2.0).ToArray();
            double most = gaps.Min() + column.Min(l => l.Box.H) * 0.35;
            for (int i = 1; i < column.Count; i++)
            {
                if (gaps[i - 1] > most)
                {
                    yield return part;
                    part = [];
                }
                part.Add(column[i]);
            }
        }
        yield return part;
    }

    static bool IsWideGap(Box above, Box below) => below.Y - above.Bottom >= Math.Min(above.H, below.H) * 0.5;

    /// <summary>
    /// A line wrapped only if the next line's first word would not have fitted after it. That keeps most lists apart,
    /// as does treating columns too narrow for prose as menus.
    /// </summary>
    static IEnumerable<TextBlock> SplitWhereNotWrapped(List<TextLine> column)
    {
        int width = column.Max(l => l.Box.W);
        bool prose = column.Max(l => l.Text.Length) >= (IsUnspaced(column[0].Text) ? 10 : 24);
        bool sentences = column.Any(l => SentenceMark().IsMatch(l.Text)), marked = column.Count(l => ListMark().IsMatch(l.Text)) > 1;
        var wraps = column.Zip(column.Skip(1), (line, next) => prose && line.Box.W + FirstWordWidth(next) > width
            && (!IsWideGap(line.Box, next.Box) || sentences && !SentenceEnd().IsMatch(line.Text)) && !(marked && ListMark().IsMatch(next.Text))).ToArray();
        if (!sentences && !marked && IsList(column, wraps)) Array.Clear(wraps);

        var paragraph = new List<TextLine> { column[0] };
        for (int i = 1; i < column.Count; i++)
        {
            if (!wraps[i - 1])
            {
                yield return Join(paragraph);
                paragraph = [];
            }
            paragraph.Add(column[i]);
        }
        yield return Join(paragraph);
    }

    /// <summary>Items of about the same length look like a wrapped paragraph, but a paragraph that long has a comma or full stop somewhere.</summary>
    static bool IsList(List<TextLine> column, bool[] wraps) => column.Count > 3
        || column.Count == 3 && (wraps.Contains(false) || IsUnspaced(column[0].Text) || column.All(l => char.IsUpper(l.Text[0])));

    [GeneratedRegex(@"[،؛؟。，、；！？]|\p{L}[.,;!?](\s|$)")]
    private static partial Regex SentenceMark();

    [GeneratedRegex(@"[.!?。！？؟]\s*$")]
    private static partial Regex SentenceEnd();

    [GeneratedRegex(@"^([•·▪●○◦‣*–-]\s?|\.\s|\(?(\d{1,2}|\p{L})[.)、]\s?)(?=[\p{L}\d])")]
    private static partial Regex ListMark();

    static double FirstWordWidth(TextLine line)
    {
        double perCharacter = line.Box.W / (double)line.Text.Length;
        int space = line.Text.IndexOf(' ');
        if (IsUnspaced(line.Text)) return perCharacter * 2.5;
        return (space < 0 ? line.Text.Length : space + 1) * perCharacter;
    }

    static TextBlock Join(List<TextLine> lines)
    {
        var text = lines[0].Text;
        foreach (var line in lines.Skip(1))
            text = IsUnspaced(text) && (IsUnspaced(line.Text) || IsUnspaced(line.Text[..1])) ? text + line.Text
                : text.EndsWith('-') && text.Length > 1 && char.IsLetter(text[^2]) && char.IsLower(line.Text[0]) ? text[..^1] + line.Text
                : text + " " + line.Text;
        var box = lines.Select(l => l.Box).Aggregate((a, b) => a.Union(b));
        return new TextBlock(text, box, (int)lines.Average(l => Math.Min(l.Box.H, l.Box.W)), lines.Count);
    }

    /// <summary>Chinese, Japanese and Thai do not put spaces between words.</summary>
    static bool IsUnspaced(string text) =>
        text.Count(c => c is >= '\u3040' and <= '\u30FF' or >= '\u3400' and <= '\u9FFF' or >= '\u0E00' and <= '\u0E7F') * 2 > text.Length;
}
