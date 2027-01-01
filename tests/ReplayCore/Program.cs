using AutoFlip;

if (args.Length != 1)
    throw new ArgumentException("Pass the local directory containing the eight numbered .grid files.");

static void Check(bool passed, string message)
{
    if (!passed) throw new InvalidOperationException(message);
}

var files = args[0];
var keyword = new[] { RecognitionDefaults.Keyword };
var prompt = "上滑继续看短剧";
var bright = new PixelBox(188, 1019, 130, 20);
var right = new PixelBox(168, 1021, 120, 19);
var early = new PixelBox(194, 976, 109, 18);
var playbackLine = new DetectedLine("选集 · 已完结 · 全115集", new(42, 1009, 185, 24));
var lines = new[]
{
    new DetectedLine("公上滑继迷续看短剧", bright), playbackLine, new("公上滑继迷续看短剧", bright),
    new("上滑继续看短剧会", right), new("会上滑继绩春矩剧", early), new(prompt, right),
    new("上滑继续看短剧 公", right), new("上滑继续着短剧 会", right)
};
var expected = new[]
{
    ObservedPage.Ad, ObservedPage.Playback, ObservedPage.Ad, ObservedPage.Ad,
    ObservedPage.Ad, ObservedPage.Ad, ObservedPage.Ad, ObservedPage.Ad
};
var bands = Enumerable.Range(1, 8).Select(i => new GrayBand(new(0, 834, 480, 222), 1056,
    File.ReadAllBytes(Path.Combine(files, $"{i}.grid")))).ToArray();
var pages = bands.Select((band, i) => HongguoPage.Observe([lines[i]], keyword, band, true, null)).ToArray();
for (var i = 0; i < pages.Length; i++)
{
    var page = pages[i];
    Check(page.Kind == expected[i], $"Image {i + 1}: expected {expected[i]}, got {page.Kind}");
    Console.WriteLine($"{i + 1}: {page.Kind}, boundary={page.Sample?.Boundary}, prompt={page.Line}");
}
Check(pages[4].Sample?.Boundary is >= 892 and <= 898, "Outlier boundary was not reproduced");
var profile = new LayoutProfile();
var samples = pages.Select(p => p.Sample).OfType<AdSample>().ToArray();

SwipeDecision Confirm(SwipeEpisode episode, PageObservation ad, long now)
{
    var first = episode.Observe(ad, now);
    if (ad.Immediate)
        Check(first == SwipeDecision.Swipe, "Strong evidence should swipe on the first frame");
    else
    {
        Check(first == SwipeDecision.None && episode.NeedsFreshOcr, "Weak candidates need full OCR");
        Check(episode.Observe(ad, now + 500) == SwipeDecision.Swipe, "Two ad frames should swipe");
    }
    episode.BeginSwipe();
    episode.FinishGesture(now + 750, true, 2_000);
    Check(episode.Observe(pages[1], now + 1_000) == SwipeDecision.None, "One playback frame must not confirm");
    return episode.Observe(pages[1], now + 1_500);
}

for (var i = 0; i < LayoutProfile.Warmup; i++)
{
    var episode = new SwipeEpisode();
    var sample = samples[i % samples.Length];
    Check(Confirm(episode, new(ObservedPage.Ad, sample.Line, sample.Box, sample), 1_000) == SwipeDecision.Verified,
        "Only confirmed return to playback can train");
    profile.Learn(episode.Sample!);
    if (i < LayoutProfile.Warmup - 1)
        Check(profile.Active().Length == 0, "No templates before warmup");
}
var serialized = System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, LayoutProfile> { ["red"] = profile },
    AdaptiveProfileJson.Default.DictionaryStringLayoutProfile);
profile = System.Text.Json.JsonSerializer.Deserialize(serialized,
    AdaptiveProfileJson.Default.DictionaryStringLayoutProfile)!["red"];
Check(profile.CommonBoundary() is >= 927 and <= 932, $"Wrong dominant boundary: {profile.CommonBoundary()}");
Check(profile.Active().Length >= 2, "Distinct layouts should activate");
var focus = profile.Focus(bands[0].Bounds, 1056);
Check(focus.Width < bands[0].Bounds.Width && !early.Fits(focus),
    "Confirmed lines should narrow the ROI without including the exceptional layout");
var routine = new ScanPolicy(false, false, true);
var mandatory = new ScanPolicy(true, true, true);
var waiting = new ScanPolicy(false, false, false);
var playing = routine with { Playback = new PlaybackReference(bands[1]) };
Check(playing.Choose(bands[1], focus, null) is { Area: null, Unchanged: true } &&
    (playing with { WideDue = true }).Choose(bands[1], focus, null).Area == bands[1].Bounds &&
    (playing with { RequireWide = true }).Choose(bands[1], focus, null).Area == bands[1].Bounds,
    "A playback reference must never cancel periodic checks or verification");
var fullSize = new PixelBox(0, 2502, 1440, 666);
var wideInput = OcrInput.Size(fullSize, bands[1].Bounds, 1440, null, false);
Check(wideInput == (960, 444) &&
    OcrInput.Size(fullSize, bands[1].Bounds, 1440, null, true) == (1440, 666) &&
    OcrInput.Size(fullSize, bands[1].Bounds, 1440, right with { Height = 10 }, false) == (1440, 666),
    "Wide recovery and small letters must retain full resolution");
Console.WriteLine($"Routine wide OCR: {wideInput.Width}x{wideInput.Height}; recovery: 1440x666");
var deviceBoxes = new PixelBox[]
{
    new(166,1020,151,17), playbackLine.Box, new(166,1020,151,17), new(171,1022,136,16),
    new(173,976,133,18), new(170,1022,116,16), new(170,1022,138,16), new(170,1022,138,16)
};
for (int i = 0; i < bands.Length; i++)
{
    var band = bands[i];
    var choice = routine.Choose(band, focus, null);
    var devicePage = HongguoPage.Observe([lines[i] with { Box = deviceBoxes[i] }], keyword, band, true, null);
    if (i == 1)
    {
        Check(choice.CheckPlaybackIcons && devicePage.Kind == ObservedPage.Playback &&
            !mandatory.Choose(band, focus, null).CheckPlaybackIcons, "Icon bypass is only allowed during monitoring");
    }
    else
    {
        var area = waiting.Choose(band, focus, null).Area;
        Check(!choice.CheckPlaybackIcons && area is { } box && deviceBoxes[i].Fits(box) &&
              box.Width * box.Height < band.Bounds.Width * band.Bounds.Height / 4,
            $"Prompt {i+1} must get a small, immediate OCR crop even during the timer gap");
        Check(new SwipeEpisode().Observe(devicePage, 1000) == SwipeDecision.Swipe,
            $"Prompt {i+1} must swipe immediately after OCR: {devicePage}");
        var grid = area!.Value;
        var size = OcrInput.Size(new(0, 0, grid.Width * 3, grid.Height * 3), grid, 1440, choice.Hint, false);
        Check(playing.Choose(band, focus, null).Area == area &&
            size.Height * deviceBoxes[i].Height / grid.Height >= 28,
            $"Frame {i+1} was suppressed or text shrank too far");
        Console.WriteLine($"First-frame OCR {i+1}: {size.Width}x{size.Height} source={grid.X*3},{grid.Y*3},{grid.Width*3},{grid.Height*3}");
    }
    Check(mandatory.Choose(band, focus, null).Area == band.Bounds, "Recovery must cover the entire footer");
    var file = Path.Combine(files, $"{i+1}.rail");
    if (!File.Exists(file)) continue;
    var rail = PlaybackIcons.Region(1056);
    var pixels = File.ReadAllBytes(file);
    Check(PlaybackIcons.Match(new(rail, 1056, pixels)) == (i == 1), $"Unexpected icon match on image {i+1}");
    if (i != 1) continue;
    foreach (int dy in new[] { -60, 50 })
    {
        var shifted = new byte[pixels.Length];
        Array.Copy(pixels, Math.Max(0, -dy)*80, shifted, Math.Max(0, dy)*80, pixels.Length - Math.Abs(dy)*80);
        Check(PlaybackIcons.Match(new(rail, 1056, shifted)), "Vertically shifted icons should still match");
    }
    foreach (int row in new[] { 95, 189 })
    {
        var masked = pixels.ToArray();
        Array.Clear(masked, row*80, 64*80);
        Check(!PlaybackIcons.Match(new(rail, 1056, masked)), "One icon alone must not suppress OCR");
    }
}
var threshold = new VisualMatch(prompt, right, .90, true);
// Replay a stationary false candidate for ten seconds, followed by a real
// prompt in exactly the same place. Supply OCR misses, not cached predictions.
var stationary = bands[0];
var missHint = stationary.LocatePrompt()!.Value;
MissedRow? lastMiss = null;
var wideAt = -2000;
var retryWide = false;
int ocrCalls = 0, wideCalls = 0;
for (var ms = 0; ms < 10_000; ms += 500)
{
    var choice = new ScanPolicy(retryWide, ms - wideAt >= 2000, true, lastMiss).Choose(stationary, focus, null);
    if (choice.Area is null)
    {
        Check(choice.Unchanged && ms - wideAt < 2000, "Do not skip before a wide miss or beyond the deadline");
        continue;
    }
    ocrCalls++;
    var full = choice.Area == stationary.Bounds;
    if (full) { wideAt = ms; wideCalls++; }
    retryWide = !full;
    lastMiss = MissedRow.AfterOcr(lastMiss, stationary, choice.Hint, full, ObservedPage.Unknown);
}
Check(ocrCalls == 6 && wideCalls == 5 && lastMiss is { WideChecked: true },
    "Expected one narrow recognition and five periodic full scans");
var cached = routine with { Miss = lastMiss };
var changedInk = File.ReadAllBytes(Path.Combine(files, "1.grid"));
for (var y = missHint.CenterY - 2; y <= missHint.CenterY + 2; y++)
for (var x = missHint.CenterX - 3; x <= missHint.CenterX + 3; x++)
    changedInk[(y - stationary.Bounds.Y) * 480 + x] ^= 255;
var changed = new GrayBand(stationary.Bounds, 1056, changedInk);
Check(changed.LocatePrompt() == missHint && cached.Choose(changed, focus, null).Area is not null,
    "New ink inside identical bounds must immediately break suppression");
Check(cached.Choose(bands[4], focus, null).Area is not null &&
    cached.Choose(stationary, focus, threshold with { Score = .89 }).Area is not null &&
    !(cached.Choose(stationary, focus, threshold).Unchanged) &&
    (cached with { RequireWide = true }).Choose(stationary, focus, null).Area == stationary.Bounds &&
    MissedRow.AfterOcr(lastMiss, stationary, missHint, true, ObservedPage.Blocked) is null,
    "Never suppress new, borderline, blocked, verification or retry evidence");
Console.WriteLine($"Unchanged OCR miss: {ocrCalls} OCR calls ({wideCalls} wide) in 20 frames, new ink scanned immediately.");
Check(mandatory.Choose(bands[3], focus, threshold).Area is null &&
    new SwipeEpisode().Observe(HongguoPage.FromTemplate(threshold), 1000) == SwipeDecision.Swipe &&
    waiting.Choose(bands[3], focus, threshold with { Score = .899 }).Area is not null &&
    HongguoPage.FromTemplate(threshold with { Score = .899 }).Kind == ObservedPage.Unknown,
    "A due OCR must not delay a .90 template; a .899 match must go through OCR");
Check(HongguoPage.Observe([new("继续看短剧", new(222,1020,96,17)), new("上滑",new(188,1020,34,17))],
    keyword, bands[0], true, null).Immediate, "Two adjacent fragments should form a prompt");
Check(HongguoPage.Observe([playbackLine, lines[0]], keyword, bands[0], true, null).Kind == ObservedPage.Unknown,
    "Conflicting OCR evidence should not swipe");
Check(HongguoPage.Observe([new("会上滑继续观看",right)], keyword, bands[5], false, null).Immediate,
    "An arrow attached to a different prompt suffix should not hide the keyword");
var translated = File.ReadAllBytes(Path.Combine(files, "1.grid"));
Array.Copy(translated, 0, translated, 1, translated.Length - 1);
Check(new GrayBand(bands[0].Bounds, 1056, translated).Match(profile.Active(), true) is {Score: >= .90},
    "One grid cell of horizontal motion should not require OCR");
Console.WriteLine($"30 simulated confirmations: {profile.Active().Length} templates, dominant boundary={profile.CommonBoundary()}‰");

var holdout = new LayoutProfile();
for (var i = 0; i < LayoutProfile.Warmup; i++)
    holdout.Learn(pages[i % 2 == 0 ? 0 : 5].Sample!);
Check(HongguoPage.FromTemplate(bands[2].Match(holdout.Active(), true)).Kind == ObservedPage.Ad &&
      HongguoPage.FromTemplate(bands[6].Match(holdout.Active(), true)).Kind == ObservedPage.Ad &&
      bands[3].Match(holdout.Active(), true) is { Blocked: true, Score: >= .94 },
    "Known templates must recognize held-out footage and the darkened prompt");

foreach (var i in new[] { 0, 1, 2, 3, 5, 6, 7 })
{
    var match = bands[i].Match(profile.Active(), true);
    var actual = HongguoPage.FromTemplate(match).Kind;
    Check(actual == (i == 1 ? ObservedPage.Unknown : ObservedPage.Ad), $"Image {i + 1}: template returned {actual}");
    Console.WriteLine($"template {i + 1}: {actual}, score={match?.Score:0.000}");
}
var templates = profile.Active();
var idleFrame = bands[1];
var reference = new PlaybackReference(idleFrame, templates);
Check(idleFrame.Match(templates, true) is null && reference.CanReuseMiss(idleFrame, templates) &&
    !reference.CanReuseMiss(idleFrame, templates.ToArray()) &&
    !reference.CanReuseMiss(idleFrame, []),
    "Reuse requires confirmed playback, a miss and the same active template snapshot");
Check(bands.Where((_, i) => i != 1).All(b => !reference.CanReuseMiss(b, templates)),
    "No ad in the replay can reuse a playback template miss");
GrayBand AlterPlaybackPixel(int x, int y)
{
    var data = File.ReadAllBytes(Path.Combine(files, "2.grid"));
    data[(y - idleFrame.Bounds.Y) * idleFrame.Bounds.Width + x] ^= 1;
    return new(idleFrame.Bounds, idleFrame.FullHeight, data);
}
var corner = templates[0].Box.Grow(4, 3, idleFrame.Bounds);
Check(!reference.CanReuseMiss(AlterPlaybackPixel(corner.Right - 1, corner.Bottom - 1), templates) &&
    !reference.CanReuseMiss(AlterPlaybackPixel(corner.X, corner.Y), templates) &&
    reference.CanReuseMiss(AlterPlaybackPixel(idleFrame.Bounds.X, idleFrame.Bounds.Y), templates),
    "One changed pixel at the edge of an offset search must invalidate the miss");
static double TimeMicroseconds(Action check, int count)
{
    for (var n = 0; n < 100; n++) check();
    var timer = System.Diagnostics.Stopwatch.StartNew();
    for (var n = 0; n < count; n++) check();
    return timer.Elapsed.TotalMicroseconds / count;
}
var searchTime = TimeMicroseconds(() => idleFrame.Match(templates, true), 2_000);
var reuseTime = TimeMicroseconds(() => reference.CanReuseMiss(idleFrame, templates), 20_000);
Console.WriteLine($"Desktop template stage ({templates.Length} styles, stationary playback): {searchTime:F1} us search, {reuseTime:F1} us exact comparison.");
var retry = new SwipeEpisode();
var now = 1_000L;
var ad = pages[0];
retry.Observe(ad, now);
for (var i = 0; i < SwipeEpisode.MaxAttempts; i++)
{
    Check(retry.Observe(ad, now + 500) == SwipeDecision.Swipe, $"Should allow attempt {i + 1}");
    retry.BeginSwipe();
    retry.FinishGesture(now + 750, true, 500);
    retry.Observe(ad, now + 1_200);
    now += 2_800;
}
Check(retry.Observe(ad, now + 500) != SwipeDecision.Swipe && retry.Phase == SwipePhase.Suspended,
    "Fourth swipe must be blocked");
Check(retry.Observe(pages[3], now + 1_000) == SwipeDecision.None, "A popup is not success");
retry.LoseFrame();
Check(retry.Observe(pages[1], now + 1_500) == SwipeDecision.None, "A failed capture cannot confirm playback");
Check(retry.NeedsFreshOcr && retry.Observe(pages[1], now + 2_000) == SwipeDecision.Verified &&
      retry.Observe(ad, now + 2_500) == SwipeDecision.Swipe, "A suspended episode must re-arm after playback");
Check(RecognitionDefaults.MigrateKeywords("上滑继续观看") == keyword[0] &&
      RecognitionDefaults.MigrateKeywords("下一章,继续阅读") == "下一章,继续阅读",
    "Only the legacy default should migrate");
Check(HongguoPage.Observe([new("上滑继承月影剧", early)], keyword, bands[4], true, null).Kind == ObservedPage.Unknown,
    "Approximate text alone must not be enough to identify a prompt");

var popupMatch = bands[3].Match(holdout.Active(), true)!;
var popupPage = HongguoPage.Observe([lines[3]], keyword, bands[3], true, popupMatch);
var popupEpisode = new SwipeEpisode();
Check(pages[3].Sample is null, "Do not train from darkened prompts");
Check(popupEpisode.Observe(popupPage, 1_500) == SwipeDecision.Swipe, "A trusted template can swipe before a popup disappears");
popupEpisode.BeginSwipe();
popupEpisode.FinishGesture(1_800, true, 2_000);
Check(popupEpisode.Observe(pages[1], 2_000) == SwipeDecision.None && popupEpisode.VerifiedMethod is null,
    "A completed gesture and one playback frame cannot increment history");
Check(popupEpisode.Observe(pages[1], 2_500) == SwipeDecision.Verified &&
      popupEpisode.VerifiedMethod == SwipeMethod.SmartTemplate,
    "Playback must be credited to the initiating template, not to the verification OCR");
Check(popupEpisode.Observe(pages[1], 3_000) == SwipeDecision.None && popupEpisode.VerifiedMethod is null,
    "A verified episode must only count once");
var ocrEpisode = new SwipeEpisode();
var suspended = new SwipeEpisode();
suspended.Observe(pages[0], 1000);
suspended.BeginSwipe();
suspended.FinishGesture(1300, true, 500);
Check(suspended.Observe(new(ObservedPage.Unknown), 11000) == SwipeDecision.Exhausted &&
    suspended.CanRearmFromIcons(11500), "An expired episode must have a rearm route");
var controls = HongguoPage.Observe([], keyword, bands[1], true, null, recoveryIcons: true);
Check(controls.Kind == ObservedPage.Playback &&
    HongguoPage.Observe([lines[0]], keyword, bands[0], true, null, true).Kind == ObservedPage.Ad &&
    HongguoPage.Observe([lines[0], playbackLine], keyword, bands[0], true, null, true).Kind == ObservedPage.Unknown &&
    HongguoPage.Observe([], keyword, bands[1], false, null, true).Kind == ObservedPage.Unknown,
    "Recovery icons cannot overrule ad, conflicting or incomplete OCR");
suspended.Observe(controls, 11500);
suspended.LoseFrame();
suspended.Observe(controls, 12000);
Check(suspended.Phase == SwipePhase.Suspended &&
    suspended.Observe(controls, 12500) == SwipeDecision.None &&
    suspended.Phase == SwipePhase.Monitoring && suspended.VerifiedMethod is null &&
    suspended.Observe(pages[3], 13000) == SwipeDecision.Swipe,
    "Two fresh controls must rearm expired monitoring without counting or training");
Check(Confirm(ocrEpisode, pages[0], 1_000) == SwipeDecision.Verified &&
      ocrEpisode.VerifiedMethod == SwipeMethod.SmartOcr, "Smart OCR must be credited independently");

var totals = SwipeTotals.Decode("", 11);
foreach (var method in Enum.GetValues<SwipeMethod>())
    totals = totals.Add(method);
Check(SwipeTotals.Decode(totals.Encode(), 11) == new SwipeTotals(1, 1, 1, 1, 11) &&
      totals.Total == 15 && totals.Verified == 2 && totals.CompletedGestures == 2 &&
      SwipeTotals.Decode(default(SwipeTotals).Encode(), 11).Total == 0,
    "History snapshot must preserve attribution, prior totals, and explicit resets");
Console.WriteLine("State machine and history passed: popup template, verified return, bounded retries, attribution and migration.");

var phoneBounds = new PixelBox(0, 0, 1440, 3168);
Check(WindowObstruction.IsPassiveEdgeHandle(new(1408, 318, 32, 306), phoneBounds, 48) &&
      WindowObstruction.IsPassiveEdgeHandle(new(0, 318, 32, 306), phoneBounds, 48) &&
      !WindowObstruction.IsPassiveEdgeHandle(new(980, 100, 460, 2900), phoneBounds, 48) &&
      !WindowObstruction.IsPassiveEdgeHandle(new(730, 318, 32, 306), phoneBounds, 48),
      "Only collapsed handles at the edges should be ignored");

var gate = new CaptureGate();
for (var cycle = 0; cycle < 100_000; cycle++)
{
    long start = cycle * 4000L;
    var id = gate.TryStart(start);
    Check(id > 0 && gate.BeginCheck(id, start + 100) && !gate.FinishRecognition(id) &&
        gate.TryStart(start + 500) == 0, "A pending swipe must hold the frame slot after OCR ends");
    if (cycle % 2 == 0)
        gate.Cancel(); // switched apps or service unbound
    else
    {
        Check(!gate.Fresh(id, start + 2001), "A delayed root lookup must not dispatch");
        gate.Complete(id);
    }
    var newer = gate.TryStart(start + 2500);
    Check(!gate.Fresh(id, start + 2600) && !gate.Complete(id) && !gate.BeginCheck(id, start + 2600) &&
        !gate.FinishRecognition(id) && gate.IsCurrent(newer) && gate.FinishRecognition(newer),
        "Delayed callback stole a new frame or stalled polling");
}
Console.WriteLine("100000 cancel/timeout/late-callback sequences passed.");

for (var cycle = 0; cycle < 12_000; cycle++)
{
    var start = cycle * 4_000L;
    var id = gate.TryStart(start);
    var finishedOcr = start + (cycle % 3 == 0 ? 1_900 : 180);
    Check(gate.BeginText(id, finishedOcr) && !gate.FinishRecognition(id) &&
        !gate.BeginCheck(id, finishedOcr) && !gate.BeginText(id, finishedOcr),
        "Only one fallback may hold the frame after OCR releases its image");
    var deadline = Math.Min(start + CaptureGate.MaxSwipeAgeMs, finishedOcr + 350);
    Check(gate.TextDeadline == deadline, "Both wait time and frame age limit the fallback");
    switch ((cycle / 3) % 4)
    {
        case 0:
            Check(gate.EndText(id, deadline) && gate.BeginCheck(id, deadline) && !gate.FinishRecognition(id),
                "A timely fallback can transfer ownership to the gesture check");
            Check(gate.Complete(id), "Gesture check must release the frame");
            break;
        case 1:
            Check(!gate.EndText(id, deadline + 1) && gate.FinishRecognition(id),
                "A late text result must be discarded and release the frame");
            break;
        default:
            gate.Cancel();
            var next = gate.TryStart(start + 2_500);
            Check(gate.BeginText(next, start + 2_600) && !gate.EndText(id, deadline) &&
                !gate.FinishRecognition(id) && gate.EndText(next, start + 2_601) && gate.FinishRecognition(next),
                "A cancelled fallback must not overwrite the next fallback or release its frame");
            break;
    }
}
Console.WriteLine("12000 text fallback sequences passed: timely, expired and cancelled results.");

// Load a real v1 archive, then hold the loader and writer separately. Neither
// should prevent recognition from reading a coherent last-published snapshot.
var archive = Path.Combine(Path.GetTempPath(), $"autoflip-layout-replay-{Guid.NewGuid():N}.json");
var allowRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var writerEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var allowWrite = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
try
{
    File.WriteAllText(archive, serialized);
    var store = new AdaptiveProfileStore(() =>
    {
        allowRead.Task.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
        return archive;
    }, progress: (count, _) =>
    {
        if (count == LayoutProfile.Warmup + 5)
        {
            writerEntered.TrySetResult();
            allowWrite.Task.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
        }
    }, warning: message => throw new InvalidOperationException(message));
    try
    {
        var lesson = samples[0];
        Check(store.Snapshot is null && store.TryLearn("red", lesson),
            "A lesson can queue while disk is unavailable at startup");
        allowRead.TrySetResult();
        Check(SpinWait.SpinUntil(() => store.Snapshot is not null, TimeSpan.FromSeconds(5)),
            "Background load should publish the archive");
        var original = store.Snapshot!["red"];
        Check(original.Confirmed is LayoutProfile.Warmup or LayoutProfile.Warmup + 1 && original.Active().Length == templates.Length,
            "The deployed v1 archive must retain its learned templates");
        for (var i = 0; i < 5; i++)
            Check(store.TryLearn("red", lesson), $"Lesson {i + 2} should be queued");
        await writerEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var visible = store.Snapshot!["red"];
        Check(visible.Confirmed < LayoutProfile.Warmup + 5 &&
            original.Confirmed <= LayoutProfile.Warmup + 1 && store.TryLearn("red", lesson),
            "A blocked writer must not hold or mutate the reader snapshot");
    }
    finally
    {
        allowRead.TrySetResult();
        allowWrite.TrySetResult();
        await store.DisposeAsync();
    }
    using (var disk = File.OpenRead(archive))
    {
        var saved = System.Text.Json.JsonSerializer.Deserialize(disk,
            AdaptiveProfileJson.Default.DictionaryStringLayoutProfile)!["red"];
        Check(saved.Confirmed == LayoutProfile.Warmup + 7 && saved.Active().Length == templates.Length,
            "All queued lessons must persist in order in the existing schema");
    }

    File.WriteAllText(archive, """{"red":{"Confirmed":30,"Boundaries":null,"Shapes":null}}""");
    await using var damaged = new AdaptiveProfileStore(archive);
    Check(SpinWait.SpinUntil(() => damaged.Snapshot is not null, TimeSpan.FromSeconds(5)) &&
        damaged.Snapshot!["red"].Active().Length == 0 && damaged.Snapshot["red"].CommonBoundary() is null,
        "Damaged lists must not throw or prevent recognition");
}
finally
{
    File.Delete(archive);
    File.Delete(archive + ".tmp");
}
Console.WriteLine("Profile migration and ordered background persistence passed, including stalled I/O and damaged lists.");
