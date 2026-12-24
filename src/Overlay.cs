using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace ScreenTranslate;

/// <summary>A translated patch in capture coordinates, coloured like the text it covers.</summary>
/// <param name="Room">Where the translation can go inside the card it is on.</param>
/// <param name="Spill">Where it can go when that is too small.</param>
public sealed record Patch(string Text, Box Box, Box Room, Box Spill, int LineHeight, int Lines, Color Background, Color Foreground, Anchor Anchor);

/// <param name="Busy">Whether to show that work is going on.</param>
public sealed record Note(string Text, bool Busy);

/// <summary>Draws patches over the screen. It works in physical pixels and undoes the DPI scale itself.</summary>
public sealed class PatchView : FrameworkElement
{
    static readonly Typeface Font = new("Segoe UI, Yu Gothic UI, Microsoft YaHei UI, Malgun Gothic, Nirmala UI, Leelawadee UI");
    static readonly Color Accent = Color.FromRgb(0x3B, 0x82, 0xF6);
    static readonly RotateTransform Spin = Spinning();

    IReadOnlyCollection<Patch> _patches = [];
    IReadOnlyCollection<Box> _waiting = [];
    Brush? _pulse;
    Note? _note;
    bool _rightToLeft;

    /// <summary>The part of the view that is translated. Patches are placed relative to it.</summary>
    public Box Area { get; set; }

    /// <param name="waiting">Where text has been found that is not translated yet.</param>
    public void Show(IReadOnlyCollection<Patch> patches, IReadOnlyCollection<Box> waiting, Note? note, bool rightToLeft)
    {
        _pulse = waiting.Count == 0 ? null : _pulse ?? Pulsing();
        (_patches, _waiting, _note, _rightToLeft) = (patches, waiting, note, rightToLeft);
        InvalidateVisual();
    }

    static RotateTransform Spinning()
    {
        var spin = new RotateTransform();
        if (SystemParameters.ClientAreaAnimation) spin.BeginAnimation(RotateTransform.AngleProperty, new DoubleAnimation(0, 360, TimeSpan.FromSeconds(0.8)) { RepeatBehavior = RepeatBehavior.Forever });
        return spin;
    }

    /// <summary>Starts invisible, so text that is translated at once does not flash.</summary>
    static Brush Pulsing()
    {
        const double Strong = 0.35, Steady = 0.2;
        var brush = new SolidColorBrush(Accent) { Opacity = Steady };
        if (SystemParameters.ClientAreaAnimation)
            brush.BeginAnimation(Brush.OpacityProperty, new DoubleAnimation(0, Strong, TimeSpan.FromSeconds(0.45)) { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever });
        return brush;
    }

    protected override void OnRender(DrawingContext dc)
    {
        var dpi = VisualTreeHelper.GetDpi(this);
        dc.PushTransform(new ScaleTransform(1 / dpi.DpiScaleX, 1 / dpi.DpiScaleY));
        dc.PushTransform(new TranslateTransform(Area.X, Area.Y));
        foreach (var box in _waiting) dc.DrawRoundedRectangle(_pulse, null, new Rect(box.X, box.Y, box.W, box.H), 3, 3);
        foreach (var (patch, area, text, at) in PatchLayout.Arrange(_patches, dpi.DpiScaleY, _rightToLeft, Format))
        {
            dc.DrawRoundedRectangle(new SolidColorBrush(patch.Background), null, area, 3, 3);
            dc.DrawText(text, at);
        }
        dc.Pop();
        if (_note != null) DrawNote(dc, _note, ActualWidth * dpi.DpiScaleX, ActualHeight * dpi.DpiScaleY, dpi.DpiScaleY);
        dc.Pop();
    }

    /// <summary>The place for something under the area, or above it, or inside when there is no room beside it.</summary>
    public static (double X, double Y) Beside(Box area, double w, double h, double width, double height, double gap) =>
        (Math.Clamp(area.X + (area.W - w) / 2, 0, Math.Max(0, width - w)),
            area.Bottom + gap + h <= height ? area.Bottom + gap : area.Y - gap - h >= 0 ? area.Y - gap - h : area.Bottom - gap - h);

    /// <summary>The size follows the scale of the screen.</summary>
    void DrawNote(DrawingContext dc, Note note, double width, double height, double scale)
    {
        double gap = 10 * scale, pad = 12 * scale, ring = note.Busy ? 12 * scale : 0, lead = note.Busy ? ring + 8 * scale : 0;
        var text = Format(note.Text, 14 * scale, Brushes.White);
        text.FlowDirection = FlowDirection.LeftToRight;
        text.MaxTextWidth = Math.Max(60, Math.Min(width, 520 * scale) - 2 * (gap + pad) - lead);
        double w = text.Width + lead + 2 * pad, h = text.Height + 12 * scale;
        var (x, y) = Beside(Area, w, h, width, height, gap);
        dc.DrawRoundedRectangle(new SolidColorBrush(Color.FromArgb(0xF2, 0x1F, 0x1F, 0x23)), null, new Rect(x, y, w, h), h / 2, h / 2);
        if (note.Busy) DrawSpinner(dc, new Point(x + pad + ring / 2, y + h / 2), ring / 2, 2 * scale);
        dc.DrawText(text, new Point(x + pad + lead, y + (h - text.Height) / 2));
    }

    static void DrawSpinner(DrawingContext dc, Point centre, double radius, double thickness)
    {
        var arc = new StreamGeometry();
        using (var g = arc.Open())
        {
            g.BeginFigure(new Point(radius, 0), false, false);
            g.ArcTo(new Point(0, -radius), new Size(radius, radius), 0, true, SweepDirection.Clockwise, true, false);
        }
        dc.PushTransform(new TranslateTransform(centre.X, centre.Y));
        dc.PushTransform(Spin);
        dc.DrawGeometry(null, new Pen(Brushes.White, thickness) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round }, arc);
        dc.Pop();
        dc.Pop();
    }

    FormattedText Format(string text, double size, Brush brush) =>
        new(text, CultureInfo.CurrentUICulture, _rightToLeft ? FlowDirection.RightToLeft : FlowDirection.LeftToRight, Font, size, brush, 1);
}
