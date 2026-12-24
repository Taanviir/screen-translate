using System.Diagnostics;

namespace ScreenTranslate;

/// <summary>
/// Watches one area of the screen until stopped, or translates a still picture of it once. It reads only what changed, and drops a patch as soon as the pixels under it move.
/// Everything here runs on the UI thread except the capture, the OCR and the translation calls.
/// </summary>
public sealed class LiveSession
{
    static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(150), Settle = TimeSpan.FromMilliseconds(250), Quiet = TimeSpan.FromSeconds(1), LongestWait = TimeSpan.FromMilliseconds(800);

    /// <summary>An area that keeps changing without ever needing translation rests for this many times as long as reading it took.</summary>
    const int RestFactor = 10, DullReadsBeforeRest = 3;
    static readonly TimeSpan LongestRest = TimeSpan.FromSeconds(4), Forget = TimeSpan.FromSeconds(10), UsefulFor = TimeSpan.FromSeconds(60);

    /// <summary>Moving pictures with text on them, such as subtitled video, are read this many times slower than they could be.</summary>
    const int Breather = 4;

    const int MergeWithin = 48;

    /// <summary>The most texts DeepL takes in one request.</summary>
    const int LargestPage = 50;

    sealed record Pending(Box Box, List<Box> Tiles, TimeSpan First, TimeSpan Last);
    sealed record History(int DullReads, TimeSpan ReadAt, TimeSpan RestUntil, TimeSpan UsefulUntil, TimeSpan Took);

    sealed class Item(TextBlock block, Patch patch, bool[]? ink)
    {
        public readonly TextBlock Block = block;
        public readonly bool[]? Ink = ink;
        public Patch Patch = patch;
        public bool Translated, Gone;
    }

    sealed record Job(List<Item> Items, CancellationTokenSource Cancel);

    public Box Area => _area;
    public bool Border => _border;

    public bool IsSnip => _still != null;

    readonly Box _area;
    readonly Frame? _still;
    readonly bool _border;
    readonly Ocr _ocr;
    readonly ITranslator _translator;
    readonly Language? _from;
    readonly string[]? _packs;
    readonly Language _to;
    readonly LanguageFilter _filter;
    readonly Dictionary<string, string> _cache;
    readonly List<Job> _waiting = [], _running = [];
    readonly CancellationTokenSource _stop = new();
    readonly OverlayWindow _overlay;
    readonly List<Item> _items = [];
    readonly Dictionary<Box, History> _tiles = [];
    readonly Stopwatch _clock = Stopwatch.StartNew();
    string? _status, _error, _notice, _problem;
    TaskCompletionSource? _paused;

    public LiveSession(Box area, bool border, Ocr ocr, ITranslator translator, Settings settings, Dictionary<string, string> cache, Frame? still = null)
    {
        (_area, _border, _ocr, _translator, _cache, _still) = (area, border, ocr, translator, cache, still);
        (_from, _to, _packs) = (settings.Source, settings.Target, settings.Packs);
        _filter = new LanguageFilter(settings.PossibleSources, _to);
        _overlay = new OverlayWindow(area, still);
    }

    public void Stop()
    {
        _stop.Cancel();
        _overlay.Hide();
    }

    public bool IsPaused => _paused != null;

    /// <summary>Leaves the translations where they are and stops looking at the screen.</summary>
    public void TogglePause()
    {
        var paused = _paused;
        _paused = paused == null ? new TaskCompletionSource() : null;
        paused?.SetResult();
        Notify(IsPaused ? "Paused" : "Translating again");
    }

    /// <summary>Hides the translations while the original is wanted.</summary>
    public void Peek(bool original) => _overlay.View.Visibility = original ? System.Windows.Visibility.Hidden : System.Windows.Visibility.Visible;

    /// <summary>The translation under the mouse, or all of them from top to bottom when the mouse is not on one.</summary>
    public string TextToCopy()
    {
        var (x, y) = Native.Cursor();
        var shown = Layout.InReadingOrder(_items.Where(IsShown), i => i.Block);
        var under = shown.Where(i => i.Block.Box.DistanceTo(x - _area.X, y - _area.Y) == 0).ToList();
        return string.Join(Environment.NewLine, (under.Count > 0 ? under : shown).Select(i => i.Patch.Text));
    }

    public async void Notify(string notice, int milliseconds = 1500)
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
            _overlay.Show();
            SetStatus("Reading the screen…");
            ready = Task.Run(() => _translator.PrepareAsync(_stop.Token));
            await (_still != null ? ReadOnceAsync(_still, ready) : WatchAsync(ready));
        }
        catch (OperationCanceledException) { }
        finally
        {
            _stop.Cancel();
            _overlay.Close();
            await ready.ContinueWith(_ => { }, TaskScheduler.Default);
        }
    }

    async Task ReadOnceAsync(Frame still, Task ready)
    {
        var dismissed = DismissedAsync();
        var reading = ReadAsync(still, new Box(0, 0, _area.W, _area.H), ready, _stop.Token);
        if (await Task.WhenAny(reading, dismissed) == reading && (await reading).Count == 0) SetStatus("Nothing to translate here.");
        await dismissed;
        Stop();
    }

    /// <summary>Waits for Esc or a click anywhere. Losing the focus does not count, because other apps take it at any time.</summary>
    async Task DismissedAsync()
    {
        // The first call only forgets the click that drew the area.
        Native.WasDismissPressed();
        do await Task.Delay(50, _stop.Token);
        while (!Native.WasDismissPressed());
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
            if (_paused != null) await _paused.Task.WaitAsync(ct);
            var frame = await Task.Run(() => Native.Capture(_area), ct);
            var before = previous;
            var changed = await Task.Run(() => frame.ChangedTiles(before), ct);
            previous = frame;
            var now = _clock.Elapsed;
            if (changed.Count > 0)
            {
                dirty = Join(dirty, changed, now);
                Remove(_items.Where(i => changed.Any(i.Block.Box.Intersects) && frame.Differs(before, Core(i.Block))
                    && !(i.Ink != null && Patches.IsInkThere(frame, Core(i.Block), i.Patch.Foreground, i.Ink))).ToList());
            }
            var due = dirty.Where(p => (now - p.Last >= Settle || now - p.First >= LongestWaitFor(p, now)) && (now - p.Last >= Quiet || p.Tiles.Any(t => !IsResting(t, now)))).ToList();
            dirty = dirty.Except(due).ToList();
            foreach (var area in due)
            {
                var started = _clock.Elapsed;
                var found = await ReadAsync(frame, area.Box, ready, ct);
                Remember(area.Tiles, found, _clock.Elapsed - started);
            }
        }
    }

    TimeSpan LongestWaitFor(Pending area, TimeSpan now)
    {
        var useful = area.Tiles.Select(t => _tiles.GetValueOrDefault(t)).Where(h => h != null && now < h.UsefulUntil).ToList();
        if (useful.Count == 0) return LongestWait;
        var wait = useful.Max(h => h!.Took) * Breather;
        return wait < Settle ? Settle : wait > LongestWait ? LongestWait : wait;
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
                _tiles[tile] = new History(0, now, TimeSpan.Zero, now + UsefulFor, took);
            else if (before == null || now >= before.UsefulUntil)
            {
                int dull = before != null && now - before.ReadAt < Forget ? before.DullReads + 1 : 1;
                _tiles[tile] = new History(dull, now, dull >= DullReadsBeforeRest ? now + rest : TimeSpan.Zero, TimeSpan.Zero, took);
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

        var blocks = await Task.Run(() => Layout.Group(_ocr.Read(frame.Crop(area), _packs, ct))
            .Select(b => b with { Box = b.Box.Offset(area.X, area.Y) })
            .Where(b => _filter.NeedsTranslation(b.Text)).ToList(), ct);

        var replaced = _items.Where(i => i.Block.Box.Intersects(area)).ToList();
        var kept = replaced.Where(i => blocks.Any(b => IsSame(b, i.Block))).ToList();
        Remove(replaced.Except(kept).ToList());

        var all = _items.Select(i => i.Block).Concat(blocks).ToList();
        var added = new List<Item>();
        foreach (var block in blocks.Where(b => !kept.Any(k => IsSame(b, k.Block))))
        {
            var (back, fore) = Patches.ColoursOf(frame, block.Box);
            var (room, anchor) = Patches.RoomFor(frame, block, all, back);
            var patch = new Patch("", block.Box, room, block.LineHeight, block.Lines, back, fore, anchor);
            added.Add(new Item(block, patch, Patches.InkOf(frame, Core(block), fore)));
        }
        _items.AddRange(added);
        var unknown = added.Where(i => !ShowKnown(i));
        _waiting.AddRange((_translator.TakesWholePages ? unknown.Chunk(LargestPage).Select(c => c.ToList()) : Layout.Batch(unknown, i => i.Block))
            .Select(items => new Job(items, CancellationTokenSource.CreateLinkedTokenSource(_stop.Token))));
        _ = StartWaitingAsync(ready);
        UpdateStatus(ready);
        return blocks;
    }

    bool ShowKnown(Item item)
    {
        if (!_cache.TryGetValue(item.Block.Text, out var text)) return false;
        item.Patch = item.Patch with { Text = text };
        return item.Translated = true;
    }

    /// <summary>Fills the translator's free places, starting with the text nearest the mouse.</summary>
    async Task StartWaitingAsync(Task ready)
    {
        try { await ready; }
        catch (Exception e)
        {
            if (_stop.IsCancellationRequested) return;
            Fail(e, _waiting.SelectMany(j => j.Items));
            _waiting.Clear();
            UpdateStatus(ready);
            return;
        }
        var (x, y) = Native.Cursor();
        while (!_stop.IsCancellationRequested && _running.Count < _translator.Parallelism && _waiting.Count > 0)
        {
            var next = _waiting.MinBy(j => j.Items.Min(i => i.Block.Box.DistanceTo(x - _area.X, y - _area.Y)))!;
            _waiting.Remove(next);
            var wanted = next.Items.Where(i => !i.Gone && !ShowKnown(i)).ToList();
            if (wanted.Count > 0) _ = TranslateAsync(next with { Items = wanted }, ready);
            else
            {
                next.Cancel.Dispose();
                UpdateStatus(ready);
            }
        }
    }

    async Task TranslateAsync(Job job, Task ready)
    {
        _running.Add(job);
        var ct = job.Cancel.Token;
        try
        {
            var texts = await _translator.TranslateAsync(job.Items.Select(i => i.Block.Text).ToList(), _from, _to, ct);
            ct.ThrowIfCancellationRequested();
            foreach (var (item, text) in job.Items.Zip(texts))
            {
                _cache[item.Block.Text] = text;
                item.Patch = item.Patch with { Text = text };
                item.Translated = true;
            }
            _error = null;
            if (_translator.Problem != _problem)
            {
                _problem = _translator.Problem;
                if (_problem != null) Notify($"{_problem} Translating on this PC instead.", 6000);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception e) { Fail(e, job.Items); }
        finally
        {
            _running.Remove(job);
            job.Cancel.Dispose();
        }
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

    void Remove(List<Item> items)
    {
        if (items.Count == 0) return;
        foreach (var item in items)
        {
            item.Gone = true;
            _items.Remove(item);
        }
        foreach (var job in _running.Where(j => j.Items.All(i => i.Gone)).ToList()) job.Cancel.Cancel();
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
        _overlay.View.Show(_items.Where(IsShown).Select(i => i.Patch).ToList(), _notice ?? _status, _to.IsRightToLeft, _border);
    }

    static bool IsShown(Item i) => i.Patch.Text.Length > 0 && !i.Patch.Text.Equals(i.Block.Text, StringComparison.OrdinalIgnoreCase);
}
