using System.Windows.Media;

namespace ScreenTranslate;

public static class Patches
{
    /// <summary>
    /// Free space around the text that no other text claims. On a plain background it ends at the edge of the card or button
    /// the text is in. A label in the middle of a button gets the space on both sides.
    /// </summary>
    public static (Box Room, bool Centred) RoomFor(Frame frame, TextBlock block, IEnumerable<TextBlock> all, Color background)
    {
        var box = block.Box;
        bool plain = IsPlain(frame, box, background);
        int right = Math.Min(frame.W, box.X + box.W * 5 / 2 + block.LineHeight * 4);
        int bottom = Math.Min(frame.H, box.Bottom + (block.Lines > 1 || plain ? block.LineHeight : 0));
        foreach (var other in all.Select(b => b.Box).Where(b => b != box))
        {
            if (other.X >= box.Right && other.Y < box.Bottom && box.Y < other.Bottom) right = Math.Min(right, other.X - 6);
            if (other.Y >= box.Bottom && other.X < right && box.X < other.Right) bottom = Math.Min(bottom, other.Y);
        }
        if (!plain) return (Between(box.X, right, bottom), false);

        int edge = box.Right, left = box.X;
        while (edge < right && IsPlainColumn(edge)) edge++;
        while (left > 0 && box.X - left < box.W + block.LineHeight * 4 && IsPlainColumn(left - 1)) left--;
        int spaceRight = edge - box.Right, spaceLeft = box.X - left;
        bool button = block.Lines == 1 && edge < right && spaceLeft < box.W + block.LineHeight * 4
            && spaceLeft > block.LineHeight / 3 && Math.Abs(spaceLeft - spaceRight) <= block.LineHeight / 3;
        if (edge < right) edge -= EdgeMargin;
        int x = button ? left + EdgeMargin : box.X;
        int floor = box.Bottom;
        while (floor < bottom && IsPlainRow(floor)) floor++;
        if (floor < bottom) floor -= EdgeMargin;
        return (Between(x, edge, floor), button);

        Box Between(int x, int toRight, int toBottom) => new(x, box.Y, Math.Max(box.Right, toRight) - x, Math.Max(box.H, toBottom - box.Y));
        bool IsPlainColumn(int x) => Enumerable.Range(box.Y, box.H).All(y => IsNear(frame, x, y, background));
        bool IsPlainRow(int y) => Enumerable.Range(box.X, Math.Max(box.W, edge - box.X)).All(x => IsNear(frame, x, y, background));
    }

    const int EdgeMargin = 4;

    /// <summary>Pictures and video have no even background, so their shapes say nothing about where text may go.</summary>
    static bool IsPlain(Frame frame, Box box, Color background)
    {
        int near = 0;
        for (int y = box.Y; y < box.Bottom; y++)
            for (int x = box.X; x < box.Right; x++)
                if (IsNear(frame, x, y, background)) near++;
        return near > box.W * box.H * 0.45;
    }

    static bool IsNear(Frame frame, int x, int y, Color colour)
    {
        const int Same = 12 * 12;
        int i = (y * frame.W + x) * 4;
        return Distance(colour, Color.FromRgb(frame.Pixels[i + 2], frame.Pixels[i + 1], frame.Pixels[i])) <= Same;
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

    /// <summary>The pixels in the text's own colour, or null when too few stand out to recognise the text by.</summary>
    public static bool[]? InkOf(Frame frame, Box box, Color ink)
    {
        var mask = new bool[box.W * box.H];
        int count = 0;
        for (int y = 0; y < box.H; y++)
            for (int x = 0; x < box.W; x++)
            {
                int i = ((box.Y + y) * frame.W + box.X + x) * 4;
                if (Distance(ink, Color.FromRgb(frame.Pixels[i + 2], frame.Pixels[i + 1], frame.Pixels[i])) > SameInk) continue;
                mask[y * box.W + x] = true;
                count++;
            }
        return count < mask.Length / 50 || count > mask.Length / 2 ? null : mask;
    }

    /// <summary>True when the text is still there, whatever happened to the picture behind it.</summary>
    public static bool IsInkThere(Frame frame, Box box, Color ink, bool[] before)
    {
        if (InkOf(frame, box, ink) is not { } now) return false;
        int was = 0, still = 0, total = 0;
        for (int i = 0; i < now.Length; i++)
        {
            if (before[i]) was++;
            if (now[i]) total++;
            if (before[i] && now[i]) still++;
        }
        return still >= was * 0.75 && total <= was * 2;
    }

    const int SameInk = 70 * 70;
    const int MinimumContrast = 140 * 140;

    readonly record struct Tone(int Count, long R, long G, long B)
    {
        public Color Average => Color.FromRgb((byte)(R / Count), (byte)(G / Count), (byte)(B / Count));
    }

    static int Distance(Color a, Color b) =>
        (a.R - b.R) * (a.R - b.R) + (a.G - b.G) * (a.G - b.G) + (a.B - b.B) * (a.B - b.B);
}
