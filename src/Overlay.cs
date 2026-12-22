using System.Globalization;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ScreenTranslate;

/// <summary>A translated patch in capture coordinates, coloured like the text it covers.</summary>
public sealed record Patch(string Text, Box Box, Box Room, int LineHeight, int Lines, Color Background, Color Foreground, Anchor Anchor);

/// <summary>Draws patches over the screen. It works in physical pixels and undoes the DPI scale itself.</summary>
public sealed class PatchView : FrameworkElement
{
    static readonly Typeface Font = new("Segoe UI, Yu Gothic UI, Microsoft YaHei UI, Malgun Gothic, Nirmala UI, Leelawadee UI");
    const double MinimumSize = 9;

    IReadOnlyCollection<Patch> _patches = [];
    string? _status;
    bool _rightToLeft, _border;

    public void Show(IReadOnlyCollection<Patch> patches, string? status, bool rightToLeft, bool border)
    {
        (_patches, _status, _rightToLeft, _border) = (patches, status, rightToLeft, border);
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        var dpi = VisualTreeHelper.GetDpi(this);
        dc.PushTransform(new ScaleTransform(1 / dpi.DpiScaleX, 1 / dpi.DpiScaleY));
        double width = ActualWidth * dpi.DpiScaleX, height = ActualHeight * dpi.DpiScaleY;
        if (_border) dc.DrawRectangle(null, new Pen(new SolidColorBrush(Color.FromRgb(0x3B, 0x82, 0xF6)), 2), new Rect(1, 1, Math.Max(0, width - 2), Math.Max(0, height - 2)));
        foreach (var patch in _patches) Draw(dc, patch);
        if (_status != null) DrawStatus(dc, _status, width);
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

    void DrawStatus(DrawingContext dc, string status, double width)
    {
        var text = Format(status, 18, Brushes.White);
        text.MaxTextWidth = Math.Max(60, width - 40);
        text.FlowDirection = FlowDirection.LeftToRight;
        double w = text.Width + 32;
        dc.DrawRoundedRectangle(new SolidColorBrush(Color.FromArgb(0xE6, 0x1F, 0x1F, 0x23)), null, new Rect((width - w) / 2, 12, w, text.Height + 14), 10, 10);
        dc.DrawText(text, new Point((width - w) / 2 + 16, 19));
    }

    FormattedText Format(string text, double size, Brush brush) =>
        new(text, CultureInfo.CurrentUICulture, _rightToLeft ? FlowDirection.RightToLeft : FlowDirection.LeftToRight, Font, size, brush, 1);
}

/// <summary>Holds the patches. Over the live screen it lets clicks through. With a still picture it covers the screen and takes the clicks.</summary>
public sealed class OverlayWindow : Window
{
    public readonly PatchView View = new();
    readonly Box _area;
    readonly bool _still;

    public OverlayWindow(Box area, Frame? still)
    {
        (_area, _still) = (area, still != null);
        Title = "Screen Translate overlay";
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        AllowsTransparency = true;
        Background = still != null ? PictureOf(still) : Brushes.Transparent;
        RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.NearestNeighbor);
        ShowInTaskbar = false;
        ShowActivated = _still;
        Topmost = true;
        IsHitTestVisible = _still;
        Content = View;
    }

    public static ImageBrush PictureOf(Frame frame) =>
        new(BitmapSource.Create(frame.W, frame.H, 96, 96, PixelFormats.Bgr32, null, frame.Pixels, frame.W * 4)) { Stretch = Stretch.Fill };

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var hwnd = new WindowInteropHelper(this).Handle;
        if (!_still && !Native.MakeOverlay(hwnd))
            throw new InvalidOperationException("Screen Translate needs Windows 10 version 2004 or later.");
        Native.Place(hwnd, _area, activate: _still);
    }

    protected override void OnContentRendered(EventArgs e)
    {
        base.OnContentRendered(e);
        if (_still) Activate();
    }
}
