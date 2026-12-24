namespace ScreenTranslate;

public readonly record struct Box(int X, int Y, int W, int H)
{
    public int Right => X + W;
    public int Bottom => Y + H;
    public bool Intersects(Box o) => X < o.Right && o.X < Right && Y < o.Bottom && o.Y < Bottom;
    public double DistanceTo(int x, int y) => double.Hypot(Math.Max(0, Math.Max(X - x, x - Right)), Math.Max(0, Math.Max(Y - y, y - Bottom)));
    public Box Offset(int dx, int dy) => new(X + dx, Y + dy, W, H);

    /// <summary>The part they share. Only for boxes that intersect.</summary>
    public Box Intersect(Box o)
    {
        int x = Math.Max(X, o.X), y = Math.Max(Y, o.Y);
        return new Box(x, y, Math.Min(Right, o.Right) - x, Math.Min(Bottom, o.Bottom) - y);
    }

    public Box Union(Box o)
    {
        int x = Math.Min(X, o.X), y = Math.Min(Y, o.Y);
        return new Box(x, y, Math.Max(Right, o.Right) - x, Math.Max(Bottom, o.Bottom) - y);
    }

    /// <summary>Joins boxes closer than <paramref name="gap"/>, so changes far apart stay separate.</summary>
    public static List<Box> Merge(IEnumerable<Box> boxes, int gap)
    {
        var merged = new List<Box>();
        foreach (var box in boxes)
        {
            var joined = box;
            int near;
            while ((near = merged.FindIndex(m => m.Intersects(new Box(joined.X - gap, joined.Y - gap, joined.W + 2 * gap, joined.H + 2 * gap)))) >= 0)
            {
                joined = joined.Union(merged[near]);
                merged.RemoveAt(near);
            }
            merged.Add(joined);
        }
        return merged;
    }

    public Box Grow(int by, int width, int height)
    {
        int x = Math.Max(0, X - by), y = Math.Max(0, Y - by);
        return new Box(x, y, Math.Min(width, Right + by) - x, Math.Min(height, Bottom + by) - y);
    }
}

/// <summary>A BGRA image, four bytes per pixel, no row padding.</summary>
public sealed record Frame(byte[] Pixels, int W, int H)
{
    const int Tile = 32;

    public Frame Crop(Box b)
    {
        var result = new byte[b.W * b.H * 4];
        for (int y = 0; y < b.H; y++)
            Pixels.AsSpan(((b.Y + y) * W + b.X) * 4, b.W * 4).CopyTo(result.AsSpan(y * b.W * 4));
        return new Frame(result, b.W, b.H);
    }

    /// <summary>Puts an image of the same height to the right of this one.</summary>
    public Frame Beside(Frame right)
    {
        var result = new byte[(W + right.W) * H * 4];
        for (int y = 0; y < H; y++)
        {
            var row = result.AsSpan(y * (W + right.W) * 4);
            Pixels.AsSpan(y * W * 4, W * 4).CopyTo(row);
            right.Pixels.AsSpan(y * right.W * 4, right.W * 4).CopyTo(row[(W * 4)..]);
        }
        return new Frame(result, W + right.W, H);
    }

    /// <summary>Repeats the first and last column outwards.</summary>
    public Frame Widen(int left, int right)
    {
        var result = new Frame(new byte[(W + left + right) * H * 4], W + left + right, H);
        for (int y = 0; y < H; y++)
            for (int x = 0; x < result.W; x++)
                Pixels.AsSpan((y * W + Math.Clamp(x - left, 0, W - 1)) * 4, 4).CopyTo(result.Pixels.AsSpan((y * result.W + x) * 4));
        return result;
    }

    /// <summary>Cuts plain margins, so the same text gives the same image wherever it was found.</summary>
    public Frame TrimMargins()
    {
        var pixels = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, int>(Pixels.AsSpan());
        int background = pixels[0], x0 = W, y0 = H, x1 = -1, y1 = -1;
        for (int y = 0; y < H; y++)
        {
            var row = pixels.Slice(y * W, W);
            int first = row.IndexOfAnyExcept(background);
            if (first < 0) continue;
            x0 = Math.Min(x0, first);
            x1 = Math.Max(x1, row.LastIndexOfAnyExcept(background));
            y0 = Math.Min(y0, y);
            y1 = y;
        }
        return x1 < 0 ? this : Crop(new Box(x0, y0, x1 - x0 + 1, y1 - y0 + 1));
    }

    public byte[] WithSize() => [.. BitConverter.GetBytes(W), .. BitConverter.GetBytes(H), .. Pixels];

    public Frame Rotate90CounterClockwise()
    {
        var result = new byte[Pixels.Length];
        for (int y = 0; y < H; y++)
            for (int x = 0; x < W; x++)
                Pixels.AsSpan((y * W + x) * 4, 4).CopyTo(result.AsSpan(((W - 1 - x) * H + y) * 4));
        return new Frame(result, H, W);
    }

    public Frame Halve()
    {
        int w = W / 2, h = H / 2;
        var result = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
                for (int c = 0; c < 4; c++)
                {
                    int i = (y * 2 * W + x * 2) * 4 + c;
                    result[(y * w + x) * 4 + c] = (byte)((Pixels[i] + Pixels[i + 4] + Pixels[i + W * 4] + Pixels[i + W * 4 + 4] + 2) / 4);
                }
        return new Frame(result, w, h);
    }

    public bool Differs(Frame previous, Box box)
    {
        for (int y = box.Y; y < box.Bottom; y++)
        {
            int start = (y * W + box.X) * 4;
            if (!Pixels.AsSpan(start, box.W * 4).SequenceEqual(previous.Pixels.AsSpan(start, box.W * 4))) return true;
        }
        return false;
    }

    /// <summary>Tiles that differ from <paramref name="previous"/>, ignoring changes as thin as a blinking caret.</summary>
    public List<Box> ChangedTiles(Frame previous)
    {
        var changed = new List<Box>();
        for (int ty = 0; ty < H; ty += Tile)
            for (int tx = 0; tx < W; tx += Tile)
            {
                int tw = Math.Min(Tile, W - tx), th = Math.Min(Tile, H - ty), first = int.MaxValue, last = -1;
                for (int y = ty; y < ty + th; y++)
                {
                    int start = (y * W + tx) * 4;
                    var a = Pixels.AsSpan(start, tw * 4);
                    var b = previous.Pixels.AsSpan(start, tw * 4);
                    int same = a.CommonPrefixLength(b);
                    if (same == a.Length) continue;
                    int end = a.Length - 1;
                    while (a[end] == b[end]) end--;
                    first = Math.Min(first, same / 4);
                    last = Math.Max(last, end / 4);
                }
                if (last - first >= 3) changed.Add(new Box(tx, ty, tw, th));
            }
        return changed;
    }
}
