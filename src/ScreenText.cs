using System.Collections.Concurrent;
using System.Windows.Automation;
using System.Windows.Automation.Text;
using Rect = System.Windows.Rect;

namespace ScreenTranslate;

/// <summary>
/// Asks browsers and editors for the text they show, the way a screen reader does. It is exact and takes milliseconds,
/// but not every app answers, so the picture still says where text is and has to be read wherever this finds nothing.
/// </summary>
public static class ScreenText
{
    const int LongestParagraph = 4000, OuterContainers = 2;
    static readonly ParallelOptions Together = new() { MaxDegreeOfParallelism = 4 };

    /// <summary>With less of a paragraph in view, the translation of all of it would not fit.</summary>
    public const double MostOfIt = 0.6;

    /// <summary>What browsers put where a picture or button is.</summary>
    const char Picture = '\uFFFC';

    /// <summary>In a browser every single word offers its text too, so only a whole page or editor will do.</summary>
    static readonly Condition Document = new AndCondition(
        new PropertyCondition(AutomationElement.IsTextPatternAvailableProperty, true),
        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Document));

    static readonly Condition Pieces = new OrCondition(
        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text),
        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Hyperlink));

    /// <param name="Lines">The lines of the picture that it covers.</param>
    public sealed record Paragraph(TextBlock Block, List<Box> Lines);

    sealed record Answer(string Text, Rect Area, TextPatternRange? Range = null);

    /// <param name="lines">Where the picture has text.</param>
    /// <param name="origin">Where the picture is on the screen.</param>
    /// <param name="windows">The windows from front to back when the picture was taken.</param>
    /// <param name="labels">What those windows show outside pages and documents.</param>
    /// <param name="patience">How long to wait, because an app that hangs must not hold up the translation.</param>
    public static List<Paragraph> Read(List<Box> lines, Box origin, IReadOnlyList<AppWindow> windows, Labels labels, TimeSpan patience)
    {
        var byWindow = lines.GroupBy(l => windows.FirstOrDefault(w => w.Box.DistanceTo(origin.X + l.X + l.W / 2, origin.Y + l.Y + l.H / 2) == 0)).Where(g => g.Key.Handle != 0);
        var found = new ConcurrentQueue<Paragraph>();
        var asked = byWindow.Select(g => Task.Run(() => ReadWindow(g.Key.Handle, g.ToList(), origin, labels, patience, found))).ToArray();
        try { Task.WaitAll(asked, patience); }
        catch (AggregateException e) { ErrorLog.Write("screen text", e); }
        return found.ToList();
    }

    static void ReadWindow(nint window, List<Box> lines, Box origin, Labels labels, TimeSpan patience, ConcurrentQueue<Paragraph> found)
    {
        var asking = System.Diagnostics.Stopwatch.StartNew();
        var left = Accept(lines, Ask(lines, l => labels.At(window, l.Offset(origin.X, origin.Y)) is var (label, area) ? new Answer(label, area) : null), a => a.Text);
        if (left.Count == 0 || TextOf(window, patience) is not { } text) return;
        bool isBrowser = IsBrowser(Native.ClassOf(window));
        Answer?[] paragraphs;
        // Right after it starts sharing, a browser has only some of its text.
        while ((paragraphs = Ask(left, l => ParagraphAt(text, l, origin))).Count(p => p != null) < left.Count / 4 && isBrowser && asking.Elapsed < patience) Thread.Sleep(100);

        var containers = new ConcurrentDictionary<string, Lazy<AutomationElement.AutomationElementInformation[]>>();
        left = Accept(left, paragraphs, a => isBrowser ? InReadingOrder(a, containers) : Tidy(a.Text));
        // A browser can run a headline together with whatever comes after it. Its own element holds just the headline.
        Accept(left, Ask(left, l => ElementAt(text, l, origin)), a => a.Text);

        List<Box> Accept(List<Box> asked, Answer?[] answers, Func<Answer, string?> wordsOf)
        {
            var refused = new ConcurrentQueue<Box>(asked.Where((_, i) => answers[i] == null));
            var groups = Enumerable.Range(0, asked.Count).Where(i => answers[i] != null).GroupBy(i => (answers[i]!.Text, answers[i]!.Area)).ToList();
            Parallel.ForEach(groups, Together, group =>
            {
                var boxes = group.Select(i => asked[i]).ToList();
                var box = boxes.Aggregate((a, b) => a.Union(b));
                var rows = Rows(boxes);
                bool fits = box.H >= group.Key.Area.Height * MostOfIt && !rows.Any(HasWideGap) && !lines.Any(l => !boxes.Contains(l) && Covers(box, l));
                if (fits && wordsOf(answers[group.First()]!) is { } words)
                    found.Enqueue(new Paragraph(new TextBlock(words, box, (int)boxes.Average(b => b.H), rows.Count), boxes));
                else foreach (var line in boxes) refused.Enqueue(line);
            });
            return refused.ToList();
        }
    }

    static Answer?[] Ask(List<Box> lines, Func<Box, Answer?> about)
    {
        var answers = new Answer?[lines.Count];
        Parallel.For(0, lines.Count, Together, i =>
        {
            try { answers[i] = about(lines[i]); }
            catch (Exception e) when (IsRefusal(e)) { }
        });
        return answers;
    }

    static List<List<Box>> Rows(List<Box> boxes)
    {
        var rows = new List<List<Box>>();
        foreach (var box in boxes.OrderBy(b => b.Y + b.H / 2))
            if (rows.Count > 0 && box.Y + box.H / 2 < rows[^1][0].Bottom) rows[^1].Add(box);
            else rows.Add([box]);
        return rows;
    }

    /// <summary>Whether other text lies on top, such as a menu that opened over the paragraph.</summary>
    static bool Covers(Box paragraph, Box line) =>
        line.W > line.H * 3 && paragraph.DistanceTo(line.X + line.W / 2, line.Y + line.H / 2) == 0;

    /// <summary>To a browser, buttons side by side can be one paragraph.</summary>
    static bool HasWideGap(List<Box> row)
    {
        var ordered = row.OrderBy(b => b.X).ToList();
        return ordered.Zip(ordered.Skip(1), (a, b) => b.X - a.Right > a.H).Any(wide => wide);
    }

    /// <summary>Also true for the many apps built on a browser.</summary>
    public static bool IsBrowser(string windowClass) => windowClass.StartsWith("Chrome_WidgetWin");

    static TextPattern? TextOf(nint window, TimeSpan patience)
    {
        bool isBrowser = IsBrowser(Native.ClassOf(window));
        // A browser only starts sharing its text when somebody first asks, and has none ready yet.
        var asking = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            // Chromium shows a page in a child window of its own, which saves searching the whole browser for it.
            var page = isBrowser ? Native.ChildOfClass(window, "Chrome_RenderWidgetHostHWND") : 0;
            var document = AutomationElement.FromHandle(page != 0 ? page : window).FindFirst(TreeScope.Subtree, Document);
            var text = document?.GetCurrentPattern(TextPattern.Pattern) as TextPattern;
            if (!isBrowser || text != null && !string.IsNullOrWhiteSpace(text.DocumentRange.GetText(200)) || asking.Elapsed > patience) return text;
            Thread.Sleep(50);
        }
    }

    /// <summary>The paragraph under a line, unless it lies somewhere else. An app asked about a picture answers with the nearest text.</summary>
    static Answer? ParagraphAt(TextPattern text, Box line, Box origin)
    {
        var range = text.RangeFromPoint(Middle(line.Offset(origin.X, origin.Y)));
        range.ExpandToEnclosingUnit(TextUnit.Paragraph);
        // The line break at the end shows up as a sliver where the next paragraph starts.
        var parts = range.GetBoundingRectangles().Where(p => p.Width > 1).ToArray();
        if (parts.Length == 0) return null;
        var area = parts.Aggregate(Rect.Union);
        var words = range.GetText(LongestParagraph).Replace(Picture, ' ');
        return Holds(area, line.Offset(origin.X, origin.Y)) && words.Length < LongestParagraph && words.Any(char.IsLetterOrDigit) ? new Answer(words, area, range) : null;
    }

    static Answer? ElementAt(TextPattern text, Box line, Box origin)
    {
        var range = text.RangeFromPoint(Middle(line.Offset(origin.X, origin.Y)));
        var element = range.GetEnclosingElement().Current;
        bool isText = element.ControlType == ControlType.Text || element.ControlType == ControlType.Hyperlink;
        return isText && Holds(element.BoundingRectangle, line.Offset(origin.X, origin.Y)) && element.Name.Any(char.IsLetterOrDigit) ? new Answer(Tidy(element.Name), element.BoundingRectangle, range) : null;
    }

    static System.Windows.Point Middle(Box line) => new(line.X + line.W / 2.0, line.Y + line.H / 2.0);

    public static bool Holds(Rect area, Box line)
    {
        area.Inflate(line.H, 4);
        return area.Contains(Middle(line)) && line.X >= area.Left && line.Right <= area.Right;
    }

    /// <summary>
    /// Browsers hand over the numbers and Latin words of a right-to-left paragraph in the order they appear from left to right.
    /// The pieces of the page are in reading order, so the paragraph is put together from those.
    /// </summary>
    /// <returns>Null when the pieces are not exactly the text of the paragraph.</returns>
    static string? InReadingOrder(Answer paragraph, ConcurrentDictionary<string, Lazy<AutomationElement.AutomationElementInformation[]>> containers)
    {
        var text = Tidy(paragraph.Text);
        if (!Bidi.HasRightToLeft(text) || !text.Any(c => char.IsAsciiLetterOrDigit(c) || Digits.IsArabic(c))) return text;
        try
        {
            var reach = paragraph.Area;
            reach.Inflate(3, 3);
            var container = paragraph.Range!.GetEnclosingElement();
            for (int i = 0; i < OuterContainers && container != null; i++, container = TreeWalker.ControlViewWalker.GetParent(container))
            {
                var inside = container;
                var pieces = containers.GetOrAdd(string.Join('.', container.GetRuntimeId()), _ => new(() => PiecesOf(inside))).Value;
                var joined = Tidy(string.Concat(WithoutRepeats(pieces.Where(p => reach.Contains(p.BoundingRectangle))).Select(p => p.Name)));
                if (Characters(joined).SequenceEqual(Characters(text))) return joined;
            }
            return null;
        }
        catch (Exception e) when (IsRefusal(e)) { return null; }
    }

    static AutomationElement.AutomationElementInformation[] PiecesOf(AutomationElement container)
    {
        var request = new CacheRequest { AutomationElementMode = AutomationElementMode.None };
        request.Add(AutomationElement.NameProperty);
        request.Add(AutomationElement.BoundingRectangleProperty);
        request.Add(AutomationElement.ControlTypeProperty);
        using (request.Activate()) return container.FindAll(TreeScope.Subtree, Pieces).Cast<AutomationElement>().Select(p => p.Cached).ToArray();
    }

    /// <summary>Some links also list the words inside them.</summary>
    static IEnumerable<AutomationElement.AutomationElementInformation> WithoutRepeats(IEnumerable<AutomationElement.AutomationElementInformation> pieces)
    {
        AutomationElement.AutomationElementInformation? link = null;
        foreach (var piece in pieces)
        {
            if (link is { } outer && piece.Name.Length > 0 && outer.Name.Contains(piece.Name.Trim()) && outer.BoundingRectangle.Contains(piece.BoundingRectangle)) continue;
            link = piece.ControlType == ControlType.Hyperlink ? piece : null;
            yield return piece;
        }
    }

    static IEnumerable<char> Characters(string text) => text.Where(c => !char.IsWhiteSpace(c)).Order();

    /// <summary>One line without the invisible marks that steer the direction of text.</summary>
    public static string Tidy(string text) =>
        string.Join(' ', string.Concat(text.Where(c => c is not ('\u200E' or '\u200F' or >= '\u202A' and <= '\u202E' or >= '\u2066' and <= '\u2069'))).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    public static bool IsRefusal(Exception e) => e is ElementNotAvailableException or InvalidOperationException or ArgumentException and not ArgumentNullException or System.Runtime.InteropServices.COMException or TimeoutException;
}
