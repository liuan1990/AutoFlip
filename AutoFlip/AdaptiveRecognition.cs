using System.Globalization;
using System.Text;
using System.Text.Json.Serialization;

namespace AutoFlip;

internal static class RecognitionDefaults
{
    public const string Keyword = "上滑继续";
    public const string Region = "Auto";
    public const string Hongguo = "com.phoenix.read";
    public const int Interval = 1;

    public static string MigrateKeywords(string value) =>
        string.IsNullOrWhiteSpace(value) || value.Trim() == "上滑继续观看" ? Keyword : value;

    public static string Normalize(string value) =>
        string.Concat(value.Normalize(NormalizationForm.FormKC).Where(c =>
            !char.IsWhiteSpace(c) && char.GetUnicodeCategory(c) != UnicodeCategory.Format));

    public static string? MatchLine(string line, IReadOnlyList<string> keywords, bool hongguo)
    {
        if (hongguo)
            line = string.Concat(line.SkipWhile(c => !char.IsLetterOrDigit(c)));
        return keywords.FirstOrDefault(key => hongguo && key == Keyword
            ? line.StartsWith(key, StringComparison.Ordinal)
            : line.Contains(key, StringComparison.OrdinalIgnoreCase));
    }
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
        if (bounds != previous.Bounds || !template.Fits(bounds)) return false;
        var area = template.Grow(SearchX, SearchY, bounds);
        for (int y = area.Y; y < area.Bottom; y++)
            if (!Row(area, y).SequenceEqual(previous.Row(area, y))) return false;
        return true;
    }

    // Compare against the actual OCR miss, never against a rolling reference:
    // a slowly fading-in prompt must eventually break the match.
    public bool SameInk(GrayBand previous, PixelBox row)
    {
        if (previous.Bounds != bounds || !row.Fits(bounds)) return false;
        var remaining = Math.Max(3, row.Width * row.Height / 250);
        for (int y = row.Y; y < row.Bottom; y++)
        for (int x = row.X; x < row.Right; x++)
            if (Math.Abs(At(x, y) - previous.At(x, y)) >= 12 && --remaining < 0)
                return false;
        return true;
    }

    // Count the step into a dark, flat band in separate columns. A text line
    // or the progress bar on the playback page cannot train the model.
    public int? BoundaryBefore(PixelBox prompt)
    {
        var best = 0;
        int? boundary = null;
        var previousCandidate = -2;
        var candidateStart = 0;
        if (bounds.Width != GridWidth)
            return null;
        for (var y = Math.Max(bounds.Y + 5, fullHeight * 83 / 100);
             y <= Math.Min(bounds.Bottom - 4, Math.Min(prompt.Y - 5, fullHeight * 96 / 100)); y++)
        {
            var support = 0;
            var darkness = 0;
            for (var i = 1; i <= 24; i++)
            {
                var x = bounds.Width * i / 25;
                var below = Math.Max(At(x, y + 1), At(x, y + 3));
                if (below <= 14)
                    darkness++;
                if (below <= 14 && Math.Max(At(x, y - 2), At(x, y - 4)) - below >= 14)
                    support++;
            }
            if (darkness < 22 || support < 13)
                continue;
            if (previousCandidate != y - 1)
                candidateStart = y;
            previousCandidate = y;
            if (support > best)
            {
                best = support;
                boundary = candidateStart;
            }
        }
        return boundary is { } row ? (row * 1000 + fullHeight / 2) / fullHeight : null;
    }

    public int Brightness(PixelBox box)
    {
        if (!box.Fits(Bounds))
            return 0;
        Span<int> hist = stackalloc int[256];
        for (var y = box.Y; y < box.Bottom; y++)
            for (var x = box.X; x < box.Right; x++)
                hist[At(x, y)]++;
        return Percentile(hist, box.Width * box.Height, 92);
    }

    public bool OnDarkStrip(PixelBox box)
    {
        if (box.X - 24 < bounds.X || box.Right + 24 >= bounds.Right || !box.Fits(bounds))
            return false;
        // The arrow may sit immediately outside the text box on either side.
        return DarkMargin(box.X, -1) && DarkMargin(box.Right, 1);

        bool DarkMargin(int edge, int direction)
        {
            for (var start = 12; start <= 30; start += 18)
            {
                var outer = edge + direction * (start + 12);
                if (outer < bounds.X || outer >= bounds.Right) break;
                var dark = 0;
                for (var i = 1; i <= 3; i++)
                for (var d = start; d <= start + 12; d += 6)
                    if (At(edge + direction * d, box.Y + i * box.Height / 4) <= 35) dark++;
                if (dark >= 7) return true;
            }
            return false;
        }
    }

    // A compact run of ink between two dark margins is a crop hint, never
    // permission to swipe. Look outside the learned box on every frame.
    public PixelBox? LocatePrompt()
    {
        if (bounds.Width != GridWidth)
            return null;
        int bottom = 0, top = 0, left = GridWidth, right = 0, rows = 0;
        var start = Math.Max(bounds.Y, fullHeight * 87 / 100);
        for (var y = bounds.Bottom - 1; y >= start - 1; y--)
        {
            int ink = 0, first = GridWidth, last = 0;
            if (y >= start)
            {
                var lit = 0;
                for (var x = 40; x < 110 && lit < 3; x += 5)
                {
                    if (At(x, y) > 18) lit++;
                    if (At(GridWidth - x - 1, y) > 18) lit++;
                }
                if (lit < 3)
                {
                    for (var x = 110; x < GridWidth - 110; x++)
                    {
                        if (At(x, y) < 26) continue;
                        if (ink++ == 0) first = x;
                        last = x;
                    }
                }
            }
            if (ink >= 9)
            {
                if (rows++ == 0) bottom = y;
                top = y;
                left = Math.Min(left, first);
                right = Math.Max(right, last);
            }
            else if (rows > 0 && (top - y >= 2 || y < start))
            {
                var box = new PixelBox(left, top, right - left + 1, bottom - top + 1);
                if (rows >= 6 && box.Height <= 38 && box.Width is >= 52 and <= 248 &&
                    Math.Abs(box.CenterX - GridWidth / 2) <= 40)
                    return box;
                rows = right = 0;
                left = GridWidth;
            }
        }
        return null;
    }

    public const int ShapeWidth = 64;
    public const int ShapeHeight = 12;
    public const int ShapeSize = ShapeWidth * ShapeHeight;
    private const int SearchX = 4, SearchY = 3;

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
        var floor = low + (high - low) / 6;
        var range = high - floor;
        for (var i = 0; i < shape.Length; i++)
        {
            var v = Math.Clamp((shape[i] - floor) * 255 / range, 0, 255);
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

    public VisualMatch? Match(IReadOnlyList<LearnedShape> templates, bool hongguo)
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
                if (score >= HongguoPage.TemplateThreshold)
                    return new(shape.Line, test, score, hongguo && Brightness(test) < 76);
                if (score >= .88 && (best is null || score > best.Score))
                    best = new(shape.Line, test, score, false);
            }
        }
        return best is null ? null : best with { Blocked = hongguo && Brightness(best.Box) < 76 };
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

internal sealed record VisualMatch(string Line, PixelBox Box, double Score, bool Blocked);
internal sealed record LearnedShape(string Line, PixelBox Box, byte[] Pixels, int Confirmed, int? Boundary);
internal sealed record AdSample(string Line, PixelBox Box, byte[]? Pixels, int? Boundary);
internal sealed record DetectedLine(string Text, PixelBox Box);

internal readonly record struct OcrChoice(PixelBox? Area, bool CheckPlaybackIcons = false,
    PixelBox? Hint = null, bool Unchanged = false);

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

// Only a previous full OCR observation of playback may create this reference.
// It saves routine OCR when one of the right-hand controls is obscured.
internal sealed record PlaybackReference(GrayBand Band, LearnedShape[]? MissedTemplates = null)
{
    public bool CanReuseMiss(GrayBand current, LearnedShape[] templates)
    {
        if (templates.Length == 0 || !ReferenceEquals(templates, MissedTemplates)) return false;
        foreach (var template in templates)
            if (!current.SameSearchPixels(Band, template.Box)) return false;
        return true;
    }

    public bool StillPlaying(GrayBand current)
    {
        var bounds = current.Bounds;
        var y = Math.Max(bounds.Y, current.FullHeight * 94 / 100);
        return current.SameInk(Band, new(0, y, bounds.Width, bounds.Bottom - y));
    }
}

internal sealed record MissedRow(GrayBand Band, PixelBox Hint, bool WideChecked)
{
    public bool Matches(GrayBand band, PixelBox hint) =>
        hint == Hint && band.SameInk(Band, hint.Grow(5, 3, band.Bounds));

    public static MissedRow? AfterOcr(MissedRow? prior, GrayBand band, PixelBox? hint,
        bool wide, ObservedPage result)
    {
        if (hint is not { } row || result != ObservedPage.Unknown)
            return null;
        if (!wide) return new(band, row, false);
        return prior is not null && prior.Matches(band, row) ? prior with { WideChecked = true } : null;
    }
}

internal readonly record struct ScanPolicy(bool RequireWide, bool WideDue, bool OcrDue, MissedRow? Miss = null,
    PlaybackReference? Playback = null)
{
    public OcrChoice Choose(GrayBand band, PixelBox focus, VisualMatch? visual)
    {
        if (visual is { Score: >= HongguoPage.TemplateThreshold })
            return default;
        var candidate = band.LocatePrompt();
        if (RequireWide)
            return new(band.Bounds, Hint: candidate);
        if (candidate is { } hint)
        {
            if (visual is null && Miss is { WideChecked: true } && Miss.Matches(band, hint))
                return WideDue ? new(band.Bounds, Hint: hint) : new(null, Unchanged: true);
            // Include the animated arrow even when it is absent from this frame.
            var row = hint.Grow(24, 10, band.Bounds);
            return new(focus != band.Bounds && hint.Fits(focus) ? focus.Union(row) : row, Hint: hint);
        }
        if (WideDue)
            return new(band.Bounds);
        if (visual is not null)
            return new(visual.Box.Grow(24, 10, band.Bounds));
        if (OcrDue && Playback?.StillPlaying(band) == true)
            return new(null, Unchanged: true);
        return OcrDue ? new(focus, CheckPlaybackIcons: true) : default;
    }
}

internal static class HongguoPage
{
    public const double TemplateThreshold = .90;
    private const string ShortDrama = "上滑继续看短剧";

    private static string StripDecorations(string value)
    {
        int start = 0, end = value.Length;
        while (start < end && !char.IsLetterOrDigit(value[start])) start++;
        while (end > start && !char.IsLetterOrDigit(value[end - 1])) end--;
        return value[start..end];
    }

    private static string? PromptLabel(string value, IReadOnlyList<string> keywords, PixelBox box, GrayBand band,
        out bool exact)
    {
        var label = StripDecorations(value);
        exact = RecognitionDefaults.MatchLine(label, keywords, hongguo: true) is not null;
        if (!exact && keywords.Contains(RecognitionDefaults.Keyword) && label.Length is >= 5 and <= 13 &&
            label[0] is '公' or '会' && label.AsSpan(1).StartsWith(RecognitionDefaults.Keyword) &&
            band.OnDarkStrip(box))
        {
            label = label[1..];
            exact = true;
        }
        if (keywords.Contains(RecognitionDefaults.Keyword) && label.Length is >= 6 and <= 10 &&
            (exact || band.OnDarkStrip(box)))
        {
            // OCR can join the arrow to the line as one glyph (e.g. 公) and
            // misread a glyph inside the stock prompt. Anchor both ends.
            var start = label.IndexOf("上滑", StringComparison.Ordinal);
            var end = label.LastIndexOf('剧');
            if (start is 0 or 1 && end > start && end >= label.Length - 2)
            {
                var rest = label.AsSpan(start + 2, end - start - 1);
                for (var prefixLength = 1; prefixLength <= 3 && rest.Length >= prefixLength; prefixLength++)
                {
                    var suffix = rest[prefixLength..];
                    if (EditDistance(rest[..prefixLength], "继续") <= 1 &&
                        (EditDistance(suffix, "看短剧") <= 1 || (!exact && suffix.SequenceEqual("春矩剧"))))
                        return ShortDrama;
                }
            }
        }
        return exact ? label : null;
    }

    private static int EditDistance(ReadOnlySpan<char> a, ReadOnlySpan<char> b)
    {
        Span<int> row = stackalloc int[b.Length + 1];
        for (var j = 0; j < row.Length; j++) row[j] = j;
        for (var i = 1; i <= a.Length; i++)
        {
            var corner = row[0];
            row[0] = i;
            for (var j = 1; j < row.Length; j++)
            {
                var previous = row[j];
                row[j] = Math.Min(Math.Min(row[j - 1], previous) + 1, corner + (a[i - 1] == b[j - 1] ? 0 : 1));
                corner = previous;
            }
        }
        return row[^1];
    }

    public static PageObservation Observe(IEnumerable<DetectedLine> lines, IReadOnlyList<string> keywords,
        GrayBand band, bool fullScan, VisualMatch? match, bool recoveryIcons = false)
    {
        PageObservation? ad = null;
        var playback = false;
        const int width = GrayBand.GridWidth;
        foreach (var line in WithJoinedLines(lines))
        {
            var box = line.Box;
            if (!box.Fits(band.Bounds))
                continue;
            var value = RecognitionDefaults.Normalize(line.Text);
            if (fullScan && box.Y >= band.FullHeight * 89 / 100 && box.X < width * 45 / 100 &&
                box.Height <= band.FullHeight / 16 &&
                (StripDecorations(value).StartsWith("选集", StringComparison.Ordinal) ||
                 (value.Contains("已完结") && value.Contains('全') && value.EndsWith('集'))))
                playback = true;
            if (box.Y < band.FullHeight * 87 / 100 ||
                value.Length > 48 || box.Height > band.FullHeight / 14 ||
                Math.Abs(box.CenterX - width / 2) > width / 4 ||
                (ad is not null && box.CenterY < ad.Box.CenterY) ||
                PromptLabel(value, keywords, box, band, out var exact) is not { } label)
                continue;

            var brightness = band.Brightness(box);
            var dim = brightness < 76;
            var onStrip = Math.Abs(box.CenterX - width / 2) <= 40 &&
                          box.Width is >= 48 and <= 250 && box.Height is >= 7 and <= 38 &&
                          band.OnDarkStrip(box);
            // A dim prompt is actionable only with readable text and the
            // expected footer geometry. Never train from a darkened sample.
            var blocked = dim && !(exact && onStrip && brightness >= 26);
            var strong = onStrip && (exact || label == ShortDrama);
            if (ad is { Immediate: true } && !strong)
                continue;
            ad = new(blocked ? ObservedPage.Blocked : ObservedPage.Ad, label, box,
                dim ? null : new AdSample(label, box, band.Shape(box), band.BoundaryBefore(box)),
                dim ? "OCR · 暗化" : "OCR", SwipeMethod.SmartOcr, strong && !blocked);
        }
        var visual = FromTemplate(match);
        // Simultaneous ad and playback evidence is ambiguous, including when
        // one of the signals was found by the visual matcher.
        if (playback)
            return ad is null && visual.Kind == ObservedPage.Unknown
                ? new(ObservedPage.Playback, Source: "选集") : new(ObservedPage.Unknown);
        if (visual.Kind == ObservedPage.Ad && ad is not null &&
            Math.Abs(visual.Box.CenterX - ad.Box.CenterX) <= 16 &&
            Math.Abs(visual.Box.CenterY - ad.Box.CenterY) <= 8)
            return visual with { Sample = ad.Sample };
        if (recoveryIcons && fullScan && ad is null && match is null)
            return new(ObservedPage.Playback, Source: "播放控件恢复");
        return ad ?? visual;
    }

    // ML Kit sometimes separates the action and its suffix at a space.
    // Only combine adjacent fragments on the same baseline, in reading order.
    private static IEnumerable<DetectedLine> WithJoinedLines(IEnumerable<DetectedLine> lines)
    {
        var parts = new List<DetectedLine>();
        foreach (var line in lines)
        {
            yield return line;
            if (line.Text.Length > 12 || line.Box.Width > 220)
                continue;
            foreach (var other in parts)
            {
                var (a, b) = other.Box.X < line.Box.X ? (other, line) : (line, other);
                if (Math.Abs(a.Box.CenterY - b.Box.CenterY) > Math.Min(a.Box.Height, b.Box.Height) / 3 ||
                    b.Box.X - a.Box.Right is < -2 or > 12 ||
                    !RecognitionDefaults.Normalize(a.Text).Contains("上滑"))
                    continue;
                yield return new(a.Text + b.Text, a.Box.Union(b.Box));
            }
            if (parts.Count < 32) parts.Add(line);
        }
    }

    public static PageObservation FromTemplate(VisualMatch? match) =>
        match is { Score: >= TemplateThreshold } ? new(ObservedPage.Ad, match.Line, match.Box,
            Source: match.Blocked ? $"模板 {match.Score:0.00} · 有浮层" : $"模板 {match.Score:0.00}",
            Method: SwipeMethod.SmartTemplate, Immediate: true)
            : new(ObservedPage.Unknown);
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
        if (sample.Pixels is not { Length: GrayBand.ShapeSize } pixels)
            return;
        var nearby = Shapes.FindIndex(s => s.Line == sample.Line &&
            Math.Abs(s.Box.CenterX - sample.Box.CenterX) <= 8 &&
            Math.Abs(s.Box.CenterY - sample.Box.CenterY) <= 5 &&
            GrayBand.Similarity(s.Pixels, pixels) >= .79);
        if (nearby >= 0)
        {
            var old = Shapes[nearby];
            Shapes[nearby] = old with { Confirmed = old.Confirmed + 1 };
            return;
        }
        if (Shapes.Count >= 20)
        {
            var weakest = Shapes.FindIndex(s => s.Confirmed < VotesPerShape);
            if (weakest < 0)
                return;
            Shapes.RemoveAt(weakest);
        }
        Shapes.Add(new(sample.Line, sample.Box, pixels, 1, sample.Boundary));
    }

    public LearnedShape[] Active() => Confirmed >= Warmup
        ? Shapes.Where(s => s.Confirmed >= VotesPerShape).OrderByDescending(s => s.Confirmed).Take(10).ToArray()
        : [];

    public PixelBox Focus(PixelBox broad, int fullHeight)
    {
        var common = CommonBoundary();
        var proven = Shapes.Where(s => s.Confirmed >= VotesPerShape &&
                                      (common is null || s.Boundary is null || Math.Abs(common.Value - s.Boundary.Value) <= 6))
            .Select(s => s.Box)
            .Where(b => b.Fits(broad)).ToArray();
        if (proven.Length > 0)
            return proven.Aggregate((a, b) => a.Union(b)).Grow(12, 9, broad);
        if (common is { } boundary)
        {
            var top = Math.Clamp(boundary * fullHeight / 1000 - 5, broad.Y, broad.Bottom - 1);
            return new(broad.X, top, broad.Width, broad.Bottom - top);
        }
        return broad;
    }
}

[JsonSerializable(typeof(Dictionary<string, LayoutProfile>))]
internal partial class AdaptiveProfileJson : JsonSerializerContext;
