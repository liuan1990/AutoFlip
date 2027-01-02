namespace AutoFlip;

// Track ordinary UI text the target itself shows from one observation to the
// next. The text and gray patches live only for this foreground session.
internal sealed class TransitionEvidence
{
    private sealed record Anchor(string Text, PixelBox Box, byte[] Pixels);
    private Anchor[] _previous = [], _stable = [], _hidden = [];
    private long _previousAt, _stableAt;
    private bool _scrolled;

    public PixelBox IncludeAnchors(PixelBox area, long now) => now - _stableAt > 15_000 ? area :
        _stable.Aggregate(area, (box, anchor) => box.Union(anchor.Box));

    public PixelBox VerifyArea(PixelBox prompt, PixelBox window) =>
        _hidden.Aggregate(prompt, (box, anchor) => box.Union(anchor.Box)).Grow(16, 12, window);

    public void ObserveNormal(IReadOnlyList<DetectedLine> lines, GrayBand band, long now)
    {
        var current = new List<Anchor>(12);
        foreach (var line in lines.OrderByDescending(l => l.Box.Bottom).Take(40))
        {
            var text = RecognitionDefaults.Normalize(line.Text);
            if (text.Length is < 2 or > 36 || !text.Any(char.IsLetter) || band.Shape(line.Box) is not { } pixels)
                continue;
            current.Add(new(text, line.Box, pixels));
            if (current.Count == 12) break;
        }
        if (now - _previousAt <= 7_000)
        {
            var agreeing = current.Where(a => _previous.Any(b => SameLine(a.Text, a.Box, b) &&
                GrayBand.Similarity(a.Pixels, b.Pixels) >= .88)).Take(5).ToArray();
            if (agreeing.Length > 0)
            {
                _stable = agreeing;
                _stableAt = now;
            }
        }
        _previous = current.ToArray();
        _previousAt = now;
    }

    public void Begin(GrayBand band, PixelBox prompt, long now)
    {
        _scrolled = false;
        _hidden = now - _stableAt > 15_000 ? [] : _stable.Where(a =>
            a.Box.Fits(band.Bounds) && !Overlaps(a.Box, prompt) &&
            (band.Shape(a.Box) is not { } current || GrayBand.Similarity(a.Pixels, current) < .72)).ToArray();
    }

    public void MarkScrolled() => _scrolled = true;
    public void ClearScroll() => _scrolled = false;

    public PageObservation AfterGesture(IReadOnlyList<DetectedLine> lines, PixelBox area, PixelBox prompt)
    {
        if (!prompt.Fits(area)) return new(ObservedPage.Unknown);
        if (_scrolled || _hidden.Any(a => a.Box.Fits(area) && lines.Any(l =>
                SameLine(RecognitionDefaults.Normalize(l.Text), l.Box, a))))
            return new(ObservedPage.Playback, Source: _scrolled ? "页面滚动" : "界面元素恢复");
        return new(ObservedPage.Clear);
    }

    private static bool SameLine(string text, PixelBox box, Anchor a) => text == a.Text &&
        Math.Abs(box.CenterX - a.Box.CenterX) <= 8 && Math.Abs(box.CenterY - a.Box.CenterY) <= 6;

    private static bool Overlaps(PixelBox a, PixelBox b) =>
        a.X < b.Right && a.Right > b.X && a.Y < b.Bottom && a.Bottom > b.Y;
}
