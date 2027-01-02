using System.Globalization;
using System.Text;
using System.Text.Json.Serialization;

namespace AutoFlip;

internal static class RecognitionDefaults
{
    public const string Keyword = "上滑继续";
    public const string Region = "Auto";
    public const int Interval = 1;

    public static string MigrateKeywords(string value) =>
        string.IsNullOrWhiteSpace(value) || value.Trim() == "上滑继续观看" ? Keyword : value;

    public static string Normalize(string value) =>
        string.Concat(value.Normalize(NormalizationForm.FormKC).Where(c =>
            !char.IsWhiteSpace(c) && char.GetUnicodeCategory(c) != UnicodeCategory.Format));


}

internal readonly record struct PixelBox(int X, int Y, int Width, int Height)
{
    [JsonIgnore] public int Right => X + Width;
    [JsonIgnore] public int Bottom => Y + Height;
    [JsonIgnore] public int CenterX => X + Width / 2;
    [JsonIgnore] public int CenterY => Y + Height / 2;
    public bool Fits(PixelBox area) => Width > 0 && Height > 0 && X >= area.X && Y >= area.Y &&
                                      Right <= area.Right && Bottom <= area.Bottom;
    public PixelBox Grow(int x, int y, PixelBox limit)
    {
        int left = Math.Max(limit.X, X - x), top = Math.Max(limit.Y, Y - y);
        return new(left, top, Math.Max(0, Math.Min(limit.Right, Right + x) - left),
            Math.Max(0, Math.Min(limit.Bottom, Bottom + y) - top));
    }
    public PixelBox Union(PixelBox b)
    {
        int x = Math.Min(X, b.X), y = Math.Min(Y, b.Y);
        return new(x, y, Math.Max(Right, b.Right) - x, Math.Max(Bottom, b.Bottom) - y);
    }
}

internal sealed class GrayBand(PixelBox bounds, int fullHeight, byte[] pixels)
{
    public const int GridWidth = 480;
    public PixelBox Bounds => bounds;
    public int FullHeight => fullHeight;
    internal int At(int x, int y) => pixels[(y - bounds.Y) * bounds.Width + x - bounds.X];
    private ReadOnlySpan<byte> Row(PixelBox box, int y) =>
        pixels.AsSpan((y - bounds.Y) * bounds.Width + box.X - bounds.X, box.Width);

    // Exact comparison, including all neighboring offsets used by Match().
    // A one-pixel change is enough to require fresh template scores.
    public bool SameSearchPixels(GrayBand previous, PixelBox template)
    {
        return template.Fits(bounds) && SamePixels(previous, template.Grow(SearchX, SearchY, bounds));
    }

    public bool SamePixels(GrayBand previous, PixelBox area)
    {
        if (!area.Fits(bounds) || !area.Fits(previous.Bounds)) return false;
        for (var y = area.Y; y < area.Bottom; y++)
            if (!Row(area, y).SequenceEqual(previous.Row(area, y))) return false;
        return true;
    }

    // A horizontal step is optional. Look near an OCR-confirmed row for
    // coherent contrast across the window, regardless of color or height.
    public int? BoundaryBefore(PixelBox prompt)
    {
        if (bounds.X != 0 || bounds.Width != GridWidth) return null;
        var best = 0;
        int? row = null;
        for (var y = Math.Max(bounds.Y + 4, prompt.Y - fullHeight / 8);
             y <= Math.Min(bounds.Bottom - 4, prompt.Y - 4); y++)
        {
            int brighter = 0, darker = 0;
            for (var i = 1; i <= 24; i++)
            {
                var x = GridWidth * i / 25;
                var before = At(x, y - 2);
                var after = At(x, y + 2);
                if (Math.Abs(after - At(x, y + 4)) > 12) continue;
                if (after - before >= 20) brighter++;
                if (before - after >= 20) darker++;
            }
            var support = Math.Max(brighter, darker);
            if (support >= 16 && support >= best)
            {
                row = y;
                best = support;
            }
        }
        return row is { } chosen ? (chosen * 1000 + fullHeight / 2) / fullHeight : null;
    }

    public bool HasQuietMargins(PixelBox box)
    {
        if (!box.Fits(bounds) || box.X - 10 < bounds.X || box.Right + 10 > bounds.Right ||
            box.Y - 3 < bounds.Y || box.Bottom + 3 >= bounds.Bottom) return false;
        var level = At(box.X - 6, box.CenterY);
        for (var i = 0; i <= 6; i++)
        {
            var x = box.X - 6 + i * (box.Width + 11) / 6;
            if (!Quiet(x, box.Y - 3) || !Quiet(x, box.Bottom + 3)) return false;
        }
        return Quiet(box.Right + 5, box.CenterY) && Quiet(box.X - 6, box.Y) &&
               Quiet(box.Right + 5, box.Bottom - 1);

        bool Quiet(int x, int y) => Math.Abs(At(x, y) - level) <= 20;
    }

    public const int ShapeWidth = 64;
    public const int ShapeHeight = 12;
    public const int ShapeSize = ShapeWidth * ShapeHeight;
    public const int SearchX = 4, SearchY = 3;

    public byte[]? Shape(PixelBox box)
    {
        var shape = new byte[ShapeSize];
        return ReadShape(box, shape, out _) ? shape : null;
    }

    private bool ReadShape(PixelBox box, Span<byte> shape, out int norm)
    {
        norm = 0;
        if (!box.Fits(Bounds) || box.Width < 24 || box.Height < 7)
            return false;
        Span<int> hist = stackalloc int[256];
        for (var y = 0; y < ShapeHeight; y++)
        {
            var py = box.Y + (2 * y + 1) * box.Height / (2 * ShapeHeight);
            for (var x = 0; x < ShapeWidth; x++)
            {
                var px = box.X + (2 * x + 1) * box.Width / (2 * ShapeWidth);
                var value = At(px, py);
                shape[y * ShapeWidth + x] = (byte)value;
                hist[value]++;
            }
        }
        var low = Percentile(hist, ShapeSize, 25);
        var high = Percentile(hist, ShapeSize, 92);
        if (high - low < 22)
            return false;
        // Use the edges of the OCR box to infer the background polarity.
        // This keeps both light-on-dark and dark-on-light prompt styles.
        var edge = (shape[0] + shape[ShapeWidth - 1] + shape[^ShapeWidth] + shape[^1]) / 4;
        var darkInk = edge > (low + high) / 2;
        var floor = darkInk ? 255 - high : low;
        var ceiling = darkInk ? 255 - low : high;
        floor += (ceiling - floor) / 6;
        var range = ceiling - floor;
        for (var i = 0; i < shape.Length; i++)
        {
            var v = Math.Clamp(((darkInk ? 255 - shape[i] : shape[i]) - floor) * 255 / range, 0, 255);
            shape[i] = (byte)v;
            norm += v * v;
        }
        return true;
    }

    private static int Percentile(ReadOnlySpan<int> hist, int count, int percent)
    {
        var bound = count * percent / 100;
        for (var i = 0; i < hist.Length; i++)
            if ((bound -= hist[i]) < 0)
                return i;
        return 255;
    }

    public VisualMatch? Match(IReadOnlyList<LearnedShape> templates)
    {
        VisualMatch? best = null;
        if (templates.Count == 0)
            return null;
        Span<byte> sample = stackalloc byte[ShapeSize];
        Span<int> norms = stackalloc int[templates.Count];
        // Check every style at its learned position before searching nearby.
        // Include odd horizontal offsets: a single grid cell is ~3 phone pixels.
        for (var radius = 0; radius <= SearchX; radius++)
        for (var i = 0; i < templates.Count; i++)
        {
            var shape = templates[i];
            var box = shape.Box;
            if (radius == 0) norms[i] = Norm(shape.Pixels);
            var norm = norms[i];
            if (norm == 0)
                continue;
            for (int dy = -radius; dy <= radius; dy++)
            for (int dx = -radius; dx <= radius; dx++)
            {
                if (Math.Abs(dy) > SearchY || Math.Max(Math.Abs(dx), Math.Abs(dy)) != radius)
                    continue;
                var test = box with { X = box.X + dx, Y = box.Y + dy };
                if (!ReadShape(test, sample, out var testNorm))
                    continue;
                var score = Similarity(shape.Pixels, norm, sample, testNorm);
                if (score >= PromptPage.TemplateThreshold)
                    return new(shape.Line, test, score);
                if (score >= .88 && (best is null || score > best.Score))
                    best = new(shape.Line, test, score);
            }
        }
        return best;
    }

    public static double Similarity(byte[] a, byte[] b) => Similarity(a, Norm(a), b, Norm(b));
    private static int Norm(ReadOnlySpan<byte> a)
    {
        var sum = 0;
        foreach (var v in a) sum += v * v;
        return sum;
    }

    private static double Similarity(ReadOnlySpan<byte> a, int an, ReadOnlySpan<byte> b, int bn)
    {
        if (an == 0 || bn == 0 || a.Length != b.Length)
            return 0;
        var dot = 0;
        for (var i = 0; i < a.Length; i++) dot += a[i] * b[i];
        return dot / Math.Sqrt((double)an * bn);
    }
}

internal sealed record VisualMatch(string Line, PixelBox Box, double Score);
internal sealed record LearnedShape(string Line, PixelBox Box, byte[] Pixels, int Confirmed, int? Boundary);
internal sealed record AdSample(string Line, PixelBox Box, byte[]? Pixels, int? Boundary);
internal sealed record DetectedLine(string Text, PixelBox Box);

internal static class OcrInput
{
    // The detector uses a 480-wide grid. At 2x, the observed 16–20 cell
    // glyphs remain 32–40 px tall. Keep tiny or uncertain rows at camera size.
    public static (int Width, int Height) Size(PixelBox source, PixelBox grid, int windowWidth,
        PixelBox? hint, bool original)
    {
        double scale = windowWidth < 840 ? 1.5 : 1;
        if (!original && windowWidth > 960 && (hint is null || hint.Value.Height >= 14))
            scale = Math.Min(scale, 2.0 * grid.Width / source.Width);
        scale = Math.Min(scale, 1500.0 / source.Width);
        return (Math.Max(1, (int)Math.Round(source.Width * scale)),
                Math.Max(1, (int)Math.Round(source.Height * scale)));
    }
}

// Both the full discovery pass and the regular wider pass have independent
// deadlines. A confirmed miss may suppress only an identical local crop.
internal sealed record OcrMiss(GrayBand Band, PixelBox Area, LearnedShape[] Templates)
{
    public bool CanReuseTemplates(GrayBand current, LearnedShape[] active)
    {
        if (!ReferenceEquals(active, Templates) || active.Length == 0) return false;
        foreach (var shape in active)
            if (!current.SameSearchPixels(Band, shape.Box)) return false;
        return true;
    }

    public bool CanReuseOcr(GrayBand current, PixelBox area) =>
        area.Fits(Area) && current.SamePixels(Band, area);
}

internal static class PromptPage
{
    public const double TemplateThreshold = .90;

    private static string Label(string value)
    {
        int first = 0, last = value.Length;
        while (first < last && !char.IsLetterOrDigit(value[first])) first++;
        while (last > first && !char.IsLetterOrDigit(value[last - 1])) last--;
        return value[first..last];
    }

    public static PageObservation Observe(IReadOnlyList<DetectedLine> lines, IReadOnlyList<string> keywords,
        GrayBand band)
    {
        PageObservation? best = null;
        foreach (var line in WithJoinedLines(lines))
        {
            var box = line.Box;
            if (!box.Fits(band.Bounds) || box.Height < 5 || box.Height > band.FullHeight / 8)
                continue;
            var label = Label(RecognitionDefaults.Normalize(line.Text));
            if (label.Length == 0 || label.Length > 64) continue;
            var exact = keywords.FirstOrDefault(k => label.Equals(k, StringComparison.OrdinalIgnoreCase));
            var prefix = exact is null ? keywords.FirstOrDefault(k => label.Length > k.Length && label.Length <= k.Length + 6 &&
                label.StartsWith(k, StringComparison.OrdinalIgnoreCase) &&
                // Require a boundary for Latin phrases; CJK has no word spaces.
                (k[^1] > 127 || label[k.Length] > 127 || !char.IsLetterOrDigit(label[k.Length]) ||
                 line.Text.Contains(k + " ", StringComparison.OrdinalIgnoreCase))) : null;
            var similar = exact is null && prefix is null
                ? keywords.FirstOrDefault(k => SimilarPrefix(label, k)) : null;
            var quiet = (prefix is not null || similar is not null) && band.HasQuietMargins(box);
            var corrected = quiet ? similar : null;
            var keyword = exact ?? prefix ?? corrected;
            if (keyword is null) continue;
            var pixels = band.Shape(box);
            if (corrected is not null && pixels is null) continue;
            var boundary = band.BoundaryBefore(box);
            var strong = exact is not null || (prefix is not null && quiet && boundary is { } step &&
                box.Y - step * band.FullHeight / 1000 <= box.Height * 4);
            if (best is { Immediate: true } || best is not null && !strong) continue;
            best = new(ObservedPage.Ad, keyword, box, new(keyword, box, pixels, boundary),
                corrected is null ? "OCR" : "OCR · 近似提示", SwipeMethod.SmartOcr, strong);
            if (exact is not null) return best;
        }
        return best ?? new(ObservedPage.Unknown);
    }

    // A decorative glyph can be merged into a line and OCR may misread a
    // character. Be strict about the prefix and only allow weak evidence.
    private static bool SimilarPrefix(string label, string keyword)
    {
        if (keyword.Length < 4 || keyword.All(c => c <= 127) ||
            label.Length < keyword.Length || label.Length > keyword.Length + 7)
            return false;
        for (var start = 0; start <= 1; start++)
        {
            var text = label.AsSpan(start);
            if (!text.StartsWith(keyword.AsSpan(0, 2), StringComparison.OrdinalIgnoreCase)) continue;
            for (var length = keyword.Length; length <= Math.Min(text.Length, keyword.Length + 1); length++)
            {
                var a = text[..length];
                var b = keyword.AsSpan();
                if (a.Length > b.Length) { var swap = a; a = b; b = swap; }
                var i = 0;
                while (i < a.Length && char.ToUpperInvariant(a[i]) == char.ToUpperInvariant(b[i])) i++;
                if (i == a.Length) return true;
                if (a.Length == b.Length && keyword.Length < 5) continue;
                if (a[(i + (a.Length == b.Length ? 1 : 0))..].Equals(b[(i + 1)..], StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }
        return false;
    }

    private static IEnumerable<DetectedLine> WithJoinedLines(IReadOnlyList<DetectedLine> lines)
    {
        foreach (var line in lines) yield return line;
        // Some OCR blocks split a prompt at spaces. Check only adjacent boxes.
        foreach (var a in lines.Take(48))
            foreach (var b in lines.Take(48))
            {
                if (b.Box.X <= a.Box.X || a.Text.Length + b.Text.Length > 64 ||
                    Math.Abs(a.Box.CenterY - b.Box.CenterY) > Math.Min(a.Box.Height, b.Box.Height) / 3 ||
                    b.Box.X - a.Box.Right < -2 || b.Box.X - a.Box.Right > Math.Min(a.Box.Height, b.Box.Height))
                    continue;
                yield return new(a.Text + " " + b.Text, a.Box.Union(b.Box));
            }
    }

    public static PageObservation FromTemplate(VisualMatch? match) =>
        match is { Score: >= TemplateThreshold } ? new(ObservedPage.Ad, match.Line, match.Box,
            Source: $"模板 {match.Score:0.00}", Method: SwipeMethod.SmartTemplate, Immediate: true)
            : new(ObservedPage.Unknown);
}

internal static class AdaptiveLayout
{
    public static string Key(string package, int width, int height, IReadOnlyList<string> keywords) =>
        $"{package}:{width}x{height}:{string.Join(',', keywords.Select(k => k.ToUpperInvariant()).Distinct().Order(StringComparer.Ordinal))}";

    public static PixelBox Discovery(PixelBox window) => new(0, window.Height * 2 / 3,
        window.Width, window.Height - window.Height * 2 / 3);

    public static PixelBox ForFrame(PixelBox window, PixelBox discovery, PixelBox focus,
        bool fullDue, bool discoveryDue, PixelBox? verification) =>
        fullDue ? window : verification is { } check ? check.Union(focus) : discoveryDue ? discovery : focus;
}

internal sealed class LayoutProfile
{
    public const int Warmup = 30;
    public const int VotesPerShape = 3;
    public int Confirmed { get; set; }
    public List<int> Boundaries { get; set; } = [];
    public List<LearnedShape> Shapes { get; set; } = [];

    public int? CommonBoundary()
    {
        if (Boundaries.Count < 3)
            return null;
        var ordered = Boundaries.Order().ToArray();
        var best = Array.Empty<int>();
        foreach (var center in ordered)
        {
            var cluster = ordered.Where(v => Math.Abs(v - center) <= 4).ToArray();
            if (cluster.Length > best.Length)
                best = cluster;
        }
        return best.Length >= 3 && best.Length * 2 > ordered.Length ? best[best.Length / 2] : null;
    }

    public void Learn(AdSample sample)
    {
        Confirmed++;
        if (sample.Boundary is { } boundary)
        {
            Boundaries.Add(boundary);
            if (Boundaries.Count > 48)
                Boundaries.RemoveAt(0);
        }
        var pixels = sample.Pixels ?? [];
        var nearby = Shapes.FindIndex(s => s.Line == sample.Line &&
            Math.Abs(s.Box.X - sample.Box.X) <= GrayBand.SearchX &&
            Math.Abs(s.Box.Y - sample.Box.Y) <= GrayBand.SearchY &&
            Math.Abs(s.Box.Width - sample.Box.Width) <= Math.Max(3, s.Box.Width / 16) &&
            Math.Abs(s.Box.Height - sample.Box.Height) <= Math.Max(2, s.Box.Height / 12) &&
            s.Pixels.Length == pixels.Length &&
            (pixels.Length == 0 || GrayBand.Similarity(s.Pixels, pixels) >= PromptPage.TemplateThreshold));
        if (nearby >= 0)
        {
            var old = Shapes[nearby];
            Shapes.RemoveAt(nearby);
            Shapes.Add(old with { Confirmed = old.Confirmed + 1 });
            return;
        }
        if (Shapes.Count >= 20)
        {
            var weakest = Shapes.FindIndex(s => s.Confirmed < VotesPerShape);
            Shapes.RemoveAt(Math.Max(weakest, 0));
        }
        Shapes.Add(new(sample.Line, sample.Box, pixels, 1, sample.Boundary));
    }

    public LearnedShape[] Active() => Confirmed >= Warmup
        ? Shapes.Where(s => s.Confirmed >= VotesPerShape && s.Pixels.Length == GrayBand.ShapeSize).OrderByDescending(s => s.Confirmed).Take(10).ToArray()
        : [];

    public PixelBox Focus(PixelBox window)
    {
        var common = CommonBoundary();
        var proven = Shapes.Where(s => s.Confirmed >= 2 && s.Box.Fits(window)).ToArray();
        var best = proven.OrderByDescending(s => s.Boundary is { } b && common is { } c && Math.Abs(c - b) <= 6)
            .ThenByDescending(s => s.Confirmed).FirstOrDefault();
        if (best is null) return AdaptiveLayout.Discovery(window);
        var focus = best.Box.Grow(16, 12, window);
        // Include nearby variants while keeping distant ones on the template /
        // discovery paths; a rare boundary never becomes a hard cutoff.
        foreach (var shape in proven)
            if (shape.Box.Fits(best.Box.Grow(48, 24, window)))
                focus = focus.Union(shape.Box.Grow(16, 12, window));
        return focus;
    }
}

[JsonSerializable(typeof(Dictionary<string, LayoutProfile>))]
internal partial class AdaptiveProfileJson : JsonSerializerContext;
