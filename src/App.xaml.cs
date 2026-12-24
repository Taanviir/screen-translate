using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;
using Forms = System.Windows.Forms;

namespace ScreenTranslate;

public partial class App : Application
{
    const int SnipId = 1, CopyId = 2, PeekId = 3, WmHotkey = 0x0312;
    static readonly TimeSpan UnloadAfter = TimeSpan.FromMinutes(10);

    readonly Settings _settings = Settings.Load();
    readonly Ocr _ocr = new();
    readonly TranslationMemory _memory = new();
    readonly Forms.NotifyIcon _tray = new() { Text = "Screen Translate" };
    readonly DispatcherTimer _idle = new() { Interval = UnloadAfter };
    ITranslator? _translator;
    SnipSession? _session;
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
        _tray.MouseUp += (_, click) => { if (click.Button == Forms.MouseButtons.Right) TrayMenu.Show(BuildMenu(), _messages!.Handle); };
        _tray.DoubleClick += (_, _) => SnipFromTrayAsync();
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
        Native.Unregister(hwnd, SnipId);
        var taken = new List<string>();
        foreach (var (id, hotkey) in new[] { (SnipId, _settings.SnipHotkey), (CopyId, _settings.CopyHotkey), (PeekId, _settings.PeekHotkey) })
            if (!Native.Register(hwnd, id, hotkey)) taken.Add(hotkey.ToString());
        ReleaseSessionHotkeys();
        return taken.Count == 0 ? null : $"{string.Join(" and ", taken)} is already in use. Choose a different shortcut.";
    }

    /// <summary>These only do something while a translation is showing, so other apps keep those keys the rest of the time.</summary>
    void ReleaseSessionHotkeys()
    {
        Native.Unregister(_messages!.Handle, CopyId);
        Native.Unregister(_messages.Handle, PeekId);
    }

    /// <summary>The menu or the tray has to be gone before the screen freezes, or it is in the picture.</summary>
    async void SnipFromTrayAsync()
    {
        await Task.Delay(200);
        SnipAsync();
    }

    ContextMenu BuildMenu()
    {
        var menu = new ContextMenu();
        menu.Items.Add(TrayMenu.Item("Snip and translate…", SnipFromTrayAsync, _settings.SnipHotkey));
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
        _settings.SetLanguages(from, to);
        _settings.Save();
        _window?.ShowLanguages();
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
            Report($"Ready. Press {_settings.SnipHotkey} to translate a window.");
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
        if (id == SnipId) SnipAsync();
        else if (id == CopyId) Copy();
        else if (id == PeekId) Peek();
        return 0;
    }

    async void SnipAsync()
    {
        if (_picking || StopSession() || !IsReady()) return;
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
        var window = new RegionPicker(monitor, screen, windows);
        window.Drawing += early.AimAt;
        var area = await window.PickAsync();
        _picking = false;
        if (area is { } chosen) await TranslateAsync(new SnipSession(chosen, screen.Crop(chosen.Offset(-monitor.X, -monitor.Y)), early, window, translator, _settings, _memory));
        else early.Stop();
        if (_session == null) _idle.Start();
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
        return true;
    }

    async Task TranslateAsync(SnipSession session)
    {
        _session = session;
        Native.Register(_messages!.Handle, CopyId, _settings.CopyHotkey);
        Native.Register(_messages.Handle, PeekId, _settings.PeekHotkey);
        try { await session.RunAsync(); }
        catch (Exception e)
        {
            ErrorLog.Write("snip", e);
            _tray.ShowBalloonTip(6000, "Screen Translate stopped", e.Message, Forms.ToolTipIcon.Error);
        }
        _ = _memory.SaveAsync();
        // A new session may have started while this one was winding down.
        if (_session != session) return;
        _session = null;
        ReleaseSessionHotkeys();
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
