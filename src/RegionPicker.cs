using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ScreenTranslate;

/// <summary>
/// Freezes one monitor and lets the user drag out the area to translate, or click a window to take all of it.
/// It stays open afterwards, and the translation appears in it.
/// </summary>
public sealed class RegionPicker : Window
{
    const int SmallestSide = 24, ClickWithin = 8;
    static readonly Brush Shade = Frozen(new SolidColorBrush(Color.FromArgb(0x66, 0, 0, 0)));
    static readonly Pen Outline = new(Frozen(new SolidColorBrush(Color.FromRgb(0x3B, 0x82, 0xF6))), 2);

    readonly Box _monitor;
    readonly Box[] _windows;
    readonly DimmedPicture _picture;
    readonly TaskCompletionSource<Box?> _choice = new();
    Point? _start;
    Box _hovered, _marked;
    bool _isRehearsal;

    public PatchView View { get; } = new();
    public SnipBar Bar { get; } = new();

    /// <summary>The area as it stands, relative to the monitor: the window under the mouse, then what is drawn.</summary>
    public event Action<Box>? Drawing;

    /// <param name="windows">From front to back.</param>
    public RegionPicker(Box monitor, Frame screen, IEnumerable<AppWindow> windows)
    {
        _monitor = monitor;
        _windows = windows.Where(w => w.Box.Intersects(monitor)).Select(w => w.Box.Intersect(monitor).Offset(-monitor.X, -monitor.Y)).Where(IsLargeEnough).ToArray();
        Title = "Choose an area to translate";
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        Background = Brushes.Black;
        ShowInTaskbar = false;
        Topmost = true;
        Cursor = Cursors.Cross;
        _picture = new DimmedPicture(screen);
        Content = new System.Windows.Controls.Grid { Children = { _picture, View, Bar } };
    }

    /// <summary>Shows the window and waits for the area, in screen coordinates. Null when the user gave up.</summary>
    public Task<Box?> PickAsync()
    {
        Show();
        return _choice.Task;
    }

    /// <summary>Opens and closes one out of sight, because the first window takes much longer than the next ones.</summary>
    public static void Prepare()
    {
        var picker = new RegionPicker(new Box(-32000, -32000, 64, 64), new Frame(new byte[64 * 64 * 4], 64, 64), []) { ShowActivated = false, _isRehearsal = true };
        picker.ContentRendered += (_, _) => picker.Close();
        picker.Show();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var hwnd = new WindowInteropHelper(this).Handle;
        // Until the picture is drawn the window is black, which would flash.
        Native.Cloak(hwnd, true);
        Native.Place(hwnd, _monitor, activate: !_isRehearsal);
    }

    protected override void OnContentRendered(EventArgs e)
    {
        base.OnContentRendered(e);
        if (_isRehearsal) return;
        Native.Cloak(new WindowInteropHelper(this).Handle, false);
        Activate();
        var (x, y) = Native.Cursor();
        Hover(x - _monitor.X, y - _monitor.Y);
    }

    protected override void OnClosed(EventArgs e)
    {
        base.OnClosed(e);
        _choice.TrySetResult(null);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape && !_choice.Task.IsCompleted) Close();
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        if (_choice.Task.IsCompleted) return;
        _start = e.GetPosition(this);
        CaptureMouse();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (_choice.Task.IsCompleted) return;
        var at = e.GetPosition(this);
        var here = InPixels(new Rect(at, at));
        if (_start is { } start && InPixels(new Rect(start, at)) is var drawn && IsDrag(drawn)) Mark(Usable(drawn));
        else Hover(here.X, here.Y);
    }

    /// <summary>Until something is drawn, a click takes the window under the mouse, or the whole monitor beside them all.</summary>
    void Hover(int x, int y)
    {
        var window = _windows.Append(new Box(0, 0, _monitor.W, _monitor.H)).FirstOrDefault(w => w.DistanceTo(x, y) == 0);
        if (window == default) return;
        _hovered = window;
        Mark(window);
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        if (_start is not { } start) return;
        var drawn = InPixels(new Rect(start, e.GetPosition(this)));
        _start = null;
        ReleaseMouseCapture();
        Choose(IsDrag(drawn) ? Usable(drawn) : _hovered);
    }

    void Choose(Box drawn)
    {
        Mark(drawn);
        View.Area = drawn;
        Cursor = Cursors.Arrow;
        _choice.SetResult(drawn.Offset(_monitor.X, _monitor.Y));
    }

    public void ShowBar(bool on)
    {
        Bar.Visibility = on ? Visibility.Visible : Visibility.Hidden;
        if (!on) return;
        const double Gap = 10;
        var dpi = VisualTreeHelper.GetDpi(this);
        Bar.Margin = new Thickness();
        Bar.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        double w = Bar.DesiredSize.Width * dpi.DpiScaleX, h = Bar.DesiredSize.Height * dpi.DpiScaleY;
        var (x, y) = PatchView.Beside(View.Area, w, h, _monitor.W, _monitor.H, Gap * dpi.DpiScaleY);
        Bar.Margin = new Thickness(x / dpi.DpiScaleX, y / dpi.DpiScaleY, 0, 0);
    }

    /// <summary>Whether a screen position is on the translated area or the buttons.</summary>
    public bool IsOnSnip(int x, int y)
    {
        (x, y) = (x - _monitor.X, y - _monitor.Y);
        var dpi = VisualTreeHelper.GetDpi(this);
        return View.Area.DistanceTo(x, y) == 0
            || Bar.IsVisible && new Rect(Bar.Margin.Left, Bar.Margin.Top, Bar.ActualWidth, Bar.ActualHeight).Contains(x / dpi.DpiScaleX, y / dpi.DpiScaleY);
    }

    void Mark(Box area)
    {
        if (area == _marked) return;
        _marked = area;
        var dpi = VisualTreeHelper.GetDpi(this);
        _picture.Bright = new Rect(area.X / dpi.DpiScaleX, area.Y / dpi.DpiScaleY, area.W / dpi.DpiScaleX, area.H / dpi.DpiScaleY);
        Drawing?.Invoke(area);
    }

    Box InPixels(Rect area)
    {
        var dpi = VisualTreeHelper.GetDpi(this);
        int x = Math.Max(0, (int)(area.X * dpi.DpiScaleX)), y = Math.Max(0, (int)(area.Y * dpi.DpiScaleY));
        return new Box(x, y, Math.Min(_monitor.W - x, (int)(area.Width * dpi.DpiScaleX)), Math.Min(_monitor.H - y, (int)(area.Height * dpi.DpiScaleY)));
    }

    static bool IsDrag(Box area) => area.W >= ClickWithin || area.H >= ClickWithin;

    /// <summary>A line of text is easy to draw too thin.</summary>
    Box Usable(Box drawn)
    {
        int w = Math.Max(SmallestSide, drawn.W), h = Math.Max(SmallestSide, drawn.H);
        return new Box(Math.Min(drawn.X, _monitor.W - w), Math.Min(drawn.Y, _monitor.H - h), w, h);
    }

    static bool IsLargeEnough(Box area) => area.W >= SmallestSide && area.H >= SmallestSide;

    static T Frozen<T>(T value) where T : Freezable
    {
        value.Freeze();
        return value;
    }

    /// <summary>The frozen screen, dark everywhere but in the chosen area.</summary>
    sealed class DimmedPicture(Frame screen) : FrameworkElement
    {
        readonly BitmapSource _picture = Frozen(BitmapSource.Create(screen.W, screen.H, 96, 96, PixelFormats.Bgr32, null, screen.Pixels, screen.W * 4));
        Rect _bright = Rect.Empty;

        public Rect Bright
        {
            set
            {
                _bright = value;
                InvalidateVisual();
            }
        }

        protected override void OnRender(DrawingContext dc)
        {
            var all = new Rect(RenderSize);
            RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.NearestNeighbor);
            dc.DrawImage(_picture, all);
            dc.DrawGeometry(Shade, null, new CombinedGeometry(GeometryCombineMode.Exclude, new RectangleGeometry(all), new RectangleGeometry(_bright)));
            if (!_bright.IsEmpty) dc.DrawRectangle(null, Outline, _bright);
        }
    }
}
