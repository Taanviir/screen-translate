using System.Collections.Concurrent;
using System.Windows.Automation;
using Rect = System.Windows.Rect;

namespace ScreenTranslate;

/// <summary>The menus, buttons and lists of ordinary Windows apps, asked once for each picture of the screen.</summary>
public sealed class Labels
{
    /// <summary>A menu closes as soon as another window opens, so it is asked first, with a short wait.</summary>
    static readonly TimeSpan MenuPatience = TimeSpan.FromMilliseconds(150);
    const string MenuClass = "#32768";

    /// <summary>How wide text can be for its height and number of characters. The name of a button is not always what it shows.</summary>
    const double Narrowest = 0.6, Widest = 1.7;

    static readonly Condition Shown = new AndCondition(
        new PropertyCondition(AutomationElement.IsOffscreenProperty, false),
        new OrCondition(new[]
        {
            ControlType.Text, ControlType.Button, ControlType.MenuItem, ControlType.ListItem, ControlType.TreeItem, ControlType.TabItem, ControlType.CheckBox,
            ControlType.RadioButton, ControlType.Hyperlink, ControlType.HeaderItem, ControlType.DataItem, ControlType.SplitButton, ControlType.Group, ControlType.Edit,
        }.Select(t => new PropertyCondition(AutomationElement.ControlTypeProperty, t)).ToArray()));

    readonly record struct Label(string Text, Rect Area);

    readonly ConcurrentDictionary<nint, Lazy<Label[]>> _byWindow = new();

    public Labels(IEnumerable<AppWindow> windows)
    {
        var menus = windows.Where(w => Native.ClassOf(w.Handle) == MenuClass).Select(w => Task.Run(() => Of(w.Handle))).ToArray();
        if (menus.Length > 0) Task.WaitAll(menus, MenuPatience);
    }

    Label[] Of(nint window) => _byWindow.GetOrAdd(window, w => new(() => ScreenText.IsBrowser(Native.ClassOf(w)) ? [] : Collect(w))).Value;

    static Label[] Collect(nint window)
    {
        try
        {
            var request = new CacheRequest { AutomationElementMode = AutomationElementMode.None };
            request.Add(AutomationElement.NameProperty);
            request.Add(AutomationElement.BoundingRectangleProperty);
            request.Add(AutomationElement.ControlTypeProperty);
            request.Add(ValuePattern.ValueProperty);
            var root = AutomationElement.FromHandle(window);
            using (request.Activate())
                return root.FindAll(TreeScope.Descendants, Shown).Cast<AutomationElement>()
                    .Select(e => new Label(ScreenText.Tidy(TextOf(e)), e.Cached.BoundingRectangle)).Where(l => l.Text.Any(char.IsLetterOrDigit) && !l.Area.IsEmpty).ToArray();
        }
        catch (Exception e) when (ScreenText.IsRefusal(e)) { return []; }
    }

    /// <summary>The name of a box to type in says what belongs there. File Explorer uses such boxes for every column.</summary>
    static string TextOf(AutomationElement element) =>
        element.Cached.ControlType == ControlType.Edit ? element.GetCachedPropertyValue(ValuePattern.ValueProperty) as string ?? "" : element.Cached.Name;

    /// <param name="line">Where the text is on the screen.</param>
    /// <returns>The label shown there, from the smallest element that holds it.</returns>
    public (string Text, Rect Area)? At(nint window, Box line)
    {
        var here = Of(window).Where(l => ScreenText.Holds(l.Area, line)).ToList();
        // Anything this narrow is probably an icon, and its name is not on the screen.
        if (here.Count == 0 || line.W < line.H * 1.3) return null;
        var smallest = here.MinBy(l => l.Area.Width * l.Area.Height);
        return IsAsWideAs(smallest.Text, smallest.Area, line) ? (smallest.Text, smallest.Area) : null;
    }

    static bool IsAsWideAs(string text, Rect area, Box line)
    {
        const double Ideograph = 0.75, Letter = 0.38;
        double expected = text.Sum(c => c >= '\u2E80' ? Ideograph : Letter) * line.H;
        // Text in several lines is checked by its paragraph, not by one of them.
        return area.Height > line.H * 1.5 || line.W >= expected * Narrowest && line.W <= expected * Widest;
    }
}
