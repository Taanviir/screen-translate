using System.Diagnostics;

namespace ScreenTranslate;

/// <summary>
/// Watches one area of the screen until stopped. It reads only what changed, and drops a patch as soon as the pixels under it move.
/// Everything here runs on the UI thread except the capture, the OCR and the translation calls.
/// </summary>
public sealed class LiveSession
{
    static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(150), Settle = TimeSpan.FromMilliseconds(250), LongestWait = TimeSpan.FromMilliseconds(1200);

    const int MergeWithin = 48;

    sealed class Item(TextBlock block, Patch patch)
    {
        public readonly TextBlock Block = block;
        public Patch Patch = patch;
        public bool Translated;
        public readonly CancellationTokenSource Cancel = new();
    }

    readonly Box _area;
    readonly bool _border;
    readonly Ocr _ocr;
    readonly ITranslator _translator;
    readonly Language? _from;
    readonly Language _to;
    readonly LanguageFilter _filter;
    readonly Dictionary<string, string> _cache;
    readonly SemaphoreSlim _slots;
    readonly CancellationTokenSource _stop = new();
    readonly OverlayWindow _overlay;
    readonly List<Item> _items = [];
    string? _status, _error;

    public LiveSession(Box area, bool border, Ocr ocr, ITranslator translator, Settings settings, Dictionary<string, string> cache)
    {
        (_area, _border, _ocr, _translator, _cache) = (area, border, ocr, translator, cache);
        (_from, _to) = (settings.Source, settings.Target);
        _filter = new LanguageFilter(_from, _to);
        _slots = new SemaphoreSlim(translator.Parallelism);
        _overlay = new OverlayWindow(area);
    }

    public void Stop()
    {
        _stop.Cancel();
        _overlay.Hide();
    }

    public async Task RunAsync()
    {
        var ready = Task.CompletedTask;
        try
        {
            _overlay.Show();
            SetStatus("Reading the screen…");
            ready = Task.Run(() => _translator.PrepareAsync(_stop.Token));
            await WatchAsync(ready);
        }
        catch (OperationCanceledException) { }
        finally
        {
            _stop.Cancel();
            _overlay.Close();
            await ready.ContinueWith(_ => { }, TaskScheduler.Default);
        }
    }

    async Task WatchAsync(Task ready)
    {
        var ct = _stop.Token;
        Frame? previous = null;
        List<Box> dirty = [new Box(0, 0, _area.W, _area.H)];
        var sinceChange = Stopwatch.StartNew();
        var sinceDirty = Stopwatch.StartNew();
        while (true)
        {
            var frame = await Task.Run(() => Native.Capture(_area), ct);
            if (previous != null)
            {
                var changed = await Task.Run(() => frame.ChangedTiles(previous), ct);
                if (changed.Count > 0)
                {
                    if (dirty.Count == 0) sinceDirty.Restart();
                    sinceChange.Restart();
                    dirty = Box.Merge(dirty.Concat(changed), MergeWithin);
                    Remove(_items.Where(i => changed.Any(i.Block.Box.Intersects)).ToList());
                }
            }
            bool first = previous == null;
            previous = frame;
            if (dirty.Count > 0 && (first || sinceChange.Elapsed >= Settle || sinceDirty.Elapsed >= LongestWait))
            {
                var areas = dirty;
                dirty = [];
                foreach (var area in areas) await ReadAsync(frame, area, ready, ct);
            }
            await Task.Delay(Poll, ct);
        }
    }

    async Task ReadAsync(Frame frame, Box area, Task ready, CancellationToken ct)
    {
        area = area.Grow(24, frame.W, frame.H);
        for (bool grew = true; grew;)
        {
            var wider = _items.Where(i => i.Block.Box.Intersects(area)).Aggregate(area, (a, i) => a.Union(i.Block.Box));
            grew = wider != area;
            area = wider;
        }

        var blocks = await Task.Run(() => Layout.Group(_ocr.Read(frame.Crop(area), _from?.Pack, ct))
            .Select(b => b with { Box = b.Box.Offset(area.X, area.Y) })
            .Where(b => _filter.NeedsTranslation(b.Text)).ToList(), ct);

        var replaced = _items.Where(i => i.Block.Box.Intersects(area)).ToList();
        var kept = replaced.Where(i => blocks.Contains(i.Block)).ToList();
        Remove(replaced.Except(kept).ToList());

        var all = _items.Select(i => i.Block).Concat(blocks).ToList();
        foreach (var block in blocks.Where(b => kept.All(k => k.Block != b)))
        {
            var (back, fore) = Patches.ColoursOf(frame, block.Box);
            var item = new Item(block, new Patch("", block.Box, Patches.RoomFor(block, all, frame.W, frame.H), block.LineHeight, block.Lines, back, fore));
            _items.Add(item);
            _ = TranslateAsync(item, ready);
        }
        UpdateStatus(ready);
    }

    async Task TranslateAsync(Item item, Task ready)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, item.Cancel.Token);
        try
        {
            if (!_cache.TryGetValue(item.Block.Text, out var text))
            {
                await ready.WaitAsync(linked.Token);
                await _slots.WaitAsync(linked.Token);
                try { text = await _translator.TranslateAsync(item.Block.Text, _from, _to, linked.Token); }
                finally { _slots.Release(); }
                _cache[item.Block.Text] = text;
            }
            item.Patch = item.Patch with { Text = text };
            _error = null;
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested) { return; }
        catch (Exception e)
        {
            ErrorLog.Write("translate", e);
            _error = e is OperationCanceledException ? "The translation timed out." : e.Message;
        }
        item.Translated = true;
        UpdateStatus(ready);
    }

    void Remove(List<Item> items)
    {
        if (items.Count == 0) return;
        foreach (var item in items)
        {
            item.Cancel.Cancel();
            _items.Remove(item);
        }
        Redraw();
    }

    void UpdateStatus(Task ready) => SetStatus(_error
        ?? (_items.All(i => i.Translated) ? null : ready.IsCompleted ? "Translating…" : "Loading the translator…"));

    void SetStatus(string? status)
    {
        _status = status;
        Redraw();
    }

    void Redraw()
    {
        if (_stop.IsCancellationRequested) return;
        var visible = _items.Where(i => i.Patch.Text.Length > 0 && !i.Patch.Text.Equals(i.Block.Text, StringComparison.OrdinalIgnoreCase));
        _overlay.View.Show(visible.Select(i => i.Patch).ToList(), _status, _to.IsRightToLeft, _border);
    }
}
