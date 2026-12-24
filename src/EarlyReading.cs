using System.Runtime.CompilerServices;

namespace ScreenTranslate;

/// <summary>
/// Reads a frozen screen while the user is still choosing an area on it, starting with what they seem to be choosing.
/// By the time the area is chosen, most of the work is done.
/// </summary>
public sealed class EarlyReading
{
    static readonly TimeSpan Patience = TimeSpan.FromSeconds(1.5);

    /// <summary>How long exact text may keep a finished reading waiting.</summary>
    static readonly TimeSpan Grace = TimeSpan.FromMilliseconds(80);
    const int LinesAhead = 8, FirstPart = 16, SmallestLine = 8;

    /// <summary>An area with no more lines than this is read and translated in one go, which is sooner done than in parts.</summary>
    const int SmallArea = 48;

    readonly Ocr _ocr;
    readonly Frame _screen;
    readonly Box _monitor;
    readonly string[]? _packs;
    readonly CancellationTokenSource _stop = new();
    readonly Task<List<Box>> _lines;
    readonly Task<List<ScreenText.Paragraph>> _exact;

    /// <summary>The area as drawn so far, or the window under the mouse, on the frozen screen.</summary>
    volatile StrongBox<Box> _aim;
    volatile Box[] _underway = [];
    volatile bool _isChosen;

    public EarlyReading(Ocr ocr, Frame screen, Box monitor, List<AppWindow> windows, string[]? packs)
    {
        (_ocr, _screen, _monitor, _packs) = (ocr, screen, monitor, packs);
        var labels = new Labels(windows);
        var (x, y) = Native.Cursor();
        _aim = new(new Box(x - monitor.X, y - monitor.Y, 0, 0));
        _lines = Task.Run(() => ocr.Find(screen));
        _exact = Task.Run(async () => ScreenText.Read(await _lines, monitor, windows, labels, Patience));
        _ = Task.Run(ReadAheadAsync);
    }

    public void AimAt(Box area) => _aim = new(area);

    public void Stop() => _stop.Cancel();

    async Task ReadAheadAsync()
    {
        var left = new List<Box>(await _lines);
        try
        {
            while (left.Count > 0 && !_isChosen)
            {
                var aim = _aim.Value;
                var next = left.OrderBy(l => aim.DistanceTo(l.X + l.W / 2, l.Y + l.H / 2)).ThenBy(FromMouse()).Take(LinesAhead).ToArray();
                // The reader remembers these lines, so asking for them again costs nothing.
                _underway = next;
                _ocr.Read(_screen, next, _packs, _stop.Token);
                left.RemoveAll(next.Contains);
            }
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>Where the chosen area has text, relative to it.</summary>
    public async Task<List<Box>> LinesAsync(Box area, CancellationToken ct)
    {
        area = area.Offset(-_monitor.X, -_monitor.Y);
        return Inside(await _lines.WaitAsync(ct), area).Select(l => l.Offset(-area.X, -area.Y)).ToList();
    }

    /// <summary>
    /// The app on the screen knows its text exactly, but many never answer. So the picture is read at the same time, and whichever is ready first counts.
    /// The text nearest the mouse comes first, because a whole window can take seconds to read.
    /// </summary>
    /// <param name="area">The chosen part of the screen. The blocks are placed relative to it.</param>
    public async IAsyncEnumerable<List<TextBlock>> ReadAsync(Box area, [EnumeratorCancellation] CancellationToken ct)
    {
        area = area.Offset(-_monitor.X, -_monitor.Y);
        // Lines that are half read are worth waiting for when they are wanted.
        _isChosen = true;
        if (!_underway.Any(l => l.Intersects(area))) Stop();
        var left = Inside(await _lines.WaitAsync(ct), area);
        var nearest = FromMouse();
        bool usedExact = false;
        for (int size = FirstPart; ; size *= 2)
        {
            if (!usedExact && _exact.IsCompleted)
            {
                usedExact = true;
                var whole = _exact.IsCompletedSuccessfully ? _exact.Result.Where(p => Share(p.Block.Box, area) >= ScreenText.MostOfIt && Inside(p.Lines, area).All(left.Contains)).ToList() : [];
                left = left.Except(whole.SelectMany(p => Inside(p.Lines, area))).ToList();
                if (whole.Count > 0) yield return Place(whole.Select(p => p.Block with { Box = p.Block.Box.Intersect(area) }));
            }
            if (left.Count == 0) yield break;

            var next = new List<Box>();
            foreach (var group in Layout.Connected(left).OrderBy(g => g.Min(nearest)).TakeWhile(_ => next.Count < size || left.Count <= SmallArea)) next.AddRange(group);
            using var enough = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var reading = Task.Run(() => Layout.Group(_ocr.Read(_screen, next, _packs, enough.Token)), ct);
            if (!usedExact)
            {
                await Task.WhenAny(_exact, size == FirstPart ? Task.WhenAll(reading, Task.Delay(Grace, ct)) : reading);
                if (_exact.IsCompleted)
                {
                    enough.Cancel();
                    await reading.ContinueWith(_ => { }, TaskScheduler.Default);
                    continue;
                }
            }
            var read = await reading;
            left = left.Except(next).ToList();
            yield return Place(read);
        }

        List<TextBlock> Place(IEnumerable<TextBlock> blocks) => blocks.Select(b => b with { Box = b.Box.Offset(-area.X, -area.Y) }).ToList();
    }

    Func<Box, double> FromMouse()
    {
        var (x, y) = Native.Cursor();
        return l => l.DistanceTo(x - _monitor.X, y - _monitor.Y);
    }

    static List<Box> Inside(IEnumerable<Box> lines, Box area) =>
        lines.Where(l => l.Intersects(area)).Select(l => l.Intersect(area)).Where(l => Math.Min(l.W, l.H) >= SmallestLine).ToList();

    static double Share(Box box, Box area)
    {
        if (!box.Intersects(area)) return 0;
        var inside = box.Intersect(area);
        return inside.W * (double)inside.H / (box.W * (double)box.H);
    }
}
