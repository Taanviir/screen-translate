using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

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

    /// <summary>The languages in use and a few common ones.</summary>
    public static IEnumerable<Language> Usual(IEnumerable<string?> used, Language[] all) =>
        used.Concat(Common).Select(Languages.Find).OfType<Language>().Where(all.Contains).Distinct();

    /// <summary>Offers the languages in use and a few common ones. The full list is in the settings.</summary>
    public static MenuItem LanguageList(string text, Language? current, Language[] all, List<string> recent, bool canDetect, Action<Language?> pick, Action openSettings)
    {
        var menu = new MenuItem { Header = text };
        menu.SubmenuOpened += (_, _) => StopSliding(menu, "SubmenuBorder");
        if (canDetect)
        {
            menu.Items.Add(Item(SettingsWindow.AnyLanguage, () => pick(null), isChecked: current == null));
            menu.Items.Add(new Separator());
        }
        foreach (var language in Usual(recent.Append(current?.Code), all).OrderBy(l => l.Name, StringComparer.Ordinal))
            menu.Items.Add(Item(language.Name, () => pick(language), isChecked: language == current));
        menu.Items.Add(new Separator());
        menu.Items.Add(Item("More languages…", openSettings));
        return menu;
    }

    /// <summary>Loads the menu's styles early. Otherwise the first right-click waits for them.</summary>
    public static void Prepare(ContextMenu menu) => menu.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));

    /// <summary>The Windows 11 style drops every menu in from above, which looks wrong when it opens upwards from the taskbar.</summary>
    static void StopSliding(Control menu, string border)
    {
        if (menu.Template.FindName(border, menu) is Border moving) moving.RenderTransform = Transform.Identity;
    }

    /// <param name="owner">A window of this app. It takes the focus first, or a click elsewhere would not close the menu.</param>
    public static void Show(ContextMenu menu, nint owner)
    {
        Native.Focus(owner);
        menu.Opened += (_, _) => StopSliding(menu, "Border");
        menu.Placement = PlacementMode.MousePoint;
        menu.IsOpen = true;
    }
}
