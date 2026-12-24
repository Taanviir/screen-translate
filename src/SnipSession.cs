namespace ScreenTranslate;

/// <summary>
/// Translates the chosen area of a frozen screen and shows the result until it is dismissed.
/// Everything here runs on the UI thread except the OCR and the translation calls.
/// </summary>
public sealed class SnipSession
{
    /// <summary>The most texts DeepL takes in one request.</summary>
    const int LargestPage = 50;

    sealed class Item(TextBlock block)
    {
        public readonly TextBlock Block = block;
        public Patch Patch = new("", block.Box, block.Box, block.Box, block.LineHeight, block.Lines, default, default, Anchor.Left);
        public bool Translated;
    }

    readonly Box _area;
    readonly Frame _picture;
    readonly EarlyReading _early;
    readonly RegionPicker _window;
    readonly ITranslator _translator;
    readonly Language? _from;
    readonly Language _to;
    readonly LanguageFilter _filter;
    readonly TranslationMemory _memory;
    readonly string _scope;
    readonly List<List<Item>> _waiting = [];
    readonly CancellationTokenSource _stop = new();
    readonly TaskCompletionSource _closing = new();
    readonly List<Item> _items = [];
    int _running;
    List<Box> _lines = [], _unread = [];
    Note? _status;
    string? _error, _notice, _problem;
    bool _isReading = true;

    /// <param name="area">The chosen area, in screen coordinates.</param>
    /// <param name="picture">What the frozen screen shows there.</param>
    /// <param name="window">Shows the frozen screen, and then the translation on it.</param>
    public SnipSession(Box area, Frame picture, EarlyReading early, RegionPicker window, ITranslator translator, Settings settings, TranslationMemory memory)
    {
        (_area, _picture, _early, _window, _translator, _memory) = (area, picture, early, window, translator, memory);
        _scope = TranslationMemory.ScopeOf(settings);
        (_from, _to) = (settings.Source, settings.Target);
        _filter = LanguageFilter.For(settings);
        window.Bar.NameShortcuts(settings.CopyHotkey, settings.PeekHotkey);
        window.Bar.Copying += () => Copy(all: true);
        window.Bar.ShowingOriginal += _ => ShowOriginal(false);
        window.Bar.Closing += () => _closing.TrySetResult();
    }

    public void Stop()
    {
        _stop.Cancel();
        _window.Hide();
    }

    /// <param name="held">Whether the shortcut for it is down. Otherwise the button decides.</param>
    public void ShowOriginal(bool held) => _window.View.Visibility = held || _window.Bar.IsOriginalShown ? System.Windows.Visibility.Hidden : System.Windows.Visibility.Visible;

    /// <summary>Copies the translation under the mouse, or all of them from top to bottom when the mouse is not on one.</summary>
    public void Copy(bool all = false)
    {
        if (TextToCopy(all) is not { Length: > 0 } text) return;
        try
        {
            System.Windows.Forms.Clipboard.SetDataObject(text, copy: true, retryTimes: 5, retryDelay: 50);
            if (_window.Bar.IsVisible) _window.Bar.ConfirmCopy();
            else Notify("Copied");
        }
        catch (System.Runtime.InteropServices.ExternalException) { Notify("Another app is using the clipboard. Try again."); }
    }

    string TextToCopy(bool all)
    {
        var (x, y) = Native.Cursor();
        var shown = Layout.InReadingOrder(_items.Where(IsShown), i => i.Block);
        var under = shown.Where(i => !all && i.Block.Box.DistanceTo(x - _area.X, y - _area.Y) == 0).ToList();
        return string.Join(Environment.NewLine, (under.Count > 0 ? under : shown).Select(i => i.Patch.Text));
    }

    async void Notify(string notice, int milliseconds = 1500)
    {
        _notice = notice;
        Redraw();
        await Task.Delay(milliseconds);
        if (_notice != notice) return;
        _notice = null;
        Redraw();
    }

    public async Task RunAsync()
    {
        var ready = Task.CompletedTask;
        try
        {
            SetStatus("Reading…");
            ready = Task.Run(() => _translator.PrepareAsync(_stop.Token));
            var dismissed = DismissedAsync();
            var reading = ReadAsync(ready);
            if (await Task.WhenAny(reading, dismissed) == reading) await reading;
            await dismissed;
        }
        catch (OperationCanceledException) { }
        finally
        {
            _stop.Cancel();
            _window.Close();
            await ready.ContinueWith(_ => { }, TaskScheduler.Default);
        }
    }

    /// <summary>
    /// Waits for Esc, the button or a click beside the snip. A click on it only counts once there is nothing more to come and nothing to read. Losing the focus does not count, because other apps take it at any time.
    /// </summary>
    async Task DismissedAsync()
    {
        // The first call only forgets the click that drew the area.
        Native.Pressed();
        while (!_closing.Task.IsCompleted)
        {
            await Task.WhenAny(_closing.Task, Task.Delay(50, _stop.Token));
            _stop.Token.ThrowIfCancellationRequested();
            var (escape, mouse) = Native.Pressed();
            if (escape || mouse && Closes(Native.Cursor())) return;
        }
    }

    bool Closes((int X, int Y) click) => _status is { Busy: false } || !_window.IsOnSnip(click.X, click.Y);

    async Task ReadAsync(Task ready)
    {
        _lines = await _early.LinesAsync(_area, _stop.Token);
        _unread = [.. _lines];
        Redraw();
        await foreach (var read in _early.ReadAsync(_area, _stop.Token))
        {
            var blocks = await Task.Run(() => read.Where(b => _filter.NeedsTranslation(b.Text)).ToList(), _stop.Token);
            _unread.RemoveAll(l => read.Any(b => b.Box.Intersects(l)));
            Add(blocks, ready);
        }
        _isReading = false;
        _unread.Clear();
        UpdateStatus(ready);
    }

    void Add(List<TextBlock> blocks, Task ready)
    {
        var added = blocks.Select(b => new Item(b)).ToList();
        _items.AddRange(added);
        var unknown = added.Where(i => !ShowKnown(i));
        _waiting.AddRange(_translator.TakesWholePages ? unknown.Chunk(LargestPage).Select(c => c.ToList()) : Layout.Batch(unknown, i => i.Block));
        _ = StartWaitingAsync(ready);

        // The translator already has the text while this works out how to draw it.
        Parallel.ForEach(added, item => item.Patch = Patches.Of(item.Patch.Text, _picture, item.Block, _lines));
        UpdateStatus(ready);
    }

    bool ShowKnown(Item item)
    {
        if (_memory.Find(_scope, item.Block.Text) is not { } text) return false;
        item.Patch = item.Patch with { Text = Tidy(item.Block.Text, text) };
        return item.Translated = true;
    }

    /// <summary>Chinese and Arabic have no capitals, so the services often return a label such as "send" without one.</summary>
    static string Tidy(string original, string text) =>
        text.Length > 0 && !original.Any(c => char.IsUpper(c) || char.IsLower(c)) ? char.ToUpper(text[0]) + text[1..] : text;

    /// <summary>Fills the translator's free places, starting with the text nearest the mouse.</summary>
    async Task StartWaitingAsync(Task ready)
    {
        try { await ready; }
        catch (Exception e)
        {
            if (_stop.IsCancellationRequested) return;
            Fail(e, _waiting.SelectMany(items => items));
            _waiting.Clear();
            UpdateStatus(ready);
            return;
        }
        var (x, y) = Native.Cursor();
        while (!_stop.IsCancellationRequested && _running < _translator.Parallelism && _waiting.Count > 0)
        {
            var next = _waiting.MinBy(items => items.Min(i => i.Block.Box.DistanceTo(x - _area.X, y - _area.Y)))!;
            _waiting.Remove(next);
            var wanted = next.Where(i => !ShowKnown(i)).ToList();
            if (wanted.Count > 0) _ = TranslateAsync(wanted, ready);
            else UpdateStatus(ready);
        }
    }

    async Task TranslateAsync(List<Item> items, Task ready)
    {
        _running++;
        try
        {
            // Tables repeat the same words on every row.
            var different = items.Select(i => i.Block.Text).Distinct().ToList();
            var translated = different.Zip(await _translator.TranslateAsync(different, _from, _to, _stop.Token)).ToDictionary(t => t.First, t => t.Second);
            _stop.Token.ThrowIfCancellationRequested();
            foreach (var (original, text) in translated) _memory.Keep(_scope, original, text, lasting: _translator.Problem == null);
            foreach (var item in items)
            {
                item.Patch = item.Patch with { Text = Tidy(item.Block.Text, translated[item.Block.Text]) };
                item.Translated = true;
            }
            _error = null;
            if (_translator.Problem != _problem)
            {
                _problem = _translator.Problem;
                if (_problem != null) Notify($"{_problem} Translating on this PC instead.", 6000);
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        catch (Exception e) { Fail(e, items); }
        finally { _running--; }
        if (_stop.IsCancellationRequested) return;
        UpdateStatus(ready);
        await StartWaitingAsync(ready);
    }

    void Fail(Exception e, IEnumerable<Item> items)
    {
        ErrorLog.Write("translate", e);
        _error = e is OperationCanceledException ? "The translation timed out." : e.Message;
        foreach (var item in items) item.Translated = true;
    }

    void UpdateStatus(Task ready)
    {
        int left = _items.Count(i => !i.Translated);
        if (_error != null) SetStatus(_error, busy: false);
        else if (left > 0) SetStatus(!ready.IsCompleted ? "Loading the translator…" : left == 1 ? "Translating 1 text…" : $"Translating {left} texts…");
        else if (_isReading) SetStatus("Reading…");
        else if (!_items.Any(IsShown)) SetStatus("Nothing to translate here", busy: false);
        else SetStatus(null);
    }

    void SetStatus(string? status, bool busy = true)
    {
        _status = status == null ? null : new Note(status, busy);
        Redraw();
    }

    void Redraw()
    {
        if (_stop.IsCancellationRequested) return;
        var waiting = _unread.Concat(_items.Where(i => !i.Translated).Select(i => i.Block.Box)).ToList();
        _window.View.Show(_items.Where(IsShown).Select(i => i.Patch).ToList(), waiting, _notice != null ? new Note(_notice, false) : _status, _to.IsRightToLeft);
        _window.ShowBar(_notice == null && _status == null);
    }

    static bool IsShown(Item i) => i.Patch.Text.Length > 0 && !i.Patch.Text.Equals(i.Block.Text, StringComparison.OrdinalIgnoreCase);
}
