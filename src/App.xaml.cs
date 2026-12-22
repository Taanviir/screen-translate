using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using Forms = System.Windows.Forms;

namespace ScreenTranslate;

public partial class App : Application
{
    const int ScreenId = 1, RegionId = 2, CopyId = 3, PeekId = 4, LastAreaId = 5, PauseId = 6, WmHotkey = 0x0312;
    static readonly TimeSpan UnloadAfter = TimeSpan.FromMinutes(10);

    readonly Settings _settings = Settings.Load();
    readonly Ocr _ocr = new();
    readonly Dictionary<string, string> _cache = [];
    readonly Forms.NotifyIcon _tray = new() { Text = "Screen Translate" };
    readonly DispatcherTimer _idle = new() { Interval = UnloadAfter };
    System.Drawing.Icon? _idleIcon, _activeIcon, _pausedIcon;
    readonly Forms.ToolStripMenuItem _screenItem = new(), _areaItem = new(), _lastAreaItem = new("Translate the same area again"), _pauseItem = new();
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
        _tray.ContextMenuStrip = new Forms.ContextMenuStrip();
        _screenItem.Click += (_, _) => ToggleScreen();
        _areaItem.Click += (_, _) => ToggleRegion();
        _lastAreaItem.Click += (_, _) => ToggleLastArea();
        _pauseItem.Click += (_, _) => TogglePause();
        _tray.ContextMenuStrip.Items.AddRange([_screenItem, _areaItem, _lastAreaItem, _pauseItem]);
        _tray.ContextMenuStrip.Items.Add(new Forms.ToolStripSeparator());
        var from = (Forms.ToolStripMenuItem)_tray.ContextMenuStrip.Items.Add("Translate from");
        var to = (Forms.ToolStripMenuItem)_tray.ContextMenuStrip.Items.Add("Translate to");
        _tray.ContextMenuStrip.Opening += (_, _) => FillLanguages(from, to);
        _tray.ContextMenuStrip.Items.Add(new Forms.ToolStripSeparator());
        _tray.ContextMenuStrip.Items.Add("Settings…", null, (_, _) => OpenSettings());
        _tray.ContextMenuStrip.Items.Add("Exit", null, (_, _) => Shutdown());
        _tray.DoubleClick += (_, _) => OpenSettings();
        ShowState();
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
        Native.Unregister(hwnd, LastAreaId);
        var taken = new List<string>();
        foreach (var (id, hotkey) in new[] { (ScreenId, _settings.ScreenHotkey), (RegionId, _settings.RegionHotkey), (LastAreaId, _settings.LastAreaHotkey),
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
        _screenItem.Text = on ? "Stop translating" : "Translate screen";
        _areaItem.Text = "Translate area…";
        _areaItem.Visible = !on;
        _lastAreaItem.Visible = !on && _settings.LastArea is { } area && Native.IsOnScreen(area);
        _pauseItem.Text = paused ? "Resume" : "Pause";
        _pauseItem.Visible = on;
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

    void FillLanguages(Forms.ToolStripMenuItem from, Forms.ToolStripMenuItem to)
    {
        Fill(from, Languages.Readable, _settings.Source, l => SwitchLanguages(l?.Code, _settings.To));
        from.DropDownItems.Insert(0, Entry(null, _settings.Source, l => SwitchLanguages(null, _settings.To)));
        Fill(to, Languages.All, _settings.Target, l => SwitchLanguages(_settings.From, l!.Code));

        void Fill(Forms.ToolStripMenuItem menu, Language[] all, Language? current, Action<Language?> pick)
        {
            menu.DropDownItems.Clear();
            var recent = _settings.RecentLanguages.Select(Languages.Find).Where(all.Contains).ToList();
            foreach (var language in recent) menu.DropDownItems.Add(Entry(language, current, pick));
            if (recent.Count > 0) menu.DropDownItems.Add(new Forms.ToolStripSeparator());
            foreach (var language in all.Except(recent)) menu.DropDownItems.Add(Entry(language, current, pick));
        }

        static Forms.ToolStripMenuItem Entry(Language? language, Language? current, Action<Language?> pick) =>
            new(language?.Name ?? SettingsWindow.AnyLanguage, null, (_, _) => pick(language)) { Checked = language == current };
    }

    void SwitchLanguages(string? from, string to)
    {
        var running = _session;
        StopSession();
        _settings.SetLanguages(from, to);
        _settings.Save();
        _cache.Clear();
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
        if (area is not { } chosen) return;
        _settings.LastArea = chosen;
        _settings.Save();
        Start(chosen, border: true);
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

    async void Start(Box area, bool border)
    {
        if (Assets.MissingBytes(_settings.Engine) > 0)
        {
            _tray.ShowBalloonTip(4000, "Not ready yet", _downloadStatus ?? "The models are still downloading.", Forms.ToolTipIcon.Info);
            return;
        }
        _idle.Stop();
        _translator ??= Translator.Create(_settings);
        Native.Register(_messages!.Handle, CopyId, _settings.CopyHotkey);
        Native.Register(_messages.Handle, PeekId, _settings.PeekHotkey);
        Native.Register(_messages.Handle, PauseId, _settings.PauseHotkey);
        var session = _session = new LiveSession(area, border, _ocr, _translator, _settings, _cache);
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
