using System.Globalization;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace ScreenTranslate;

/// <summary>A translated patch in capture coordinates, coloured like the text it covers.</summary>
public sealed record Patch(string Text, Box Box, Box Room, int LineHeight, int Lines, Color Background, Color Foreground, Anchor Anchor);

/// <param name="Busy">Whether to show that work is going on.</param>
public sealed record Note(string Text, bool Busy);

/// <summary>Draws patches over the screen. It works in physical pixels and undoes the DPI scale itself.</summary>
public sealed class PatchView : FrameworkElement
{
    static readonly Typeface Font = new("Segoe UI, Yu Gothic UI, Microsoft YaHei UI, Malgun Gothic, Nirmala UI, Leelawadee UI");
    const double MinimumSize = 9;
    static readonly Color Accent = Color.FromRgb(0x3B, 0x82, 0xF6);
    static readonly RotateTransform Spin = Spinning();

    IReadOnlyCollection<Patch> _patches = [];
    IReadOnlyCollection<Box> _waiting = [];
    Brush? _pulse;
    Note? _note;
    bool _rightToLeft, _border;

    /// <summary>The part of the view that is translated, or null for all of it. Patches are placed relative to it.</summary>
    public Box? Area { get; set; }

    /// <param name="waiting">Where text has been found that is not translated yet.</param>
    public void Show(IReadOnlyCollection<Patch> patches, IReadOnlyCollection<Box> waiting, Note? note, bool rightToLeft, bool border)
    {
        _pulse = waiting.Count == 0 ? null : _pulse ?? Pulsing();
        (_patches, _waiting, _note, _rightToLeft, _border) = (patches, waiting, note, rightToLeft, border);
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
        double width = ActualWidth * dpi.DpiScaleX, height = ActualHeight * dpi.DpiScaleY;
        var area = Area is { } a ? new Rect(a.X, a.Y, a.W, a.H) : new Rect(0, 0, width, height);
        if (_border) dc.DrawRectangle(null, new Pen(new SolidColorBrush(Accent), 2), new Rect(area.X + 1, area.Y + 1, Math.Max(0, area.Width - 2), Math.Max(0, area.Height - 2)));
        dc.PushTransform(new TranslateTransform(area.X, area.Y));
        foreach (var box in _waiting) dc.DrawRoundedRectangle(_pulse, null, new Rect(box.X, box.Y, box.W, box.H), 3, 3);
        foreach (var patch in _patches) Draw(dc, patch);
        dc.Pop();
        if (_note != null) DrawNote(dc, _note, area, width, height, dpi.DpiScaleY);
        dc.Pop();
    }

    void Draw(DrawingContext dc, Patch p)
    {
        var text = Fit(p);
        double textWidth = Math.Min(text.Width, text.MaxTextWidth);
        double areaWidth = Math.Max(p.Box.W, textWidth + 4);
        double left = p.Anchor switch
        {
            Anchor.Left => p.Box.X,
            Anchor.Right => p.Box.Right - areaWidth,
            _ => Math.Clamp(p.Box.X + (p.Box.W - areaWidth) / 2, p.Room.X, Math.Max(p.Room.X, p.Room.Right - areaWidth)),
        };
        var area = new Rect(left, p.Box.Y, areaWidth, Math.Max(p.Box.H, text.Height));
        dc.DrawRoundedRectangle(new SolidColorBrush(p.Background), null, area, 3, 3);
        double x = p.Anchor == Anchor.Centre ? area.X + (area.Width - text.MaxTextWidth) / 2
            : _rightToLeft ? area.Right - 2 - text.MaxTextWidth
            : p.Anchor == Anchor.Right ? area.Right - 2 - textWidth : area.X + 2;
        dc.DrawText(text, new Point(x, area.Y + (area.Height - text.Height) / 2));
    }

    /// <summary>Starts at the size of the original text, then uses free space beside it, and only then shrinks.</summary>
    FormattedText Fit(Patch p)
    {
        double size = Math.Max(MinimumSize, p.LineHeight * 0.68);
        while (true)
        {
            var text = Format(p.Text, size, new SolidColorBrush(p.Foreground));
            if (p.Anchor == Anchor.Centre) text.TextAlignment = TextAlignment.Center;
            if (Fits(p.Box) || Fits(p.Room) || size <= MinimumSize) return text;
            size = Math.Max(MinimumSize, size * 0.92);

            bool Fits(Box box)
            {
                text.MaxTextWidth = Math.Max(20, box.W - 4);
                return text.MinWidth <= text.MaxTextWidth && text.Height <= Math.Max(box.H, size * 1.5);
            }
        }
    }

    /// <summary>Beside the area when the view is larger than that, so it covers no text. The size follows the scale of the screen.</summary>
    void DrawNote(DrawingContext dc, Note note, Rect area, double width, double height, double scale)
    {
        double gap = 10 * scale, pad = 12 * scale, ring = note.Busy ? 12 * scale : 0, lead = note.Busy ? ring + 8 * scale : 0;
        var text = Format(note.Text, 14 * scale, Brushes.White);
        text.FlowDirection = FlowDirection.LeftToRight;
        text.MaxTextWidth = Math.Max(60, (Area == null ? width : Math.Min(width, 520 * scale)) - 2 * (gap + pad) - lead);
        double w = text.Width + lead + 2 * pad, h = text.Height + 12 * scale;
        double x = Math.Clamp(area.X + (area.Width - w) / 2, 0, Math.Max(0, width - w));
        double y = Area == null ? gap
            : area.Bottom + gap + h <= height ? area.Bottom + gap
            : area.Y - gap - h >= 0 ? area.Y - gap - h : area.Bottom - gap - h;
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

/// <summary>A window that a session draws its translations in.</summary>
public interface IOverlay
{
    PatchView View { get; }
    void Show();
    void Hide();
    void Close();
}

/// <summary>Holds the patches over the live screen and lets clicks through.</summary>
public sealed class OverlayWindow : Window, IOverlay
{
    readonly Box _area;

    public PatchView View { get; } = new();

    public OverlayWindow(Box area)
    {
        _area = area;
        Title = "Screen Translate overlay";
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ShowInTaskbar = false;
        ShowActivated = false;
        Topmost = true;
        IsHitTestVisible = false;
        Content = View;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var hwnd = new WindowInteropHelper(this).Handle;
        if (!Native.MakeOverlay(hwnd))
            throw new InvalidOperationException("Screen Translate needs Windows 10 version 2004 or later.");
        Native.Place(hwnd, _area, activate: false);
    }
}
