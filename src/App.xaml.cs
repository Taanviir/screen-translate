using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;
using Forms = System.Windows.Forms;

namespace ScreenTranslate;

public partial class App : Application
{
    const int ScreenId = 1, RegionId = 2, CopyId = 3, PeekId = 4, LastAreaId = 5, PauseId = 6, SnipId = 7, WmHotkey = 0x0312;
    static readonly TimeSpan UnloadAfter = TimeSpan.FromMinutes(10);

    readonly Settings _settings = Settings.Load();
    readonly Ocr _ocr = new();
    readonly TranslationMemory _memory = new();
    readonly Forms.NotifyIcon _tray = new() { Text = "Screen Translate" };
    readonly DispatcherTimer _idle = new() { Interval = UnloadAfter };
    System.Drawing.Icon? _idleIcon, _activeIcon, _pausedIcon;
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
            _idleIcon = new System.Drawing.Icon(icon, Forms.SystemInformation.SmallIconSize);
        _activeIcon = Native.WithDot(_idleIcon, System.Drawing.Color.FromArgb(0x16, 0xA3, 0x4A));
        _pausedIcon = Native.WithDot(_idleIcon, System.Drawing.Color.FromArgb(0xF5, 0x9E, 0x0B));
        _tray.MouseUp += (_, click) => { if (click.Button == Forms.MouseButtons.Right) TrayMenu.Show(BuildMenu(), _messages!.Handle); };
        _tray.DoubleClick += (_, _) => OpenSettings();
        ShowState();
        _tray.Visible = true;

        _messages = new HwndSource(new HwndSourceParameters("ScreenTranslate.Hotkeys") { WindowStyle = 0 });
        _messages.AddHook(OnMessage);
        _idle.Tick += (_, _) => UnloadTranslator();

        var problem = Apply();
        if (problem != null || !e.Args.Contains("--background") || Assets.MissingBytes(_settings.Engine) > 0) OpenSettings();
        if (problem != null) _window?.Say(problem);
        _ = Dispatcher.InvokeAsync(() => { TrayMenu.Prepare(BuildMenu()); RegionPicker.Prepare(); }, DispatcherPriority.ApplicationIdle);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _tray.Dispose();
        _session?.Stop();
        _memory.SaveAsync().Wait(TimeSpan.FromSeconds(2));
        _translator?.Dispose();
        _messages?.Dispose();
        base.OnExit(e);
    }

    string? Apply()
    {
        StopSession();
        UnloadTranslator();
        _memory.Forget();
        _settings.Save();
        _ = DownloadAsync();
        WarmUp();

        var hwnd = _messages!.Handle;
        Native.Unregister(hwnd, ScreenId);
        Native.Unregister(hwnd, RegionId);
        Native.Unregister(hwnd, LastAreaId);
        Native.Unregister(hwnd, SnipId);
        var taken = new List<string>();
        foreach (var (id, hotkey) in new[] { (ScreenId, _settings.ScreenHotkey), (RegionId, _settings.RegionHotkey), (LastAreaId, _settings.LastAreaHotkey), (SnipId, _settings.SnipHotkey),
                     (CopyId, _settings.CopyHotkey), (PeekId, _settings.PeekHotkey), (PauseId, _settings.PauseHotkey) })
            if (!Native.Register(hwnd, id, hotkey)) taken.Add(hotkey.ToString());
        ReleaseSessionHotkeys();
        return taken.Count == 0 ? null : $"{string.Join(" and ", taken)} is already in use. Choose a different shortcut.";
    }

    /// <summary>These only do something while translating, so other apps keep those keys the rest of the time.</summary>
    void ReleaseSessionHotkeys()
    {
        Native.Unregister(_messages!.Handle, CopyId);
        Native.Unregister(_messages.Handle, PeekId);
        Native.Unregister(_messages.Handle, PauseId);
    }

    void ShowState()
    {
        bool on = _session != null, paused = _session is { IsPaused: true };
        _tray.Icon = paused ? _pausedIcon : on ? _activeIcon : _idleIcon;
        _tray.Text = paused ? "Screen Translate: paused" : on ? "Screen Translate: translating" : "Screen Translate";
    }

    void TogglePause()
    {
        _session?.TogglePause();
        ShowState();
    }

    void ToggleLastArea()
    {
        if (_settings.LastArea is { } area && Native.IsOnScreen(area))
        {
            if (!StopSession()) Start(area, border: true);
        }
        else ToggleRegion();
    }

    ContextMenu BuildMenu()
    {
        var menu = new ContextMenu();
        if (_session == null)
        {
            menu.Items.Add(TrayMenu.Item("Translate screen", ToggleScreen, _settings.ScreenHotkey));
            menu.Items.Add(TrayMenu.Item("Translate area…", ToggleRegion, _settings.RegionHotkey));
            if (_settings.LastArea is { } area && Native.IsOnScreen(area))
                menu.Items.Add(TrayMenu.Item("Translate the same area again", ToggleLastArea, _settings.LastAreaHotkey));
            // The menu has to be gone before the screen freezes, or it is in the picture.
            menu.Items.Add(TrayMenu.Item("Snip and translate once…", async () => { await Task.Delay(200); SnipAsync(); }, _settings.SnipHotkey));
        }
        else
        {
            menu.Items.Add(TrayMenu.Item("Stop translating", () => StopSession(), _settings.ScreenHotkey));
            menu.Items.Add(TrayMenu.Item(_session.IsPaused ? "Resume" : "Pause", TogglePause, _settings.PauseHotkey));
        }
        menu.Items.Add(new Separator());
        menu.Items.Add(TrayMenu.LanguageList("Translate from", _settings.Source, Languages.Readable, _settings.RecentLanguages, true,
            l => SwitchLanguages(l?.Code, _settings.To), OpenSettings));
        menu.Items.Add(TrayMenu.LanguageList("Translate to", _settings.Target, Languages.All, _settings.RecentLanguages, false,
            l => SwitchLanguages(_settings.From, l!.Code), OpenSettings));
        menu.Items.Add(new Separator());
        menu.Items.Add(TrayMenu.Item("Settings…", OpenSettings));
        menu.Items.Add(TrayMenu.Item("Exit", Shutdown));
        return menu;
    }

    void SwitchLanguages(string? from, string to)
    {
        var running = _session;
        StopSession();
        _settings.SetLanguages(from, to);
        _settings.Save();
        _window?.ShowLanguages();
        if (running != null) Start(running.Area, running.Border);
    }

    void Copy()
    {
        if (_session?.TextToCopy() is not { Length: > 0 } text) return;
        try
        {
            Forms.Clipboard.SetDataObject(text, copy: true, retryTimes: 5, retryDelay: 50);
            _session.Notify("Copied");
        }
        catch (System.Runtime.InteropServices.ExternalException) { _session.Notify("Another app is using the clipboard. Try again."); }
    }

    async void Peek()
    {
        if (_session is not { } session) return;
        session.Peek(true);
        while (Native.IsDown(_settings.PeekHotkey.Key)) await Task.Delay(30);
        session.Peek(false);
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
            WarmUp();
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
        else if (id == RegionId) ToggleRegion();
        else if (id == CopyId) Copy();
        else if (id == PeekId) Peek();
        else if (id == LastAreaId) ToggleLastArea();
        else if (id == PauseId) TogglePause();
        else if (id == SnipId) SnipAsync();
        return 0;
    }

    void ToggleScreen()
    {
        if (!StopSession()) Start(Native.MonitorUnderCursor(), border: false);
    }

    async void ToggleRegion()
    {
        if (_picking || StopSession()) return;
        _picking = true;
        var area = await new RegionPicker(Native.MonitorUnderCursor(), Native.Windows()).PickAsync();
        _picking = false;
        if (area is not { } chosen) return;
        _settings.LastArea = chosen;
        _settings.Save();
        Start(chosen, border: true);
    }

    async void SnipAsync()
    {
        if (_picking) return;
        bool close = _session is { IsSnip: true };
        StopSession();
        if (close || !IsReady()) return;
        var monitor = Native.MonitorUnderCursor();
        var windows = Native.Windows();
        var screen = Native.Capture(monitor);
        var early = new EarlyReading(_ocr, screen, monitor, windows, _settings.Packs);
        _idle.Stop();
        _translator ??= Translator.Create(_settings);
        // The session prepares it too and reports what goes wrong. This only gives it a head start.
        var translator = _translator;
        _ = Task.Run(() => translator.PrepareAsync(default)).ContinueWith(t => t.Exception);
        _picking = true;
        var window = new RegionPicker(monitor, windows, screen);
        window.Drawing += early.AimAt;
        var area = await window.PickAsync();
        _picking = false;
        if (area is { } chosen) Start(chosen, border: false, new Snip(screen.Crop(chosen.Offset(-monitor.X, -monitor.Y)), early, window));
        else
        {
            early.Stop();
            _idle.Start();
        }
    }

    bool IsReady()
    {
        if (Assets.MissingBytes(_settings.Engine) == 0) return true;
        _tray.ShowBalloonTip(4000, "Not ready yet", _downloadStatus ?? "The models are still downloading.", Forms.ToolTipIcon.Info);
        return false;
    }

    /// <summary>Does everything once that is slow the first time, so the first translation is as fast as the next.</summary>
    void WarmUp()
    {
        if (Assets.MissingBytes(_settings.Engine) > 0) return;
        var packs = _settings.Packs;
        _ = Task.Run(() =>
        {
            try
            {
                _ocr.WarmUp(packs);
                LanguageFilter.For(_settings).NeedsTranslation("warm up");
            }
            catch (Exception e) { ErrorLog.Write("warm-up", e); }
        });
    }

    bool StopSession()
    {
        if (_session == null) return false;
        _session.Stop();
        _session = null;
        ReleaseSessionHotkeys();
        ShowState();
        return true;
    }

    async void Start(Box area, bool border, Snip? snip = null)
    {
        if (!IsReady()) return;
        _idle.Stop();
        _translator ??= Translator.Create(_settings);
        Native.Register(_messages!.Handle, CopyId, _settings.CopyHotkey);
        Native.Register(_messages.Handle, PeekId, _settings.PeekHotkey);
        if (snip == null) Native.Register(_messages.Handle, PauseId, _settings.PauseHotkey);
        var session = _session = new LiveSession(area, border, _ocr, _translator, _settings, _memory, snip);
        ShowState();
        try { await session.RunAsync(); }
        catch (Exception e)
        {
            ErrorLog.Write("live session", e);
            _tray.ShowBalloonTip(6000, "Screen Translate stopped", e.Message, Forms.ToolTipIcon.Error);
        }
        // A new session may have started while this one was winding down.
        if (_session != null && _session != session) return;
        _session = null;
        ReleaseSessionHotkeys();
        ShowState();
        _ = _memory.SaveAsync();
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
