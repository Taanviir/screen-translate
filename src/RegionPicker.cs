using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;

namespace ScreenTranslate;

/// <summary>Dims one monitor and lets the user drag out the area to translate.</summary>
public sealed class RegionPicker : Window
{
    const int SmallestSide = 24;
    readonly Box _monitor;
    readonly Canvas _canvas = new();
    readonly Rectangle _selection = new() { Stroke = new SolidColorBrush(Color.FromRgb(0x3B, 0x82, 0xF6)), StrokeThickness = 2, Fill = new SolidColorBrush(Color.FromArgb(0x30, 0xFF, 0xFF, 0xFF)) };
    Point? _start;
    Box? _result;

    RegionPicker(Box monitor)
    {
        _monitor = monitor;
        Title = "Choose an area to translate";
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        AllowsTransparency = true;
        Background = new SolidColorBrush(Color.FromArgb(0x59, 0, 0, 0));
        ShowInTaskbar = false;
        Topmost = true;
        Cursor = Cursors.Cross;
        Content = _canvas;
    }

    public static Box? Pick(Box monitor)
    {
        var picker = new RegionPicker(monitor);
        picker.ShowDialog();
        return picker._result;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        Native.Place(new WindowInteropHelper(this).Handle, _monitor, activate: true);
    }

    protected override void OnContentRendered(EventArgs e)
    {
        base.OnContentRendered(e);
        Activate();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape) Close();
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        _start = e.GetPosition(this);
        _canvas.Children.Add(_selection);
        CaptureMouse();
        Resize(_start.Value);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (_start != null) Resize(e.GetPosition(this));
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        if (_start is not { } start) return;
        ReleaseMouseCapture();
        var drawn = new Rect(start, e.GetPosition(this));
        var dpi = VisualTreeHelper.GetDpi(this);
        int x = Math.Max(0, (int)(drawn.X * dpi.DpiScaleX)), y = Math.Max(0, (int)(drawn.Y * dpi.DpiScaleY));
        int w = Math.Min(_monitor.W - x, (int)(drawn.Width * dpi.DpiScaleX)), h = Math.Min(_monitor.H - y, (int)(drawn.Height * dpi.DpiScaleY));
        if (w >= SmallestSide && h >= SmallestSide) _result = new Box(_monitor.X + x, _monitor.Y + y, w, h);
        Close();
    }

    void Resize(Point to)
    {
        var area = new Rect(_start!.Value, to);
        Canvas.SetLeft(_selection, area.X);
        Canvas.SetTop(_selection, area.Y);
        (_selection.Width, _selection.Height) = (area.Width, area.Height);
    }
}
