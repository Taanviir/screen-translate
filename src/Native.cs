using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace ScreenTranslate;

public readonly record struct AppWindow(nint Handle, Box Box);

static partial class Native
{

    [StructLayout(LayoutKind.Sequential)] struct Point { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] struct Rect { public int L, T, R, B; }
    [StructLayout(LayoutKind.Sequential)] struct MonitorInfo { public int Size; public Rect Monitor, Work; public uint Flags; }
    [StructLayout(LayoutKind.Sequential)]
    struct BitmapInfo { public int Size, Width, Height; public short Planes, Bits; public int Compression, ImageSize, Xppm, Yppm, Used, Important; }

    [LibraryImport("user32.dll")] private static partial int GetCursorPos(out Point p);
    [LibraryImport("user32.dll")] private static partial nint MonitorFromPoint(Point p, uint flags);
    [LibraryImport("user32.dll", EntryPoint = "GetMonitorInfoW")] private static partial int GetMonitorInfo(nint monitor, ref MonitorInfo info);
    [LibraryImport("user32.dll")] private static partial nint GetDC(nint hwnd);
    [LibraryImport("user32.dll")] private static partial int ReleaseDC(nint hwnd, nint dc);
    [LibraryImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static partial nint GetWindowLongPtr(nint hwnd, int index);
    [LibraryImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] private static partial nint SetWindowLongPtr(nint hwnd, int index, nint value);
    [LibraryImport("user32.dll", SetLastError = true)] private static partial int SetWindowDisplayAffinity(nint hwnd, uint affinity);
    [LibraryImport("user32.dll")] private static partial int SetWindowPos(nint hwnd, nint after, int x, int y, int w, int h, uint flags);
    [LibraryImport("user32.dll")] private static partial int RegisterHotKey(nint hwnd, int id, uint modifiers, uint key);
    [LibraryImport("user32.dll")] private static partial int UnregisterHotKey(nint hwnd, int id);
    [LibraryImport("user32.dll")] private static partial nint MonitorFromRect(in Rect rect, uint flags);
    [LibraryImport("user32.dll")] private static partial int DestroyIcon(nint icon);
    [LibraryImport("user32.dll")] private static partial int SetForegroundWindow(nint hwnd);
    [LibraryImport("user32.dll")] private static partial short GetAsyncKeyState(int key);
    [LibraryImport("user32.dll")] private static partial nint GetTopWindow(nint parent);
    [LibraryImport("user32.dll")] private static partial nint GetWindow(nint hwnd, uint which);
    [LibraryImport("user32.dll")] private static partial int IsWindowVisible(nint hwnd);
    [LibraryImport("user32.dll")] private static partial int IsIconic(nint hwnd);
    [LibraryImport("user32.dll")] private static unsafe partial uint GetWindowThreadProcessId(nint hwnd, uint* process);
    [LibraryImport("user32.dll", EntryPoint = "FindWindowExW", StringMarshalling = StringMarshalling.Utf16)] private static partial nint FindWindowEx(nint parent, nint after, string name, string? title);
    [LibraryImport("user32.dll", EntryPoint = "GetClassNameW")] private static unsafe partial int GetClassName(nint hwnd, char* name, int longest);
    [LibraryImport("dwmapi.dll")] private static unsafe partial int DwmGetWindowAttribute(nint hwnd, int attribute, void* value, int size);
    [LibraryImport("dwmapi.dll")] private static unsafe partial int DwmSetWindowAttribute(nint hwnd, int attribute, void* value, int size);
    [LibraryImport("gdi32.dll")] private static partial nint CreateCompatibleDC(nint dc);
    [LibraryImport("gdi32.dll")] private static partial int DeleteDC(nint dc);
    [LibraryImport("gdi32.dll")] private static partial nint CreateDIBSection(nint dc, ref BitmapInfo info, uint usage, out nint bits, nint section, uint offset);
    [LibraryImport("gdi32.dll")] private static partial nint SelectObject(nint dc, nint obj);
    [LibraryImport("gdi32.dll")] private static partial int DeleteObject(nint obj);
    [LibraryImport("gdi32.dll", SetLastError = true)] private static partial int BitBlt(nint dst, int x, int y, int w, int h, nint src, int sx, int sy, uint rop);
    [LibraryImport("kernel32.dll", EntryPoint = "CreateJobObjectW")] private static partial nint CreateJobObject(nint attributes, nint name);
    [LibraryImport("kernel32.dll")] private static unsafe partial int SetInformationJobObject(nint job, int infoClass, void* info, int length);
    [LibraryImport("kernel32.dll")] private static partial int AssignProcessToJobObject(nint job, nint process);

    /// <summary>The visible windows of other apps, from front to back.</summary>
    public static unsafe List<AppWindow> Windows()
    {
        const int FrameBounds = 9, Cloaked = 14, ExStyle = -20, ClickThrough = 0x20;
        var windows = new List<AppWindow>();
        for (nint window = GetTopWindow(0); window != 0; window = GetWindow(window, 2))
        {
            uint process;
            int cloaked = 0;
            Rect r;
            GetWindowThreadProcessId(window, &process);
            if (IsWindowVisible(window) == 0 || IsIconic(window) != 0 || process == Environment.ProcessId || (GetWindowLongPtr(window, ExStyle) & ClickThrough) != 0) continue;
            DwmGetWindowAttribute(window, Cloaked, &cloaked, sizeof(int));
            if (cloaked == 0 && DwmGetWindowAttribute(window, FrameBounds, &r, sizeof(Rect)) == 0) windows.Add(new AppWindow(window, new Box(r.L, r.T, r.R - r.L, r.B - r.T)));
        }
        return windows;
    }

    public static unsafe string ClassOf(nint window)
    {
        const int Longest = 256;
        var name = stackalloc char[Longest];
        return new string(name, 0, GetClassName(window, name, Longest));
    }

    public static nint ChildOfClass(nint window, string name) => FindWindowEx(window, 0, name, null);

    public static void Focus(nint hwnd) => SetForegroundWindow(hwnd);

    public static (int X, int Y) Cursor()
    {
        GetCursorPos(out var p);
        return (p.X, p.Y);
    }

    /// <summary>False when the monitor the area was on is gone or smaller now.</summary>
    public static bool IsOnScreen(Box area)
    {
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        var monitor = MonitorFromRect(new Rect { L = area.X, T = area.Y, R = area.Right, B = area.Bottom }, 0);
        if (monitor == 0 || GetMonitorInfo(monitor, ref info) == 0) return false;
        var m = info.Monitor;
        return area.X >= m.L && area.Y >= m.T && area.Right <= m.R && area.Bottom <= m.B;
    }

    /// <summary>The icon with a coloured dot in its corner.</summary>
    public static System.Drawing.Icon WithDot(System.Drawing.Icon icon, System.Drawing.Color colour)
    {
        using var picture = icon.ToBitmap();
        using (var g = System.Drawing.Graphics.FromImage(picture))
        using (var edge = new System.Drawing.SolidBrush(System.Drawing.Color.White))
        using (var fill = new System.Drawing.SolidBrush(colour))
        {
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            float size = picture.Width * 0.56f, at = picture.Width - size, rim = picture.Width / 16f;
            g.FillEllipse(edge, at, at, size - 0.5f, size - 0.5f);
            g.FillEllipse(fill, at + rim, at + rim, size - 0.5f - 2 * rim, size - 0.5f - 2 * rim);
        }
        var handle = picture.GetHicon();
        try { return (System.Drawing.Icon)System.Drawing.Icon.FromHandle(handle).Clone(); }
        finally { DestroyIcon(handle); }
    }

    public static Box MonitorUnderCursor()
    {
        GetCursorPos(out var p);
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        GetMonitorInfo(MonitorFromPoint(p, 2), ref info);
        var m = info.Monitor;
        return new Box(m.L, m.T, m.R - m.L, m.B - m.T);
    }

    public static Frame Capture(Box area)
    {
        var screen = GetDC(0);
        var memory = CreateCompatibleDC(screen);
        var info = new BitmapInfo { Size = Marshal.SizeOf<BitmapInfo>(), Width = area.W, Height = -area.H, Planes = 1, Bits = 32 };
        var bitmap = CreateDIBSection(screen, ref info, 0, out var bits, 0, 0);
        var previous = SelectObject(memory, bitmap);
        try
        {
            const uint SrcCopy = 0x00CC0020;
            if (BitBlt(memory, 0, 0, area.W, area.H, screen, area.X, area.Y, SrcCopy) == 0)
                throw new Win32Exception(Marshal.GetLastPInvokeError(), "Windows refused the screen capture.");
            var pixels = new byte[area.W * area.H * 4];
            Marshal.Copy(bits, pixels, 0, pixels.Length);
            return new Frame(pixels, area.W, area.H);
        }
        finally
        {
            SelectObject(memory, previous);
            DeleteObject(bitmap);
            DeleteDC(memory);
            ReleaseDC(0, screen);
        }
    }

    /// <summary>Lets clicks through and keeps the window out of screen captures, ours included.</summary>
    public static bool MakeOverlay(nint hwnd)
    {
        const int ExStyle = -20, Transparent = 0x20, ToolWindow = 0x80, Layered = 0x80000, NoActivate = 0x8000000;
        const uint ExcludeFromCapture = 0x11;
        SetWindowLongPtr(hwnd, ExStyle, GetWindowLongPtr(hwnd, ExStyle) | Transparent | ToolWindow | Layered | NoActivate);
        return SetWindowDisplayAffinity(hwnd, ExcludeFromCapture) != 0;
    }

    /// <summary>Keeps a window that is open out of sight.</summary>
    public static unsafe void Cloak(nint hwnd, bool on)
    {
        const int CloakAttribute = 13;
        int value = on ? 1 : 0;
        DwmSetWindowAttribute(hwnd, CloakAttribute, &value, sizeof(int));
    }

    public static void Place(nint hwnd, Box area, bool activate)
    {
        const nint TopMost = -1;
        const uint NoActivate = 0x10;
        // Moving to a monitor with another scale makes Windows resize the window, so the second call puts the size right.
        for (int i = 0; i < 2; i++) SetWindowPos(hwnd, TopMost, area.X, area.Y, area.W, area.H, activate ? 0 : NoActivate);
    }

    public static bool Register(nint hwnd, int id, Hotkey hotkey)
    {
        const uint NoRepeat = 0x4000;
        var key = (uint)System.Windows.Input.KeyInterop.VirtualKeyFromKey(hotkey.Key);
        return RegisterHotKey(hwnd, id, (uint)hotkey.Modifiers | NoRepeat, key) != 0;
    }

    public static bool IsDown(System.Windows.Input.Key key) => GetAsyncKeyState(System.Windows.Input.KeyInterop.VirtualKeyFromKey(key)) < 0;

    /// <summary>Whether Esc or a mouse button is down or was pressed since the last call, whichever window had the focus.</summary>
    public static bool WasDismissPressed()
    {
        const int Left = 1, Right = 2, Middle = 4, Escape = 0x1B;
        // Count, not Any: every key has to be asked, or an old press is reported later.
        return new[] { Left, Right, Middle, Escape }.Count(k => GetAsyncKeyState(k) != 0) > 0;
    }

    public static void Unregister(nint hwnd, int id) => UnregisterHotKey(hwnd, id);

    static readonly nint Job = CreateKillOnCloseJob();

    /// <summary>Ties a child process to ours, so it cannot outlive a crash.</summary>
    public static void KillWithUs(Process process) => AssignProcessToJobObject(Job, process.Handle);

    static unsafe nint CreateKillOnCloseJob()
    {
        const int ExtendedLimits = 9, Length = 144, LimitFlagsOffset = 16;
        const uint KillOnJobClose = 0x2000;
        var job = CreateJobObject(0, 0);
        var info = stackalloc byte[Length];
        new Span<byte>(info, Length).Clear();
        *(uint*)(info + LimitFlagsOffset) = KillOnJobClose;
        SetInformationJobObject(job, ExtendedLimits, info, Length);
        return job;
    }
}
