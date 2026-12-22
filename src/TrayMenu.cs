using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace ScreenTranslate;

/// <summary>Pieces of the tray menu. WPF draws it, because Windows Forms menus ignore the Windows 11 style and dark mode.</summary>
static class TrayMenu
{
    static readonly string[] Common = ["en", "zh", "ar"];

    public static MenuItem Item(string text, Action pick, Hotkey? shortcut = null, bool isChecked = false)
    {
        var item = new MenuItem { Header = text, InputGestureText = shortcut?.ToString() ?? "", IsCheckable = isChecked, IsChecked = isChecked };
        item.Click += (_, _) => pick();
        return item;
    }

    /// <summary>Offers the languages in use and a few common ones. The full list is in the settings.</summary>
    public static MenuItem LanguageList(string text, Language? current, Language[] all, List<string> recent, bool canDetect, Action<Language?> pick, Action openSettings)
    {
        var menu = new MenuItem { Header = text };
        if (canDetect)
        {
            menu.Items.Add(Item(SettingsWindow.AnyLanguage, () => pick(null), isChecked: current == null));
            menu.Items.Add(new Separator());
        }
        var offered = recent.Concat(Common).Select(Languages.Find).Append(current).OfType<Language>().Where(all.Contains).Distinct();
        foreach (var language in offered.OrderBy(l => l.Name, StringComparer.Ordinal))
            menu.Items.Add(Item(language.Name, () => pick(language), isChecked: language == current));
        menu.Items.Add(new Separator());
        menu.Items.Add(Item("More languages…", openSettings));
        return menu;
    }

    /// <param name="owner">A window of this app. It takes the focus first, or a click elsewhere would not close the menu.</param>
    public static void Show(ContextMenu menu, nint owner)
    {
        Native.Focus(owner);
        menu.Placement = PlacementMode.MousePoint;
        menu.IsOpen = true;
    }
}
