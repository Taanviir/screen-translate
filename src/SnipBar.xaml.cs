using System.Windows;
using System.Windows.Controls;

namespace ScreenTranslate;

/// <summary>The buttons beside a finished snip.</summary>
public partial class SnipBar : UserControl
{
    static readonly TimeSpan Confirmation = TimeSpan.FromSeconds(1.5);
    int _copies;

    public event Action? Copying, Closing;
    public event Action<bool>? ShowingOriginal;

    public SnipBar() => InitializeComponent();

    public bool IsOriginalShown => OriginalButton.IsChecked == true;

    public void NameShortcuts(Hotkey copy, Hotkey original) =>
        (CopyButton.ToolTip, OriginalButton.ToolTip) = ($"{copy}", $"Hold {original}");

    public async void ConfirmCopy()
    {
        int copy = ++_copies;
        ShowCopied(true);
        await Task.Delay(Confirmation);
        if (copy == _copies) ShowCopied(false);
    }

    void ShowCopied(bool done) =>
        (CopyText.Visibility, CopiedText.Visibility) = done ? (Visibility.Hidden, Visibility.Visible) : (Visibility.Visible, Visibility.Hidden);

    void CopyClicked(object sender, RoutedEventArgs e) => Copying?.Invoke();
    void OriginalClicked(object sender, RoutedEventArgs e) => ShowingOriginal?.Invoke(IsOriginalShown);
    void CloseClicked(object sender, RoutedEventArgs e) => Closing?.Invoke();
}
