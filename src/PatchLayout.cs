using System.Windows;
using System.Windows.Media;

namespace ScreenTranslate;

/// <summary>Chooses the size and place of each translation. Texts that belong together, such as the items of a list, get the same size and edge.</summary>
public static class PatchLayout
{
    public readonly record struct Placed(Patch Patch, Rect Area, FormattedText Text, Point At);
    public delegate FormattedText Formatter(string text, double size, Brush brush);

    /// <summary>The smallest readable size, before the scale of the screen.</summary>
    const double Smallest = 11;

    /// <summary>How far text shrinks to stay at its edge. After that it may use the space on its other side too.</summary>
    const double Comfortable = 0.8;

    /// <summary>How far below the smallest size a word goes that would be cut off otherwise.</summary>
    const double LastResort = 0.8;

    /// <summary>Lines whose heights differ less than this were written in one size.</summary>
    const double SameHeight = 1.12;

    /// <summary>The same for texts that also share their edge and colour, which makes one size more likely.</summary>
    const double SiblingHeight = 1.25;
    const double SizeOfLine = 0.68, LineSpacing = 1.25, Step = 0.94;
    const int Pad = 2, Gap = 6, MostMoved = 2;

    sealed class Entry(Patch patch)
    {
        public readonly Patch Patch = patch;
        public Box Room = patch.Room, Spill = patch.Spill;
        /// <summary>The size is 0 while it is not known.</summary>
        public double Full, Size, Edge = EdgeOf(patch), Middle = MiddleOf(patch);
    }

    public static List<Placed> Arrange(IReadOnlyCollection<Patch> patches, double scale, bool rightToLeft, Formatter format)
    {
        var entries = patches.Select(p => new Entry(p)).ToList();
        SetFullSizes(entries, scale);
        foreach (var entry in entries) entry.Size = Fit(entry, scale, format, null);
        var fitting = entries.Where(e => e.Size > 0).ToList();
        foreach (var group in Groups(entries, AreInOneRow)) Share(group, e => e.Middle, (e, middle) => e.Middle = Math.Clamp(middle, e.Middle - MostMoved * scale, e.Middle + MostMoved * scale));
        foreach (var group in Groups(entries, AreInOneColumn)) Share(group, e => e.Edge, (e, edge) => e.Edge = edge);
        foreach (var group in Groups(fitting, (a, b) => AreInOneColumn(a, b) || AreNeighbours(a, b)))
        {
            double size = group.Min(e => e.Size);
            foreach (var entry in group) entry.Size = size;
        }
        // These also need the space on their other side, as far as the texts there leave it free.
        foreach (var entry in entries.Except(fitting).ToList())
        {
            var taken = entries.Where(e => e != entry && e.Size > 0).Select(e => Place(e, scale, rightToLeft, format).Area).ToList();
            entry.Room = Free(entry.Patch.Room, entry.Patch.Box, taken);
            entry.Spill = Free(entry.Patch.Spill, entry.Patch.Box, taken);
            entry.Size = Fit(entry, scale, format, taken);
        }
        return entries.Select(e => Place(e, scale, rightToLeft, format)).ToList();
    }

    /// <summary>The reader's boxes are off by a few pixels, so texts that line up get the median place.</summary>
    static void Share(List<Entry> group, Func<Entry, double> of, Action<Entry, double> set)
    {
        double median = group.Select(of).Order().ElementAt(group.Count / 2);
        foreach (var entry in group) set(entry, median);
    }

    static Box Free(Box room, Box own, List<Rect> taken)
    {
        int left = room.X, right = room.Right;
        foreach (var area in taken.Where(a => a.Top < own.Bottom && own.Y < a.Bottom))
        {
            if (area.Right <= own.X + own.W / 2.0) left = Math.Max(left, (int)Math.Ceiling(area.Right) + Gap);
            if (area.Left >= own.X + own.W / 2.0) right = Math.Min(right, (int)area.Left - Gap);
        }
        return room with { X = left, W = Math.Max(1, right - left) };
    }

    /// <summary>The reader's boxes differ by a few pixels for text of one size, so similar heights share their median.</summary>
    static void SetFullSizes(List<Entry> entries, double scale)
    {
        var sorted = entries.OrderBy(e => e.Patch.LineHeight).ToList();
        for (int start = 0, end; start < sorted.Count; start = end)
        {
            end = start;
            while (end < sorted.Count && sorted[end].Patch.LineHeight <= sorted[start].Patch.LineHeight * SameHeight) end++;
            double full = Math.Max(Smallest * scale, sorted[(start + end) / 2].Patch.LineHeight * SizeOfLine);
            foreach (var entry in sorted[start..end]) entry.Full = full;
        }
    }

    static double EdgeOf(Patch p) => p.Anchor switch { Anchor.Left => p.Box.X, Anchor.Right => p.Box.Right, _ => p.Box.X + p.Box.W / 2.0 };

    static List<List<Entry>> Groups(List<Entry> entries, Func<Entry, Entry, bool> belong)
    {
        var groups = new List<List<Entry>>();
        foreach (var entry in entries)
        {
            var near = groups.Where(g => g.Any(o => belong(o, entry))).ToList();
            groups.RemoveAll(near.Contains);
            groups.Add([.. near.SelectMany(g => g), entry]);
        }
        return groups;
    }

    static bool AreInOneRow(Entry a, Entry b) => AreAlike(a, b) && a.Patch.Lines == 1 && b.Patch.Lines == 1 && Math.Abs(MiddleOf(a.Patch) - MiddleOf(b.Patch)) < Lower(a, b) / 5.0;

    static bool AreInOneColumn(Entry a, Entry b) =>
        AreAlike(a, b) && a.Patch.Anchor == b.Patch.Anchor && Math.Abs(EdgeOf(a.Patch) - EdgeOf(b.Patch)) < Lower(a, b) / 3.0;

    /// <summary>Labels side by side, such as the items of a menu bar.</summary>
    static bool AreNeighbours(Entry a, Entry b) => AreInOneRow(a, b)
        && Math.Max(a.Patch.Box.X, b.Patch.Box.X) - Math.Min(a.Patch.Box.Right, b.Patch.Box.Right) < Lower(a, b) * 2;

    static bool AreAlike(Entry a, Entry b) =>
        Math.Max(a.Full, b.Full) < Math.Min(a.Full, b.Full) * SiblingHeight && Patches.AreAlike(a.Patch.Foreground, b.Patch.Foreground);

    static int Lower(Entry a, Entry b) => Math.Min(a.Patch.LineHeight, b.Patch.LineHeight);

    static double MiddleOf(Patch p) => p.Box.Y + p.Box.H / 2.0;

    /// <returns>The size, or 0 when the text does not fit beside its edge and where the others go is not known yet.</returns>
    static double Fit(Entry entry, double scale, Formatter format, List<Rect>? taken)
    {
        var (p, full) = (entry.Patch, entry.Full);
        double least = Math.Min(full, Smallest * scale), comfortable = Math.Max(least, full * Comfortable);
        if (taken == null) return (p.Lines > 1 ? Largest(Column(p, p.Room), full, comfortable) : null) ?? Largest(Ahead(p, p.Room), full, comfortable) ?? 0;
        return Largest(entry.Room, comfortable, least) ?? Largest(entry.Spill, comfortable, least) ?? Largest(entry.Room, least, least * LastResort) ?? least * LastResort;

        double? Largest(Box room, double from, double to)
        {
            for (double size = from; ; size = Math.Max(to, size * Step))
            {
                if (Fits(Shape(p, size, room, format), room, size)) return size;
                if (size <= to) return null;
            }
        }
    }

    /// <summary>The part of the room that leaves the text at its own edge.</summary>
    static Box Ahead(Patch p, Box room) => p.Anchor switch
    {
        Anchor.Left => room with { X = p.Box.X, W = room.Right - p.Box.X },
        Anchor.Right => room with { W = p.Box.Right - room.X },
        _ => room,
    };

    /// <summary>The room as wide as the original. A paragraph keeps its width if it can.</summary>
    static Box Column(Patch p, Box room) => room with { X = p.Box.X, W = p.Box.W };

    static FormattedText Shape(Patch p, double size, Box room, Formatter format)
    {
        var text = format(p.Text, size, new SolidColorBrush(p.Foreground));
        text.LineHeight = size * LineSpacing;
        text.MaxTextWidth = Math.Max(20, room.W - 2 * Pad);
        return text;
    }

    static bool Fits(FormattedText text, Box room, double size) => text.MinWidth <= text.MaxTextWidth && text.Height <= Math.Max(room.H, size * 1.5);

    static Placed Place(Entry entry, double scale, bool rightToLeft, Formatter format)
    {
        var p = entry.Patch;
        bool spills = !Fits(Shape(p, entry.Size, entry.Room, format), entry.Room, entry.Size);
        var room = spills ? entry.Spill : entry.Room;
        Box[] choices = p.Lines > 1 ? [Column(p, room), Ahead(p, room)] : [Ahead(p, room)];
        var text = choices.Where(c => Fits(Shape(p, entry.Size, c, format), c, entry.Size)).Append(room).Select(c => Shape(p, entry.Size, c, format)).First();
        double textWidth = Math.Ceiling(text.Width) + 1;
        text.MaxTextWidth = textWidth;
        if (p.Anchor == Anchor.Centre && text.Height < entry.Size * 2) text.TextAlignment = TextAlignment.Center;

        double x = p.Anchor switch { Anchor.Left => entry.Edge + Pad, Anchor.Right => entry.Edge - Pad - textWidth, _ => entry.Edge - textWidth / 2 };
        x = Math.Max(room.X + Pad, Math.Min(x, room.Right - Pad - textWidth));
        double y = entry.Middle - text.Height / 2;
        if (text.Height > p.Box.H) y = Math.Max(room.Y, Math.Min(y, room.Bottom - text.Height));
        var area = new Rect(x - Pad, y, textWidth + 2 * Pad, text.Height);
        area.Union(new Rect(p.Box.X, p.Box.Y, p.Box.W, p.Box.H));
        // Over the edge, it is drawn as high as the card, so that the card looks wider.
        if (spills && room != entry.Room) area.Union(new Rect(x - 2 * Patches.EdgeMargin, room.Y - Patches.EdgeMargin, textWidth + 4 * Patches.EdgeMargin, room.H + 2 * Patches.EdgeMargin));
        return new Placed(p, area, text, new Point(x, y));
    }
}
