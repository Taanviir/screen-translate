using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using Forms = System.Windows.Forms;

namespace ScreenTranslate;

public partial class App : Application
{
    const int ScreenId = 1, RegionId = 2, WmHotkey = 0x0312;
    static readonly TimeSpan UnloadAfter = TimeSpan.FromMinutes(10);

    readonly Settings _settings = Settings.Load();
    readonly Ocr _ocr = new();
    readonly Dictionary<string, string> _cache = [];
    readonly Forms.NotifyIcon _tray = new() { Text = "Screen Translate" };
    readonly DispatcherTimer _idle = new() { Interval = UnloadAfter };
    ITranslator? _translator;
    LiveSession? _session;
    SettingsWindow? _window;
    HwndSource? _messages;
    EventWaitHandle? _showRequest;
    CancellationTokenSource _download = new();
    string? _downloadStatus;
    bool _picking;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        AppDomain.CurrentDomain.UnhandledException += (_, x) => ErrorLog.Write("crash", (Exception)x.ExceptionObject);
        if (e.Args.Contains("--image"))
        {
            Shutdown(await ImageCommand.RunAsync(e.Args));
            return;
        }
        _showRequest = new EventWaitHandle(false, EventResetMode.AutoReset, "ScreenTranslate.ShowSettings", out bool first);
        if (!first)
        {
            _showRequest.Set();
            Shutdown();
            return;
        }
        ThreadPool.RegisterWaitForSingleObject(_showRequest, (_, _) => Dispatcher.BeginInvoke(OpenSettings), null, Timeout.Infinite, executeOnlyOnce: false);

        using (var icon = GetResourceStream(new Uri("app.ico", UriKind.Relative)).Stream)
            _tray.Icon = new System.Drawing.Icon(icon, Forms.SystemInformation.SmallIconSize);
        _tray.ContextMenuStrip = new Forms.ContextMenuStrip();
        _tray.ContextMenuStrip.Items.Add("Translate screen", null, (_, _) => ToggleScreen());
        _tray.ContextMenuStrip.Items.Add("Translate area…", null, (_, _) => ToggleRegion());
        _tray.ContextMenuStrip.Items.Add("Settings…", null, (_, _) => OpenSettings());
        _tray.ContextMenuStrip.Items.Add("Exit", null, (_, _) => Shutdown());
        _tray.DoubleClick += (_, _) => OpenSettings();
        _tray.Visible = true;

        _messages = new HwndSource(new HwndSourceParameters("ScreenTranslate.Hotkeys") { WindowStyle = 0 });
        _messages.AddHook(OnMessage);
        _idle.Tick += (_, _) => UnloadTranslator();

        var problem = Apply();
        if (problem != null || !e.Args.Contains("--background") || Assets.MissingBytes(_settings.Engine) > 0) OpenSettings();
        if (problem != null) _window?.Say(problem);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _tray.Dispose();
        _session?.Stop();
        _translator?.Dispose();
        _messages?.Dispose();
        base.OnExit(e);
    }

    string? Apply()
    {
        StopSession();
        UnloadTranslator();
        _cache.Clear();
        _settings.Save();
        _ = DownloadAsync();

        var hwnd = _messages!.Handle;
        Native.Unregister(hwnd, ScreenId);
        Native.Unregister(hwnd, RegionId);
        var taken = new List<string>();
        if (!Native.Register(hwnd, ScreenId, _settings.ScreenHotkey)) taken.Add(_settings.ScreenHotkey.ToString());
        if (!Native.Register(hwnd, RegionId, _settings.RegionHotkey)) taken.Add(_settings.RegionHotkey.ToString());
        return taken.Count == 0 ? null : $"{string.Join(" and ", taken)} is already used by another app. Choose a different shortcut.";
    }

    async Task DownloadAsync()
    {
        _download.Cancel();
        var current = _download = new CancellationTokenSource();
        _downloadStatus = null;
        if (Assets.MissingBytes(_settings.Engine) == 0) return;
        Report("Downloading models…");
        try
        {
            await Task.Run(() => Assets.DownloadAsync(_settings.Engine, new Progress<string>(Report), current.Token));
            if (current != _download) return;
            Report($"Ready. Press {_settings.ScreenHotkey} to translate the screen.");
            _downloadStatus = null;
        }
        catch (OperationCanceledException) { }
        catch (Exception e)
        {
            ErrorLog.Write("download", e);
            Report($"The download failed: {e.Message} Save again to retry.");
        }

        void Report(string message)
        {
            if (current != _download) return;
            Dispatcher.Invoke(() => { _downloadStatus = message; _window?.Say(message); });
        }
    }

    nint OnMessage(nint hwnd, int message, nint id, nint lParam, ref bool handled)
    {
        if (message != WmHotkey) return 0;
        handled = true;
        if (id == ScreenId) ToggleScreen();
        else ToggleRegion();
        return 0;
    }

    void ToggleScreen()
    {
        if (!StopSession()) Start(Native.MonitorUnderCursor(), border: false);
    }

    void ToggleRegion()
    {
        if (_picking || StopSession()) return;
        _picking = true;
        var area = RegionPicker.Pick(Native.MonitorUnderCursor());
        _picking = false;
        if (area is { } chosen) Start(chosen, border: true);
    }

    bool StopSession()
    {
        if (_session == null) return false;
        _session.Stop();
        _session = null;
        return true;
    }

    async void Start(Box area, bool border)
    {
        if (Assets.MissingBytes(_settings.Engine) > 0)
        {
            _tray.ShowBalloonTip(4000, "Not ready yet", _downloadStatus ?? "The models are still downloading.", Forms.ToolTipIcon.Info);
            return;
        }
        _idle.Stop();
        _translator ??= Translator.Create(_settings);
        var session = _session = new LiveSession(area, border, _ocr, _translator, _settings, _cache);
        try { await session.RunAsync(); }
        catch (Exception e)
        {
            ErrorLog.Write("live session", e);
            _tray.ShowBalloonTip(6000, "Screen Translate stopped", e.Message, Forms.ToolTipIcon.Error);
        }
        // A new session may have started while this one was winding down.
        if (_session != null && _session != session) return;
        _session = null;
        _idle.Start();
    }

    void UnloadTranslator()
    {
        _idle.Stop();
        _translator?.Dispose();
        _translator = null;
    }

    void OpenSettings()
    {
        if (_window != null) { _window.Activate(); return; }
        _window = new SettingsWindow(_settings, Apply);
        _window.Closed += (_, _) => _window = null;
        if (_downloadStatus != null) _window.Say(_downloadStatus);
        _window.Show();
        _window.Activate();
    }
}
