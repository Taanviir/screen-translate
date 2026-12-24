using System.Windows.Media;

namespace ScreenTranslate;

/// <summary>The part of a patch that stays in place when the translation is wider or narrower than the original.</summary>
public enum Anchor { Left, Centre, Right }

public static class Patches
{
    /// <summary>Arabic letters fill less of their line than Latin ones of the same size.</summary>
    const double ArabicHeight = 0.8;

    /// <summary>Works out how to draw a translation over its original.</summary>
    /// <param name="lines">All text in the picture.</param>
    public static Patch Of(string text, Frame frame, TextBlock block, IEnumerable<Box> lines)
    {
        var (back, fore) = ColoursOf(frame, block.Box);
        var box = InsideEdges(frame, block, back);
        var inner = block with { Box = box, LineHeight = Math.Max(block.LineHeight, box.H / block.Lines) };
        var others = lines.Where(l => block.Box.DistanceTo(l.X + l.W / 2, l.Y + l.H / 2) > 0).ToList();
        var (room, spill, anchor) = RoomFor(frame, inner, others, back);
        return new Patch(text, inner.Box, room, spill, (int)(inner.LineHeight * (block.IsRightToLeft ? ArabicHeight : 1)), block.Lines, back, fore, anchor);
    }

    /// <summary>The reader's box can reach over the border of a button or table cell, which should stay visible, or cut off the tops of the letters.</summary>
    static Box InsideEdges(Frame frame, TextBlock block, Color background)
    {
        var box = block.Box;
        int deep = block.LineHeight / 4;
        int top = Enumerable.Range(0, Math.Min(deep, box.H / 3)).LastOrDefault(i => IsLine(box.X, box.Y + i, 1, 0, box.W), -1) + 1;
        int bottom = Enumerable.Range(0, Math.Min(deep, box.H / 3)).LastOrDefault(i => IsLine(box.X, box.Bottom - 1 - i, 1, 0, box.W), -1) + 1;
        box = box with { Y = box.Y + top, H = box.H - top - bottom };
        int left = Enumerable.Range(0, Math.Min(deep, box.W / 3)).LastOrDefault(i => IsLine(box.X + i, box.Y, 0, 1, box.H), -1) + 1;
        int right = Enumerable.Range(0, Math.Min(deep, box.W / 3)).LastOrDefault(i => IsLine(box.Right - 1 - i, box.Y, 0, 1, box.H), -1) + 1;
        box = box with { X = box.X + left, W = box.W - left - right };
        for (int i = 0; i < deep && top == 0 && box.Y > 0 && HasInk(box.Y - 1); i++) box = box with { Y = box.Y - 1, H = box.H + 1 };
        for (int i = 0; i < deep && bottom == 0 && box.Bottom < frame.H && HasInk(box.Bottom); i++) box = box with { H = box.H + 1 };
        if (block.IsRightToLeft) return box;
        // A last full stop is easily missed.
        int stop = Enumerable.Range(box.Right, Math.Max(0, Math.Min(frame.W, box.Right + block.LineHeight * 2 / 3) - box.Right)).LastOrDefault(IsLowInk, box.Right - 1) + 1;
        if (Enumerable.Range(box.Right, stop - box.Right).All(x => IsLowInk(x) || IsBlank(x))) box = box with { W = stop - box.X };
        return box;

        bool IsBlank(int x) => Enumerable.Range(box.Y, box.H).All(y => IsNear(frame, x, y, background));
        bool IsLowInk(int x) => !IsBlank(x) && Enumerable.Range(box.Y, box.H * 3 / 5).All(y => IsNear(frame, x, y, background));
        bool HasInk(int y) => !IsLine(box.X, y, 1, 0, box.W) && Enumerable.Range(box.X, box.W).Any(x => !IsNear(frame, x, y, background));
        bool IsLine(int x, int y, int dx, int dy, int length) =>
            Enumerable.Range(0, length).Count(i => !IsNear(frame, x + i * dx, y + i * dy, background, EdgeContrast)) > length * 0.9;
    }

    /// <summary>
    /// Free space around the text that no other text claims. On a plain background it ends at the edge of the card or button the text is in.
    /// A label in the middle of a button is centred.
    /// </summary>
    /// <param name="others">Where the other text is.</param>
    /// <returns>Spill is the room with the empty space beside the card added, for text that would be too small inside it.</returns>
    static (Box Room, Box Spill, Anchor Anchor) RoomFor(Frame frame, TextBlock block, List<Box> others, Color background)
    {
        var box = block.Box;
        var side = block.IsRightToLeft ? Anchor.Right : Anchor.Left;
        bool plain = IsPlain(frame, box, background);
        int most = box.W * 3 / 2 + block.LineHeight * 4, above = plain ? block.LineHeight / 2 : 0, below = block.Lines > 1 || plain ? block.LineHeight : 0;
        int left = plain || side == Anchor.Right ? Math.Max(0, box.X - most) : box.X;
        int right = plain || side == Anchor.Left ? Math.Min(frame.W, box.Right + most) : box.Right;
        int top = Math.Max(0, box.Y - above), bottom = Math.Min(frame.H, box.Bottom + below);
        foreach (var other in others.Where(o => o.Y < box.Bottom && box.Y < o.Bottom))
        {
            if (other.X >= box.Right) right = Math.Min(right, other.X - 6);
            if (other.Right <= box.X) left = Math.Max(left, other.Right + 6);
        }
        (left, right) = (Math.Min(left, box.X), Math.Max(right, box.Right));

        int from = plain ? box.X : left, to = plain ? box.Right : right;
        while (from > left && IsPlainColumn(from - 1, background)) from--;
        while (to < right && IsPlainColumn(to, background)) to++;
        foreach (var other in others.Where(o => o.X < to && from < o.Right))
        {
            if (other.Y >= box.Bottom) bottom = Math.Min(bottom, other.Y);
            if (other.Bottom <= box.Y) top = Math.Max(top, other.Bottom);
        }
        if (!plain) return (Between(left, right), Between(left, right), side);

        int spaceLeft = box.X - from, spaceRight = to - box.Right;
        bool button = block.Lines == 1 && (from > left || from == 0) && (to < right || to == frame.W)
            && box.W < block.LineHeight * LongestLabel && spaceLeft > 0 && spaceRight > 0 && Math.Abs(spaceLeft - spaceRight) <= block.LineHeight / 2;
        int roof = box.Y, floor = box.Bottom;
        while (roof > top && IsPlainRow(roof - 1)) roof--;
        while (floor < bottom && IsPlainRow(floor)) floor++;
        (top, bottom) = (roof > top ? Math.Min(box.Y, roof + EdgeMargin) : roof, floor < bottom ? Math.Max(box.Bottom, floor - EdgeMargin) : floor);
        var spill = Between(from > left ? Beyond(from - 1, -1, left) : from, to < right ? Beyond(to, 1, right) : to);
        return (Between(from > left ? from + EdgeMargin : from, to < right ? to - EdgeMargin : to), spill, button ? Anchor.Centre : side);

        Box Between(int fromX, int toX)
        {
            int x = Math.Min(box.X, fromX);
            return new Box(x, top, Math.Max(box.Right, toX) - x, bottom - top);
        }
        bool IsPlainColumn(int x, Color colour) => Enumerable.Range(box.Y, box.H).All(y => IsNear(frame, x, y, colour));
        // Rounded corners make the first and last rows of a card shorter.
        bool IsPlainRow(int y)
        {
            int start = Math.Min(box.X, from + block.LineHeight / 2), end = Math.Max(box.Right, to - block.LineHeight / 2);
            return Enumerable.Range(start, end - start).All(x => IsNear(frame, x, y, background));
        }

        // Steps over the edge of the card, and goes on as long as there is nothing there.
        int Beyond(int edge, int step, int limit)
        {
            int start = edge + step * EdgeWidth, x = start;
            if ((limit - start) * step <= 0) return edge;
            int i = ((box.Y + box.H / 2) * frame.W + start) * 4;
            var outside = Color.FromRgb(frame.Pixels[i + 2], frame.Pixels[i + 1], frame.Pixels[i]);
            while (x != limit && x >= 0 && x < frame.W && IsPlainColumn(x, outside)) x += step;
            return x == start ? edge : x;
        }
    }

    const int EdgeWidth = 5, LongestLabel = 8;
    /// <summary>How far text stays from the edge of its card.</summary>
    public const int EdgeMargin = 4;

    /// <summary>Pictures and video have no even background, so their shapes say nothing about where text may go.</summary>
    static bool IsPlain(Frame frame, Box box, Color background)
    {
        int near = 0;
        for (int y = box.Y; y < box.Bottom; y++)
            for (int x = box.X; x < box.Right; x++)
                if (IsNear(frame, x, y, background)) near++;
        return near > box.W * box.H * 0.45;
    }

    const int Same = 12 * 12, EdgeContrast = 6 * 6;

    static bool IsNear(Frame frame, int x, int y, Color colour, int within = Same)
    {
        int i = (y * frame.W + x) * 4;
        return Distance(colour, Color.FromRgb(frame.Pixels[i + 2], frame.Pixels[i + 1], frame.Pixels[i])) <= within;
    }

    /// <summary>The background is the most common colour in the box; the text is the one furthest from it that is still common.</summary>
    public static (Color Background, Color Foreground) ColoursOf(Frame frame, Box box)
    {
        var tones = new Dictionary<int, Tone>();
        for (int y = box.Y; y < box.Bottom; y++)
            for (int x = box.X; x < box.Right; x++)
            {
                int i = (y * frame.W + x) * 4;
                byte r = frame.Pixels[i + 2], g = frame.Pixels[i + 1], b = frame.Pixels[i];
                int key = r >> 3 << 10 | g >> 3 << 5 | b >> 3;
                var tone = tones.GetValueOrDefault(key);
                tones[key] = new Tone(tone.Count + 1, tone.R + r, tone.G + g, tone.B + b);
            }
        var background = tones.Values.MaxBy(t => t.Count).Average;
        int enough = Math.Max(2, box.W * box.H / 250);
        var foreground = tones.Values.Where(t => t.Count >= enough).Select(t => t.Average).DefaultIfEmpty(background).MaxBy(c => Distance(c, background));
        if (Distance(foreground, background) < MinimumContrast)
            foreground = background.R * 299 + background.G * 587 + background.B * 114 > 140_000 ? Colors.Black : Colors.White;
        return (background, foreground);
    }

    /// <summary>Whether two texts were probably written in one colour.</summary>
    public static bool AreAlike(Color a, Color b) => Distance(a, b) < 60 * 60;

    const int MinimumContrast = 140 * 140;

    readonly record struct Tone(int Count, long R, long G, long B)
    {
        public Color Average => Color.FromRgb((byte)(R / Count), (byte)(G / Count), (byte)(B / Count));
    }

    static int Distance(Color a, Color b) =>
        (a.R - b.R) * (a.R - b.R) + (a.G - b.G) * (a.G - b.G) + (a.B - b.B) * (a.B - b.B);
}
