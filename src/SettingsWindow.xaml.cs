using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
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
    readonly List<string> _lookFor;
    string _deepLKey, _googleKey;
    Engine _shown;
    CancellationTokenSource _check = new();

    /// <param name="apply">Saves and applies the settings. Returns a problem to show, or null.</param>
    public SettingsWindow(Settings settings, Func<string?> apply)
    {
        (_settings, _apply) = (settings, apply);
        (_deepLKey, _googleKey) = (settings.DeepLKey, settings.GoogleKey);
        _lookFor = settings.LookFor.Where(c => Languages.Find(c)?.Pack != null).ToList();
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
        ShowLookFor();
        if (settings.Engine != Engine.Local) CheckKey();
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
        KeyLabel.Visibility = KeyPanel.Visibility = _shown == Engine.Local ? Visibility.Hidden : Visibility.Visible;
        ApiKey.Password = _shown == Engine.DeepL ? _deepLKey : _googleKey;
        KeyChanged(this, new());
    }

    void KeyChanged(object sender, RoutedEventArgs e)
    {
        _check.Cancel();
        KeyState.Text = "";
        TestButton.IsEnabled = ApiKey.Password.Trim().Length > 0;
    }

    void AskForKeys(object sender, KeyboardFocusChangedEventArgs e) => ((TextBox)sender).Text = "Press new keys…";

    void ShowKeys(object sender, KeyboardFocusChangedEventArgs e) => ((TextBox)sender).Text = _hotkeys[(TextBox)sender].ToString();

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
        if (_shown != Engine.Local && ApiKey.Password.Trim().Length == 0)
        {
            Say("Paste your API key first.");
            return;
        }
        _settings.LookFor = [.. _lookFor];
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
        else if (_shown == Engine.Local) Close();
        else
        {
            Say("Saved.");
            CheckKey();
        }
    }

    void TestClicked(object sender, RoutedEventArgs e) => CheckKey();

    /// <summary>Tries the key in the box, saved or not.</summary>
    async void CheckKey()
    {
        KeepKey();
        _check.Cancel();
        _check = new();
        var ct = _check.Token;
        KeyState.Text = "Testing…";
        string result;
        try
        {
            using var service = Translator.Cloud(_shown, _shown == Engine.DeepL ? _deepLKey : _googleKey);
            result = await service.CheckKeyAsync(ct);
        }
        catch (InvalidOperationException e) { result = e.Message; }
        catch (Exception e) when (e is System.Net.Http.HttpRequestException or OperationCanceledException) { result = "Not connected. Check your internet connection."; }
        if (!ct.IsCancellationRequested) KeyState.Text = result;
    }

    void FromChanged(object sender, SelectionChangedEventArgs e) => LookFor.IsEnabled = !(From.SelectedItem is Language);

    void ShowLookFor() => LookFor.Content = _lookFor.Count == 0 ? "Any language" : string.Join(", ", _lookFor.Select(c => Languages.Find(c)!.Name));

    /// <summary>Languages already chosen or used come first.</summary>
    void ChooseLookFor(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = LookFor, Placement = PlacementMode.Bottom, MaxHeight = 420 };
        var any = new MenuItem { Header = "Any language", IsCheckable = true, IsChecked = _lookFor.Count == 0 };
        any.Click += (_, _) => { _lookFor.Clear(); ShowLookFor(); };
        menu.Items.Add(any);
        menu.Items.Add(new Separator());
        var first = TrayMenu.Usual(_lookFor.Concat(_settings.RecentLanguages), Languages.Readable).ToArray();
        foreach (var language in first.Concat(Languages.Readable.Except(first)))
        {
            var item = new MenuItem { Header = language.Name, IsCheckable = true, IsChecked = _lookFor.Contains(language.Code), StaysOpenOnClick = true };
            item.Click += (_, _) =>
            {
                if (item.IsChecked) _lookFor.Add(language.Code);
                else _lookFor.Remove(language.Code);
                any.IsChecked = _lookFor.Count == 0;
                ShowLookFor();
            };
            menu.Items.Add(item);
        }
        menu.IsOpen = true;
    }
}
