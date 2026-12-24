using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace ScreenTranslate;

public sealed record TextLine(string Text, Box Box, float Confidence);

/// <summary>PP-OCR detection and recognition. Pre- and post-processing follow RapidOCR's defaults.</summary>
public sealed partial class Ocr
{
    const float PixelThreshold = 0.3f, BoxThreshold = 0.5f, UnclipRatio = 1.6f, TextThreshold = 0.6f, SureThreshold = 0.9f;
    /// <remarks>With batches narrower than 240 the Arabic model starts to confuse letters.</remarks>
    const int RecHeight = 48, BatchSize = 8, BatchesAtOnce = 4, MinBatchWidth = 240, StartWidth = 320, MaxLineWidth = 2400, ScriptSamples = 8, MostRemembered = 4000;

    /// <summary>One thread pool for all models. With a pool each, the idle ones spin and starve the one that is working.</summary>
    static Ocr()
    {
        var threads = new OrtThreadingOptions { GlobalSpinControl = false };
        var options = new EnvironmentCreationOptions { logId = "ocr", logLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_WARNING, threadOptions = threads };
        OrtEnv.CreateInstanceWithOptions(ref options);
    }

    static InferenceSession Open(string model)
    {
        using var options = new SessionOptions();
        options.DisablePerSessionThreads();
        return new InferenceSession(Assets.OcrModel(model), options);
    }

    /// <summary>Gives working memory back after every run. Kept, it grows to over 1 GB, because every line width needs its own sizes.</summary>
    static IDisposableReadOnlyCollection<DisposableNamedOnnxValue> Run(InferenceSession session, DenseTensor<float> input)
    {
        using var options = new RunOptions();
        options.AddRunConfigEntry("memory.enable_memory_arena_shrinkage", "cpu:0");
        return session.Run([NamedOnnxValue.CreateFromTensor(session.InputNames[0], input)], session.OutputNames, options);
    }

    readonly Lazy<InferenceSession> _detector = new(() => Open(Assets.Detector));
    readonly ConcurrentDictionary<string, Lazy<Recognizer>> _recognizers = new();
    readonly HashSet<string> _scriptsSeen = [];
    readonly Dictionary<string, (string Text, float Confidence)> _remembered = [];
    string[]? _rememberedPacks;
    readonly Lock _reading = new();
    CancellationToken _cancel;

    /// <summary>Loads what the first reading needs, which would otherwise take a second or more.</summary>
    public void WarmUp(string[]? packs)
    {
        var blank = new Frame(new byte[MinBatchWidth * RecHeight * 4], MinBatchWidth, RecHeight);
        Find(blank);
        foreach (var pack in packs ?? [Languages.Main]) _recognizers.GetOrAdd(pack, p => new(() => new Recognizer(p))).Value.Read([blank], default);
    }

    /// <param name="packs">The recognizers to choose from for each line, or null for all of them.</param>
    public List<TextLine> Read(Frame frame, string[]? packs, CancellationToken ct = default) => Read(frame, Find(frame), packs, ct);

    public List<TextLine> Read(Frame frame, IReadOnlyList<Box> boxes, string[]? packs, CancellationToken ct = default)
    {
        // A stopped session can still be reading when the next one starts.
        using var _ = _reading.EnterScope();
        _cancel = ct;
        ct.ThrowIfCancellationRequested();
        var read = ReadLines(boxes.Select(b => frame.Crop(b)).ToArray(), packs);
        return boxes.Zip(read, (box, r) => new TextLine(Monday().Replace(LongVowel().Replace(r.Text.Trim(), "ー"), "一"), box, r.Confidence))
            .Where(l => l.Text.Length > 0 && l.Confidence >= TextThreshold).ToList();
    }

    /// <summary>Reads only lines not seen before, so scrolled text costs nothing the second time.</summary>
    (string Text, float Confidence)[] ReadLines(Frame[] lines, string[]? packs)
    {
        if (!(packs ?? []).SequenceEqual(_rememberedPacks ?? []) || _remembered.Count > MostRemembered) _remembered.Clear();
        _rememberedPacks = packs;
        var keys = lines.Select(l => Convert.ToHexString(SHA256.HashData(l.TrimMargins().WithSize()))).ToArray();
        var result = new (string Text, float Confidence)[lines.Length];
        var unread = Enumerable.Range(0, lines.Length).Where(i => !_remembered.TryGetValue(keys[i], out result[i])).ToArray();
        var crops = unread.Select(i => LineImage(lines[i])).ToArray();
        var final = Enumerable.Repeat(true, crops.Length).ToArray();
        var read = packs is [var only] ? Recognize(only, crops) : ReadAnyScript(crops, packs, final);
        for (int u = 0; u < unread.Length; u++)
        {
            result[unread[u]] = read[u];
            if (final[u]) _remembered[keys[unread[u]]] = read[u];
        }
        return result;
    }

    /// <summary>Tells each line's script from its first few characters, then reads the whole line once with the right model.</summary>
    /// <param name="final">Set to false for lines that a script not tried yet might still read better.</param>
    (string Text, float Confidence)[] ReadAnyScript(Frame[] crops, string[]? allowed, bool[] final)
    {
        int WidthOfStart(Frame c) => Math.Min(c.W, c.H * StartWidth / RecHeight);
        var starts = crops.Select(c => c.Crop(new Box(0, 0, WidthOfStart(c), c.H))).ToArray();
        var (read, packs) = ChooseScripts(starts, allowed, final);
        ReadWhole(Enumerable.Range(0, crops.Length).Where(i => starts[i].W < crops[i].W));

        // Another script's model can win an English line on confidence, and then it skips the Chinese words in it.
        var unfounded = Enumerable.Range(0, crops.Length).Where(i => packs[i] != Languages.Main && !read[i].Text.Any(c => c >= '\u0370' && char.IsLetterOrDigit(c))).ToArray();
        foreach (int i in unfounded) packs[i] = Languages.Main;
        ReadWhole(unfounded);

        if (allowed?.Contains(Languages.Arabic) == false) return read;
        // An Arabic line can have a number or a Latin name at its left end, and only its right end shows the script.
        var hidden = Enumerable.Range(0, crops.Length).Where(i => packs[i] == Languages.Main && starts[i].W < crops[i].W
            && IsUnsure(read[i], crops[i], packs[i]) && read[i].Text.Count(c => c >= '\u3040') < 3).ToArray();
        var ends = Recognize(Languages.Arabic, hidden.Select(i => crops[i]).Select(c => c.Crop(new Box(c.W - WidthOfStart(c), 0, WidthOfStart(c), c.H))).ToArray());
        var arabic = hidden.Where((_, h) => IsArabic(ends[h])).ToArray();
        foreach (int i in arabic) packs[i] = Languages.Arabic;
        ReadWhole(arabic);
        return read;

        void ReadWhole(IEnumerable<int> lines)
        {
            foreach (var group in lines.GroupBy(i => packs[i]))
            {
                var indices = group.ToArray();
                var whole = Recognize(group.Key, indices.Select(i => crops[i]).ToArray());
                for (int j = 0; j < indices.Length; j++) read[indices[j]] = whole[j];
            }
        }
    }

    ((string Text, float Confidence)[] Read, string[] Packs) ChooseScripts(Frame[] pieces, string[]? allowed, bool[] final)
    {
        var read = Recognize(Languages.Main, pieces);
        var packs = Enumerable.Repeat(Languages.Main, pieces.Length).ToArray();

        if (allowed != null)
        {
            Try(allowed.Where(p => p != Languages.Main));
            return (read, packs);
        }
        Try(_scriptsSeen);
        var samples = Unsure().OrderByDescending(i => pieces[i].W).Take(ScriptSamples).ToArray();
        if (samples.Length > 0)
        {
            var samplePieces = samples.Select(i => pieces[i]).ToArray();
            var tried = Languages.ScriptPacks.Select(p => (Pack: p, Read: Recognize(p, samplePieces))).ToArray();
            var found = new HashSet<string>();
            for (int s = 0; s < samples.Length; s++)
            {
                int best = MostCredible([read[samples[s]], .. tried.Select(t => t.Read[s])]);
                if (best > 0) found.Add(tried[best - 1].Pack);
            }
            found.ExceptWith(_scriptsSeen);
            Try(found);
            if (found.Count > 0) _remembered.Clear();
            _scriptsSeen.UnionWith(found);
        }
        foreach (int i in Unsure().Except(samples)) final[i] = false;
        return (read, packs);

        int[] Unsure() => Enumerable.Range(0, pieces.Length).Where(i => IsUnsure(read[i], pieces[i], packs[i])).ToArray();

        void Try(IEnumerable<string> candidates)
        {
            var doubtful = Unsure();
            foreach (var pack in candidates)
            {
                // Arabic lines full of Latin names can satisfy the main model.
                var unsure = Languages.IsRightToLeftPack(pack)
                    ? doubtful.Union(Enumerable.Range(0, pieces.Length).Where(i => packs[i] == Languages.Main && read[i].Text.Any(char.IsAsciiLetter))).ToArray()
                    : doubtful;
                var unsurePieces = unsure.Select(i => pieces[i]).ToArray();
                var other = Recognize(pack, unsurePieces);
                for (int u = 0; u < unsure.Length; u++)
                    if (MostCredible([read[unsure[u]], other[u]]) == 1) (read[unsure[u]], packs[unsure[u]]) = (other[u], pack);
            }
        }
    }

    /// <summary>The main model misreads letters it does not know, or skips them, which leaves too little text for the width.</summary>
    static bool IsUnsure((string Text, float Confidence) read, Frame crop, string pack) =>
        read.Confidence < SureThreshold || read.Text.Length < crop.W * 0.6 / crop.H
        || pack == Languages.Main && read.Text.Any(IsGreekOrCyrillic);

    /// <summary>
    /// A model that does not know a script skips its letters and stays confident about the punctuation,
    /// so confidence only counts between readings that found a similar number of letters.
    /// </summary>
    static int MostCredible((string Text, float Confidence)[] readings)
    {
        int most = readings.Max(r => Letters(r.Text));
        return Enumerable.Range(0, readings.Length).Where(i => Letters(readings[i].Text) >= most * 0.7).MaxBy(i => readings[i].Confidence
            - (MixesAlphabets(readings[i].Text) ? 0.2f : 0) + (IsArabic(readings[i]) ? 0.25f : 0));
    }

    /// <summary>Other models turn Arabic into confident Latin nonsense. The Arabic one also reads Latin, so Arabic letters from it mean something.</summary>
    static bool IsArabic((string Text, float Confidence) read) => read.Confidence >= 0.75f && read.Text.Count(c => Bidi.HasRightToLeft(c.ToString())) >= 2;

    /// <summary>No real word has Latin letters next to Thai or Arabic ones. A model reading a script it does not know writes many.</summary>
    static bool MixesAlphabets(string text) =>
        text.Split(' ').Any(w => w.Any(char.IsAsciiLetter) && w.Any(c => c is >= '\u0370' and < '\u1100' && char.IsLetter(c)));

    /// <summary>The models often read the Japanese long vowel mark as a hyphen.</summary>
    [GeneratedRegex(@"(?<=[\u30A1-\u30FA])[-－—]")]
    private static partial Regex LongVowel();

    /// <summary>In the Chinese word for Monday, they read the character for one as a dash.</summary>
    [GeneratedRegex(@"(?<=星期|礼拜|周)[-－—]")]
    private static partial Regex Monday();

    static int Letters(string text) => text.Count(char.IsLetterOrDigit);
    static bool IsGreekOrCyrillic(char c) => c is >= '\u0370' and <= '\u052F';

    (string Text, float Confidence)[] Recognize(string pack, Frame[] crops)
    {
        var recognizer = _recognizers.GetOrAdd(pack, p => new(() => new Recognizer(p))).Value;
        return Languages.IsRightToLeftPack(pack) ? RecognizeWords(recognizer, crops) : recognizer.Read(crops, _cancel);
    }

    (string Text, float Confidence)[] RecognizeWords(Recognizer recognizer, Frame[] lines)
    {
        var words = lines.Select(Words.Split).ToArray();
        var images = words.SelectMany(w => w.Select(word => word.Image)).ToArray();
        var read = recognizer.Read(images, _cancel);
        ReadNumbers(lines, words, read);
        RecheckNumbers(recognizer, images, read);
        ReadBesideWord(recognizer, words, read);
        int next = 0;
        return words.Select(line =>
        {
            var texts = new List<string>();
            for (int i = 0; i < line.Length; i++)
            {
                var text = read[next + i].Text;
                if (text.Length == 0) continue;
                if (line[i].IsClose && texts.Count > 0 && texts[^1].All(Digits.IsArabic) && text.All(Digits.IsArabic)) texts[^1] += text;
                else texts.Add(text);
            }
            var found = read.Skip(next).Take(line.Length).Where(r => r.Text.Length > 0).ToArray();
            next += line.Length;
            return found.Length == 0 ? ("", 0f) : (Bidi.JoinWords(texts), found.Sum(r => r.Confidence * r.Text.Length) / found.Sum(r => r.Text.Length));
        }).ToArray();
    }

    /// <summary>Reads each number by its shapes. The gaps around a ٠ can cut one number into several words, so those go together.</summary>
    static void ReadNumbers(Frame[] lines, Words.Word[][] words, (string Text, float Confidence)[] read)
    {
        int first = 0;
        for (int l = 0; l < lines.Length; l++)
        {
            var line = words[l];
            for (int i = 0, end; i < line.Length; i = end)
            {
                end = i + 1;
                if (!CouldBeDigits(read[first + i].Text)) continue;
                while (end < line.Length && line[end].IsClose && CouldBeDigits(read[first + end].Text)) end++;
                var texts = Enumerable.Range(first + i, end - i).Select(w => read[w].Text).ToArray();
                if (!texts.Any(t => t.Any(Digits.IsArabic)) && texts.Any(t => t.Any(char.IsAsciiLetterOrDigit)) || texts.Any(t => t.Any(Digits.IsPersianOnly))) continue;

                var image = lines[l].Crop(new Box(line[i].Start, 0, line[end - 1].End - line[i].Start, lines[l].H));
                if (Digits.Read(image) is not var (number, shapes)) continue;
                read[first + i] = (StartsWithAnd(number, shapes) ? "و" + number[..^1] : number, 1);
                for (int w = i + 1; w < end; w++) read[first + w] = ("", 0);
            }
            first += line.Length;
        }
    }

    /// <summary>Not a word: at most one letter that stands for a digit it resembles.</summary>
    static bool CouldBeDigits(string text) => text.Any(Digits.IsArabic) || text.Count(char.IsLetter) <= 1 && !text.Any(char.IsAsciiDigit);

    /// <summary>
    /// The model often drops one of the digits ٠ to ٩, and which one depends on the width it sees.
    /// So numbers are read at a few widths, and the reading with as many characters as the image has shapes wins.
    /// </summary>
    void RecheckNumbers(Recognizer recognizer, Frame[] images, (string Text, float Confidence)[] read)
    {
        var numbers = Enumerable.Range(0, images.Length).Where(i => !Bidi.HasRightToLeft(read[i].Text.TrimStart('و'))
            && (read[i].Text.Any(Digits.IsArabic) || read[i].Confidence < SureThreshold) && read[i] is { Confidence: < 1, Text.Length: > 0 }).ToArray();
        if (numbers.Length == 0) return;
        var crops = numbers.Select(i => images[i]).ToArray();
        var readings = NumberWidths.Select(w => recognizer.Read(crops, _cancel, w)).Prepend(numbers.Select(i => read[i]).ToArray()).ToArray();
        for (int n = 0; n < numbers.Length; n++)
        {
            var shapes = Words.Shapes(crops[n]);
            var best = readings.Select(r => r[n]).Where(r => r.Text.Any(Digits.IsArabic))
                .OrderBy(r => Math.Abs(r.Text.Count(c => c != ' ') - shapes.Count)).ThenByDescending(r => r.Confidence).FirstOrDefault();
            if (best.Text != null) read[numbers[n]] = (StartsWithAnd(best.Text, shapes) ? "و" + best.Text[..^1] : best.Text, best.Confidence);
        }
    }

    /// <summary>The word for "and" is one letter, written against the number. It looks like ٩ but hangs below the line.</summary>
    static bool StartsWithAnd(string number, List<Box> shapes)
    {
        if (number[0] == 'و' || number[^1] is not ('٩' or '۹') || shapes.Count != number.Length || number[..^1].All(c => c is '٠' or '۰')) return false;
        var last = shapes.MaxBy(s => s.X);
        var others = shapes.Where(s => s != last).ToList();
        return last.Bottom - others.Max(s => s.Bottom) > others.Max(s => s.H) * 0.2;
    }

    /// <summary>Alone, ٢٧ can look like ΓV. Beside the word before it, the model sees that it is Arabic.</summary>
    void ReadBesideWord(Recognizer recognizer, Words.Word[][] lines, (string Text, float Confidence)[] read)
    {
        int first = 0;
        foreach (var line in lines)
        {
            for (int i = 0; i + 1 < line.Length; i++)
            {
                var text = read[first + i].Text;
                if (!CouldBeNumber(text) || !Bidi.HasRightToLeft(read[first + i + 1].Text)) continue;
                var both = recognizer.Read([line[i].Image.Beside(line[i + 1].Image)], _cancel)[0];
                var number = new string(both.Text.Where(Digits.IsArabic).ToArray());
                if (number.Length > 0 && number.Length >= text.Length) read[first + i] = (number, both.Confidence);
            }
            first += line.Length;
        }
    }

    static bool CouldBeNumber(string text) => text.Any(c => !Digits.IsArabic(c)) && !Bidi.HasRightToLeft(text)
        && (text.All(c => "IVl|[]".Contains(c) || Digits.IsArabic(c)) || text.Any(c => c > '\u007F' && char.IsLetter(c)));

    static readonly double[] NumberWidths = [1.15, 1.3, 1.6];

    /// <summary>Where the lines of text are.</summary>
    public List<Box> Find(Frame frame)
    {
        int w = (frame.W + 31) / 32 * 32, h = (frame.H + 31) / 32 * 32;
        var input = new DenseTensor<float>([1, 3, h, w]);
        Fill(input.Buffer.Span, frame, w, h, 0);
        var session = _detector.Value;
        using var output = Run(session, input);
        var map = ((DenseTensor<float>)output[0].AsTensor<float>()).Buffer.Span;

        var boxes = new List<Box>();
        var seen = new bool[w * h];
        var stack = new Stack<int>();
        for (int start = 0; start < map.Length; start++)
        {
            if (seen[start] || map[start] <= PixelThreshold) continue;
            int x0 = w, y0 = h, x1 = 0, y1 = 0, count = 0;
            float sum = 0;
            seen[start] = true;
            stack.Push(start);
            while (stack.TryPop(out int i))
            {
                int x = i % w, y = i / w;
                x0 = Math.Min(x0, x); x1 = Math.Max(x1, x);
                y0 = Math.Min(y0, y); y1 = Math.Max(y1, y);
                sum += map[i];
                count++;
                for (int ny = Math.Max(0, y - 1); ny <= Math.Min(h - 1, y + 1); ny++)
                    for (int nx = Math.Max(0, x - 1); nx <= Math.Min(w - 1, x + 1); nx++)
                    {
                        int n = ny * w + nx;
                        if (seen[n] || map[n] <= PixelThreshold) continue;
                        seen[n] = true;
                        stack.Push(n);
                    }
            }
            int bw = x1 - x0 + 1, bh = y1 - y0 + 1;
            if (Math.Min(bw, bh) < 3 || sum / count < BoxThreshold) continue;
            int grow = (int)MathF.Round(bw * bh * UnclipRatio / (2f * (bw + bh)));
            var box = new Box(x0, y0, Math.Min(bw, frame.W - x0), Math.Min(bh, frame.H - y0));
            if (box.W > 0 && box.H > 0) boxes.Add(box.Grow(grow, frame.W, frame.H));
        }
        return boxes.AsParallel().AsOrdered().SelectMany(b => Words.SplitAtWideGaps(frame, b)).ToList();
    }

    static Frame LineImage(Frame crop)
    {
        if (crop.H >= crop.W * 1.5) crop = crop.Rotate90CounterClockwise();
        while (crop.H >= RecHeight * 2) crop = crop.Halve();
        return crop;
    }

    /// <summary>Writes the image as normalised planar BGR at the top left; the rest stays zero.</summary>
    static void Fill(Span<float> planes, Frame image, int width, int height, int offset)
    {
        int area = width * height;
        for (int y = 0; y < image.H; y++)
            for (int x = 0; x < image.W; x++)
                for (int c = 0; c < 3; c++)
                    planes[offset + c * area + y * width + x] = image.Pixels[(y * image.W + x) * 4 + c] / 127.5f - 1;
    }

    sealed class Recognizer
    {
        readonly InferenceSession _session;
        readonly string[] _characters;
        readonly bool _rightToLeft;

        public Recognizer(string pack)
        {
            _session = Open(pack);
            _characters = ["", .. _session.ModelMetadata.CustomMetadataMap["character"].TrimEnd('\n').Split('\n'), " "];
            _rightToLeft = Languages.IsRightToLeftPack(pack);
        }

        public (string Text, float Confidence)[] Read(Frame[] crops, CancellationToken ct, double stretch = 1)
        {
            var result = new (string, float)[crops.Length];
            var byWidth = Enumerable.Range(0, crops.Length).OrderBy(i => ScaledWidth(crops[i], stretch)).ToArray();
            Parallel.ForEach(byWidth.Chunk(BatchSize), new ParallelOptions { MaxDegreeOfParallelism = BatchesAtOnce, CancellationToken = ct }, batch =>
            {
                int width = Math.Max(MinBatchWidth, ScaledWidth(crops[batch[^1]], stretch));
                var input = new DenseTensor<float>([batch.Length, 3, RecHeight, width]);
                for (int b = 0; b < batch.Length; b++)
                    Resample(crops[batch[b]], input.Buffer.Span[(b * 3 * RecHeight * width)..], width, stretch);
                using var output = Run(_session, input);
                var scores = (DenseTensor<float>)output[0].AsTensor<float>();
                for (int b = 0; b < batch.Length; b++) result[batch[b]] = Decode(scores, b);
            });
            return result;
        }

        static int ScaledWidth(Frame f, double stretch) => Math.Clamp((int)Math.Ceiling(f.W * stretch * RecHeight / f.H), 1, MaxLineWidth);

        static void Resample(Frame f, Span<float> planes, int width, double stretch)
        {
            int scaled = ScaledWidth(f, stretch), area = width * RecHeight;
            float sx = f.W / (float)scaled, sy = f.H / (float)RecHeight;
            for (int y = 0; y < RecHeight; y++)
            {
                float fy = Math.Clamp((y + 0.5f) * sy - 0.5f, 0, f.H - 1);
                int y0 = (int)fy, y1 = Math.Min(y0 + 1, f.H - 1);
                for (int x = 0; x < scaled; x++)
                {
                    float fx = Math.Clamp((x + 0.5f) * sx - 0.5f, 0, f.W - 1);
                    int x0 = (int)fx, x1 = Math.Min(x0 + 1, f.W - 1);
                    for (int c = 0; c < 3; c++)
                    {
                        float top = f.Pixels[(y0 * f.W + x0) * 4 + c] * (1 - fx + x0) + f.Pixels[(y0 * f.W + x1) * 4 + c] * (fx - x0);
                        float bottom = f.Pixels[(y1 * f.W + x0) * 4 + c] * (1 - fx + x0) + f.Pixels[(y1 * f.W + x1) * 4 + c] * (fx - x0);
                        planes[c * area + y * width + x] = (top * (1 - fy + y0) + bottom * (fy - y0)) / 127.5f - 1;
                    }
                }
            }
        }

        (string, float) Decode(DenseTensor<float> scores, int row)
        {
            int steps = scores.Dimensions[1], classes = scores.Dimensions[2], previous = 0, kept = 0;
            if (classes != _characters.Length)
                throw new InvalidOperationException($"The OCR model has {classes} classes but {_characters.Length} characters.");
            var characters = new List<string>();
            float total = 0;
            for (int t = 0; t < steps; t++)
            {
                var step = scores.Buffer.Span.Slice((row * steps + t) * classes, classes);
                int best = System.Numerics.Tensors.TensorPrimitives.IndexOfMax(step);
                if (best != 0 && best != previous)
                {
                    characters.Add(_characters[best]);
                    total += step[best];
                    kept++;
                }
                previous = best;
            }
            var text = _rightToLeft ? Bidi.ToLogicalOrder(characters) : string.Concat(characters);
            return (text, kept == 0 ? 0 : total / kept);
        }
    }
}
