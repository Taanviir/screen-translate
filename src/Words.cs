namespace ScreenTranslate;

/// <summary>Cuts a line into words. On whole lines the Arabic model drops most numbers and Latin words; on single words it reads them.</summary>
static class Words
{
    /// <param name="IsClose">Whether the gap before it is narrower than a space. The digit ٠ leaves such gaps inside a number.</param>
    /// <param name="Start">Where it starts in the line, with half the gap before it.</param>
    public readonly record struct Word(Frame Image, int Start, int End, bool IsClose);

    const double Space = 0.32;
    const double WordGap = 0.23;
    const int InkContrast = 90;

    /// <summary>The words from left to right, or the line itself when its background is too busy to see gaps.</summary>
    public static Word[] Split(Frame line)
    {
        var ink = Ink(line, InkContrast);
        var words = new List<(int Start, int End)>();
        for (int x = 0; x < line.W; x++)
        {
            if (!Enumerable.Range(0, line.H).Any(y => ink[y * line.W + x])) continue;
            if (words.Count > 0 && x - words[^1].End + 1 <= line.H * WordGap) words[^1] = (words[^1].Start, x + 1);
            else words.Add((x, x + 1));
        }
        if (words.Count < 2) return [new Word(line, 0, line.W, false)];

        int margin = line.H / 5;
        return words.Select((word, i) =>
        {
            int left = Math.Min(margin, i == 0 ? word.Start : (word.Start - words[i - 1].End) / 2);
            int right = Math.Min(margin, i == words.Count - 1 ? line.W - word.End : (words[i + 1].Start - word.End) / 2);
            var image = line.Crop(new Box(word.Start - left, 0, word.End - word.Start + left + right, line.H)).Widen(margin - left, margin - right);
            return new Word(image, word.Start - left, word.End + right, i > 0 && word.Start - words[i - 1].End < line.H * Space);
        }).ToArray();
    }

    /// <summary>The separate shapes. Arabic digits never join, so a number has one for each character.</summary>
    /// <param name="share">How much of the strongest contrast in the image counts as ink.</param>
    public static List<Box> Shapes(Frame word, double share = 0.35)
    {
        var ink = Ink(word, null, share);
        var stack = new Stack<int>();
        var shapes = new List<Box>();
        for (int start = 0; start < ink.Length; start++)
        {
            if (!ink[start]) continue;
            var shape = new Box(start % word.W, start / word.W, 1, 1);
            ink[start] = false;
            stack.Push(start);
            while (stack.TryPop(out int i))
                for (int y = Math.Max(0, i / word.W - 1); y <= Math.Min(word.H - 1, i / word.W + 1); y++)
                    for (int x = Math.Max(0, i % word.W - 1); x <= Math.Min(word.W - 1, i % word.W + 1); x++)
                    {
                        if (!ink[y * word.W + x]) continue;
                        ink[y * word.W + x] = false;
                        shape = shape.Union(new Box(x, y, 1, 1));
                        stack.Push(y * word.W + x);
                    }
            shapes.Add(shape);
        }
        return shapes;
    }

    /// <param name="contrast">How far from the background counts as ink, or null for a share of the strongest contrast in the image.</param>
    static bool[] Ink(Frame image, int? contrast, double share = 0)
    {
        var background = Patches.ColoursOf(image, new Box(0, 0, image.W, image.H)).Background;
        var distance = new int[image.W * image.H];
        for (int i = 0; i < distance.Length; i++)
            distance[i] = Math.Abs(image.Pixels[i * 4] - background.B) + Math.Abs(image.Pixels[i * 4 + 1] - background.G) + Math.Abs(image.Pixels[i * 4 + 2] - background.R);
        int enough = contrast ?? (int)(distance.Max() * share);
        return distance.Select(d => d > enough).ToArray();
    }
}
