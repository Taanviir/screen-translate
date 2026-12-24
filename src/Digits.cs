using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace ScreenTranslate;

/// <summary>
/// Reads Arabic numbers by comparing each digit with the same digit drawn in the usual Windows fonts.
/// The recognizer often takes ٦ for ٧ and ٠ for a full stop, but these digits never join, so their shapes are easy to tell apart.
/// </summary>
static class Digits
{
    const int Size = 16;
    const double Alike = 0.6, ClearlyBest = 0.03;
    static readonly string[] Fonts = ["Segoe UI", "Tahoma", "Arial", "Times New Roman"];

    /// <summary>How dark ink has to be. Thin strokes need the first, digits that almost touch need the second.</summary>
    static readonly double[] InkShares = [0.2, 0.35];

    /// <summary>Text on screen is small, and its digits look different from large ones.</summary>
    static readonly int[] Heights = [12, 15, 19, 26, 40];

    /// <summary>Every digit but the zero, which is a dot.</summary>
    const string Drawn = "١٢٣٤٥٦٧٨٩";

    static readonly Lazy<(char Digit, float[] Shape)[]> Examples = new(() => Draw().ToArray());

    public static bool IsArabic(char c) => c is >= '\u0660' and <= '\u0669' or >= '\u06F0' and <= '\u06F9';

    /// <summary>Persian writes these its own way.</summary>
    public static bool IsPersianOnly(char c) => c is '۴' or '۵' or '۶';

    /// <summary>The separate shapes in the image. Thin strokes can break up in small text, but the parts of one digit stay above each other.</summary>
    static List<Box> Shapes(Frame image, double inkShare)
    {
        var shapes = new List<Box>();
        foreach (var part in Words.Shapes(image, inkShare).OrderBy(s => s.X))
            if (shapes.Count > 0 && Math.Min(shapes[^1].Right, part.Right) - part.X >= Math.Min(shapes[^1].W, part.W) * 0.5) shapes[^1] = shapes[^1].Union(part);
            else shapes.Add(part);
        return shapes;
    }

    /// <returns>The digits from left to right with their shapes, or null when any shape could be something else.</returns>
    public static (string Text, List<Box> Shapes)? Read(Frame image)
    {
        foreach (var share in InkShares)
        {
            var shapes = Shapes(image, share);
            if (Read(image, shapes) is { } text) return (text, shapes);
        }
        return null;
    }

    static string? Read(Frame image, List<Box> shapes)
    {
        if (shapes.Count == 0) return null;
        var tallest = shapes.MaxBy(s => s.H);
        var ink = Darkness(image);
        var digits = shapes.Select(s => s.H < tallest.H * 0.5 ? Dot(s, tallest) : Closest(Normalise(ink, image.W, s))).ToArray();
        return digits.Contains(null) || digits.All(d => d == '٠') ? null : string.Concat(digits);
    }

    /// <summary>A zero floats at half height. A full stop or comma sits on the line.</summary>
    static char? Dot(Box dot, Box digit)
    {
        double middle = (dot.Y + dot.H / 2.0 - digit.Y) / digit.H;
        return middle is > 0.25 and < 0.75 && dot.W < digit.H * 0.6 ? '٠' : null;
    }

    static char? Closest(float[] shape)
    {
        var ranked = Examples.Value.GroupBy(e => e.Digit).Select(g => (Digit: g.Key, Score: g.Max(e => Likeness(e.Shape, shape)))).OrderByDescending(r => r.Score).ToArray();
        return ranked[0].Score >= Alike && ranked[0].Score - ranked[1].Score >= ClearlyBest ? ranked[0].Digit : null;
    }

    static double Likeness(float[] a, float[] b)
    {
        double both = 0, inA = 0, inB = 0, meanA = a.Average(), meanB = b.Average();
        for (int i = 0; i < a.Length; i++)
        {
            both += (a[i] - meanA) * (b[i] - meanB);
            inA += (a[i] - meanA) * (a[i] - meanA);
            inB += (b[i] - meanB) * (b[i] - meanB);
        }
        return both / Math.Sqrt(inA * inB);
    }

    static float[] Darkness(Frame image)
    {
        var background = Patches.ColoursOf(image, new Box(0, 0, image.W, image.H)).Background;
        var ink = new float[image.W * image.H];
        for (int i = 0; i < ink.Length; i++)
            ink[i] = Math.Abs(image.Pixels[i * 4] - background.B) + Math.Abs(image.Pixels[i * 4 + 1] - background.G) + Math.Abs(image.Pixels[i * 4 + 2] - background.R);
        return ink;
    }

    /// <summary>Scales the shape to one height and centres it, so a thin digit stays thin.</summary>
    static float[] Normalise(float[] ink, int width, Box shape)
    {
        var result = new float[Size * Size];
        const int Steps = 4;
        double scale = shape.H / (double)Size, left = shape.X + shape.W / 2.0 - Size / 2.0 * scale;
        for (int y = 0; y < Size * Steps; y++)
            for (int x = 0; x < Size * Steps; x++)
            {
                int px = (int)Math.Floor(left + (x + 0.5) / Steps * scale), py = shape.Y + (int)((y + 0.5) / Steps * scale);
                if (px >= shape.X && px < shape.Right && py < shape.Bottom) result[y / Steps * Size + x / Steps] += ink[py * width + px];
            }
        return result;
    }

    static IEnumerable<(char, float[])> Draw()
    {
        const int Canvas = 96;
        foreach (var (name, height) in Fonts.SelectMany(f => Heights.Select(h => (f, h))))
        {
            using var font = new Font(name, height, GraphicsUnit.Pixel);
            if (font.Name != name) continue;
            foreach (char digit in Drawn)
            {
                using var picture = new Bitmap(Canvas, Canvas, PixelFormat.Format32bppArgb);
                using (var graphics = Graphics.FromImage(picture))
                {
                    graphics.Clear(Color.White);
                    graphics.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
                    graphics.DrawString(digit.ToString(), font, Brushes.Black, 16, 8);
                }
                var frame = new Frame(new byte[Canvas * Canvas * 4], Canvas, Canvas);
                var data = picture.LockBits(new Rectangle(0, 0, Canvas, Canvas), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
                Marshal.Copy(data.Scan0, frame.Pixels, 0, frame.Pixels.Length);
                picture.UnlockBits(data);
                var shapes = Shapes(frame, InkShares[0]);
                if (shapes.Count == 1) yield return (digit, Normalise(Darkness(frame), Canvas, shapes[0]));
            }
        }
    }
}
