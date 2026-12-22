using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Microsoft.Win32;

namespace ScreenTranslate;

public partial class SettingsWindow : Window
{
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run", RunName = "ScreenTranslate";
    public const string AnyLanguage = "Detect automatically";
    readonly Settings _settings;
    readonly Func<string?> _apply;
    readonly Dictionary<TextBox, Hotkey> _hotkeys;
    string _deepLKey, _googleKey;
    Engine _shown;

    /// <param name="apply">Saves and applies the settings. Returns a problem to show, or null.</param>
    public SettingsWindow(Settings settings, Func<string?> apply)
    {
        (_settings, _apply) = (settings, apply);
        (_deepLKey, _googleKey, _shown) = (settings.DeepLKey, settings.GoogleKey, settings.Engine);
        InitializeComponent();
        From.ItemsSource = new object[] { AnyLanguage }.Concat(Languages.Readable).ToArray();
        To.ItemsSource = Languages.All;
        ShowLanguages();
        _hotkeys = new()
        {
            [ScreenKeys] = settings.ScreenHotkey, [RegionKeys] = settings.RegionHotkey,
            [LastAreaKeys] = settings.LastAreaHotkey, [PauseKeys] = settings.PauseHotkey,
            [SnipKeys] = settings.SnipHotkey, [CopyKeys] = settings.CopyHotkey, [PeekKeys] = settings.PeekHotkey,
        };
        foreach (var (box, hotkey) in _hotkeys) box.Text = hotkey.ToString();
        using var run = Registry.CurrentUser.OpenSubKey(RunKey);
        Startup.IsChecked = run?.GetValue(RunName) != null;
        Service.SelectedIndex = (int)settings.Engine;
        ShowKey();
    }

    public void ShowLanguages()
    {
        From.SelectedItem = (object?)_settings.Source ?? AnyLanguage;
        To.SelectedItem = _settings.Target;
    }

    public void Say(string message) => Message.Text = message;

    void ServiceChanged(object sender, SelectionChangedEventArgs e)
    {
        KeepKey();
        _shown = (Engine)Service.SelectedIndex;
        ShowKey();
    }

    void KeepKey()
    {
        if (_shown == Engine.DeepL) _deepLKey = ApiKey.Password.Trim();
        if (_shown == Engine.Google) _googleKey = ApiKey.Password.Trim();
    }

    void ShowKey()
    {
        KeyPanel.Visibility = _shown == Engine.Local ? Visibility.Collapsed : Visibility.Visible;
        ApiKey.Password = _shown == Engine.DeepL ? _deepLKey : _googleKey;
        KeyHelp.Text = $"Paste your {(_shown == Engine.DeepL ? "DeepL" : "Google Cloud")} API key. Text on your screen will be sent to {(_shown == Engine.DeepL ? "DeepL" : "Google")}.";
    }

    void RecordHotkey(object sender, KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key is Key.Tab or Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin) return;
        e.Handled = true;
        var hotkey = new Hotkey(Keyboard.Modifiers, key);
        if ((hotkey.Modifiers & ~ModifierKeys.Shift) == 0 && key is < Key.F1 or > Key.F24)
        {
            Say("A shortcut needs Ctrl, Alt or Win.");
            return;
        }
        Say("");
        var box = (TextBox)sender;
        _hotkeys[box] = hotkey;
        box.Text = hotkey.ToString();
    }

    void SaveClicked(object sender, RoutedEventArgs e)
    {
        KeepKey();
        _settings.SetLanguages((From.SelectedItem as Language)?.Code, ((Language)To.SelectedItem).Code);
        _settings.Engine = _shown;
        (_settings.DeepLKey, _settings.GoogleKey) = (_deepLKey, _googleKey);
        (_settings.ScreenHotkey, _settings.RegionHotkey) = (_hotkeys[ScreenKeys], _hotkeys[RegionKeys]);
        (_settings.LastAreaHotkey, _settings.PauseHotkey) = (_hotkeys[LastAreaKeys], _hotkeys[PauseKeys]);
        _settings.SnipHotkey = _hotkeys[SnipKeys];
        (_settings.CopyHotkey, _settings.PeekHotkey) = (_hotkeys[CopyKeys], _hotkeys[PeekKeys]);
        using (var run = Registry.CurrentUser.CreateSubKey(RunKey))
        {
            if (Startup.IsChecked == true) run.SetValue(RunName, $"\"{Environment.ProcessPath}\" --background");
            else run.DeleteValue(RunName, throwOnMissingValue: false);
        }
        if (_apply() is { } problem) Say(problem);
        else Close();
    }
}
