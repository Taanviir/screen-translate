using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ScreenTranslate;

/// <summary>Runs the pipeline on a picture: --image in.png --out out.png [--from ja | --from ar,zh] [--to en] [--ocr-only]. Writes a log beside the output.</summary>
static class ImageCommand
{
    public static async Task<int> RunAsync(string[] args)
    {
        string? Option(string name) => Array.IndexOf(args, name) is >= 0 and var i && i + 1 < args.Length ? args[i + 1] : null;
        var output = Option("--out") ?? "translated.png";
        var log = new StringBuilder();
        try
        {
            var picture = new FormatConvertedBitmap(BitmapFrame.Create(new Uri(Path.GetFullPath(Option("--image")!))), PixelFormats.Bgra32, null, 0);
            var frame = new Frame(new byte[picture.PixelWidth * picture.PixelHeight * 4], picture.PixelWidth, picture.PixelHeight);
            picture.CopyPixels(frame.Pixels, frame.W * 4, 0);
            var named = Option("--from")?.Split(',') ?? [];
            var settings = new Settings { From = named is [var only] ? only : null, LookFor = [.. named], To = Option("--to") ?? "en" };
            var (from, to) = (settings.Source, settings.Target);

            var ocr = new Ocr();
            ocr.Read(frame, settings.Packs);
            var clock = Stopwatch.StartNew();
            var lines = ocr.Read(frame, settings.Packs);
            log.AppendLine($"ocr {clock.ElapsedMilliseconds} ms, {lines.Count} lines");
            foreach (var line in lines) log.AppendLine($"  {line.Confidence:0.00} {line.Text}");

            var filter = new LanguageFilter(settings.PossibleSources, to);
            filter.NeedsTranslation("warm up");
            clock.Restart();
            var all = Layout.Group(lines);
            var blocks = all.Where(b => filter.NeedsTranslation(b.Text)).ToList();
            log.AppendLine($"filter {clock.ElapsedMilliseconds} ms, {blocks.Count} of {all.Count} blocks");

            string[] texts;
            if (args.Contains("--ocr-only")) texts = blocks.Select(b => b.Text).ToArray();
            else
            {
                using var translator = new LocalTranslator();
                clock.Restart();
                await translator.PrepareAsync(default);
                log.AppendLine($"load {clock.ElapsedMilliseconds} ms");
                clock.Restart();
                var known = new Dictionary<TextBlock, string>();
                foreach (var chunk in Layout.Batch(blocks, b => b).Chunk(translator.Parallelism))
                {
                    var done = await Task.WhenAll(chunk.Select(b => translator.TranslateAsync(b.Select(t => t.Text).ToList(), from, to, default)));
                    foreach (var (block, text) in chunk.Zip(done).SelectMany(p => p.First.Zip(p.Second))) known[block] = text;
                }
                texts = blocks.Select(b => known[b]).ToArray();
                log.AppendLine($"translate {clock.ElapsedMilliseconds} ms");
            }
            for (int i = 0; i < blocks.Count; i++) log.AppendLine($"  [{blocks[i].Lines}] {blocks[i].Text} => {texts[i]}");

            var patches = blocks.Select((b, i) =>
            {
                var (back, fore) = Patches.ColoursOf(frame, b.Box);
                var (room, anchor) = Patches.RoomFor(frame, b, blocks.Select(o => o.Box), back);
                return new Patch(texts[i], b.Box, room, b.LineHeight, b.Lines, back, fore, anchor);
            }).ToList();
            Render(picture, patches, to.IsRightToLeft, output);
            return 0;
        }
        catch (Exception e)
        {
            log.AppendLine(e.ToString());
            return 1;
        }
        finally { File.WriteAllText(output + ".txt", log.ToString()); }
    }

    static void Render(BitmapSource picture, List<Patch> patches, bool rightToLeft, string output)
    {
        var view = new PatchView();
        var dpi = VisualTreeHelper.GetDpi(view);
        var size = new Size(picture.PixelWidth / dpi.DpiScaleX, picture.PixelHeight / dpi.DpiScaleY);
        view.Show(patches, [], null, rightToLeft, border: false);
        view.Measure(size);
        view.Arrange(new Rect(size));
        view.UpdateLayout();
        var background = new DrawingVisual();
        using (var dc = background.RenderOpen()) dc.DrawImage(picture, new Rect(size));
        var target = new RenderTargetBitmap(picture.PixelWidth, picture.PixelHeight, dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
        target.Render(background);
        target.Render(view);
        var encoder = new PngBitmapEncoder { Frames = { BitmapFrame.Create(target) } };
        using var file = File.Create(output);
        encoder.Save(file);
    }
}
