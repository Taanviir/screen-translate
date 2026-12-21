using System.Diagnostics;

namespace ScreenTranslate;

/// <summary>
/// Watches one area of the screen until stopped. It reads only what changed, and drops a patch as soon as the pixels under it move.
/// Everything here runs on the UI thread except the capture, the OCR and the translation calls.
/// </summary>
public sealed class LiveSession
{
    static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(150), Settle = TimeSpan.FromMilliseconds(250), Quiet = TimeSpan.FromSeconds(1), LongestWait = TimeSpan.FromMilliseconds(800);

    /// <summary>An area that keeps changing without ever needing translation rests for this many times as long as reading it took.</summary>
    const int RestFactor = 10, DullReadsBeforeRest = 3;
    static readonly TimeSpan LongestRest = TimeSpan.FromSeconds(4), Forget = TimeSpan.FromSeconds(10), UsefulFor = TimeSpan.FromSeconds(60), Recent = TimeSpan.FromSeconds(3);

    const int MergeWithin = 48;

    sealed record Pending(Box Box, List<Box> Tiles, TimeSpan First, TimeSpan Last);
    sealed record History(int DullReads, TimeSpan ReadAt, TimeSpan RestUntil, TimeSpan UsefulUntil);

    sealed class Item(TextBlock block, Patch patch)
    {
        public readonly TextBlock Block = block;
        public Patch Patch = patch;
        public bool Translated;
        /// <summary>The same text was found again after the picture behind it changed, as with subtitles. Only a new reading may remove it.</summary>
        public bool Steady;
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
    readonly List<(TextBlock Block, TimeSpan At)> _justRemoved = [];
    readonly Dictionary<Box, History> _tiles = [];
    readonly Stopwatch _clock = Stopwatch.StartNew();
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
        var previous = await Task.Run(() => Native.Capture(_area), ct);
        await ReadAsync(previous, new Box(0, 0, _area.W, _area.H), ready, ct);
        List<Pending> dirty = [];
        while (true)
        {
            await Task.Delay(Poll, ct);
            var frame = await Task.Run(() => Native.Capture(_area), ct);
            var before = previous;
            var changed = await Task.Run(() => frame.ChangedTiles(before), ct);
            previous = frame;
            var now = _clock.Elapsed;
            if (changed.Count > 0)
            {
                dirty = Join(dirty, changed, now);
                _justRemoved.RemoveAll(r => now - r.At > Recent);
                var gone = _items.Where(i => !i.Steady && changed.Any(i.Block.Box.Intersects) && frame.Differs(before, Core(i.Block))).ToList();
                _justRemoved.AddRange(gone.Select(i => (i.Block, now)));
                Remove(gone);
            }
            var due = dirty.Where(p => (now - p.Last >= Settle || now - p.First >= LongestWait) && (now - p.Last >= Quiet || p.Tiles.Any(t => !IsResting(t, now)))).ToList();
            dirty = dirty.Except(due).ToList();
            foreach (var area in due)
            {
                var started = _clock.Elapsed;
                var found = await ReadAsync(frame, area.Box, ready, ct);
                Remember(area.Tiles, found, _clock.Elapsed - started);
            }
        }
    }

    static List<Pending> Join(List<Pending> dirty, List<Box> changed, TimeSpan now) =>
        Box.Merge(dirty.Select(p => p.Box).Concat(changed), MergeWithin).Select(box =>
        {
            var old = dirty.Where(p => p.Box.Intersects(box)).ToList();
            var tiles = changed.Where(box.Intersects).ToList();
            return new Pending(box, old.SelectMany(p => p.Tiles).Union(tiles).ToList(),
                old.Select(p => p.First).Append(now).Min(), tiles.Count > 0 ? now : old.Max(p => p.Last));
        }).ToList();

    /// <summary>The block without its margins, which can reach into the lines around it.</summary>
    static Box Core(TextBlock b)
    {
        int by = (int)Math.Min(b.LineHeight / 5, (Math.Min(b.Box.W, b.Box.H) - 1) / 2);
        return new Box(b.Box.X + by, b.Box.Y + by, b.Box.W - 2 * by, b.Box.H - 2 * by);
    }

    static bool IsSame(TextBlock a, TextBlock b)
    {
        double near = a.LineHeight / 3;
        return a.Text == b.Text && Math.Abs(a.Box.X - b.Box.X) <= near && Math.Abs(a.Box.Y - b.Box.Y) <= near
            && Math.Abs(a.Box.Right - b.Box.Right) <= near && Math.Abs(a.Box.Bottom - b.Box.Bottom) <= near;
    }

    bool IsResting(Box tile, TimeSpan now) => _tiles.TryGetValue(tile, out var h) && now < h.RestUntil;

    void Remember(List<Box> tiles, List<TextBlock> found, TimeSpan took)
    {
        var now = _clock.Elapsed;
        var rest = took * RestFactor;
        if (rest > LongestRest) rest = LongestRest;
        foreach (var tile in tiles)
        {
            var before = _tiles.GetValueOrDefault(tile);
            if (found.Any(b => b.Box.Intersects(tile)))
                _tiles[tile] = new History(0, now, TimeSpan.Zero, now + UsefulFor);
            else if (before == null || now >= before.UsefulUntil)
            {
                int dull = before != null && now - before.ReadAt < Forget ? before.DullReads + 1 : 1;
                _tiles[tile] = new History(dull, now, dull >= DullReadsBeforeRest ? now + rest : TimeSpan.Zero, TimeSpan.Zero);
            }
        }
    }

    /// <returns>The text in the area that needs translating.</returns>
    async Task<List<TextBlock>> ReadAsync(Frame frame, Box area, Task ready, CancellationToken ct)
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
        var kept = replaced.Where(i => blocks.Any(b => IsSame(b, i.Block))).ToList();
        Remove(replaced.Except(kept).ToList());

        var all = _items.Select(i => i.Block).Concat(blocks).ToList();
        foreach (var block in blocks.Where(b => !kept.Any(k => IsSame(b, k.Block))))
        {
            var (back, fore) = Patches.ColoursOf(frame, block.Box);
            var item = new Item(block, new Patch("", block.Box, Patches.RoomFor(block, all, frame.W, frame.H), block.LineHeight, block.Lines, back, fore)) { Steady = _justRemoved.Any(r => IsSame(r.Block, block)) };
            _items.Add(item);
            _ = TranslateAsync(item, ready);
        }
        UpdateStatus(ready);
        return blocks;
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
