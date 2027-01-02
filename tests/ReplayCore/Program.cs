using AutoFlip;

static void Check(bool passed, string message)
{
    if (!passed) throw new InvalidOperationException(message);
}

var window = new PixelBox(0, 0, GrayBand.GridWidth, 1056);
var low = new PixelBox(172, 998, 120, 18);
var high = new PixelBox(42, 240, 105, 21);
var anchor = new DetectedLine("播放列表", new(31, 826, 72, 19));
var keywordsA = new[] { "上滑继续" };
var keywordsB = new[] { "下一章" };
var keyA = AdaptiveLayout.Key("sample.reader.a", 1440, 3168, keywordsA);
var keyB = AdaptiveLayout.Key("sample.reader.b", 1440, 3168, keywordsA);
Check(keyA != keyB && keyA != AdaptiveLayout.Key("sample.reader.a", 1440, 3168, keywordsB) &&
      keyA != AdaptiveLayout.Key("sample.reader.a", 1080, 2400, keywordsA),
    "Apps, window sizes and keyword sets must learn separately");

GrayBand Frame(PixelBox text, int? division = null, bool invert = false, bool dim = false)
{
    var pixels = new byte[window.Width * window.Height];
    for (var y = 0; y < window.Height; y++)
        Array.Fill(pixels, (byte)(invert ? 238 : division is { } edge && y < edge ? 99 : 10),
            y * window.Width, window.Width);
    for (var y = text.Y; y < text.Bottom; y++)
    for (var x = text.X; x < text.Right; x++)
        if ((x - text.X) % 9 is >= 2 and <= 4 || (y - text.Y) % 7 == 4)
            pixels[y * window.Width + x] = (byte)(invert ? 19 : dim ? 57 : 224);
    return new(window, window.Height, pixels);
}

var promptBand = Frame(low, 982);
var prompt = PromptPage.Observe([new("↑ 上滑继续", low)], keywordsA, promptBand);
var upperBand = Frame(high, invert: true);
var upper = PromptPage.Observe([new("下一章", high)], keywordsB, upperBand);
Check(prompt is { Kind: ObservedPage.Ad, Immediate: true, Sample.Pixels.Length: GrayBand.ShapeSize } &&
      upper is { Kind: ObservedPage.Ad, Immediate: true, Sample.Pixels.Length: GrayBand.ShapeSize },
    "Same OCR accepts independent top and bottom prompts in either polarity");
Check(PromptPage.Observe([new("他说，等一下再上滑继续看吧", low)], keywordsA, promptBand).Kind == ObservedPage.Unknown &&
      PromptPage.Observe([new("ContinueLater", low)], ["Continue"], promptBand).Kind == ObservedPage.Unknown,
    "Embedded subtitles and longer Latin words must not trigger");
Check(PromptPage.Observe([new("下一", new(42,240,63,21)), new("章", new(108,240,39,21))],
      keywordsB, upperBand).Kind == ObservedPage.Ad, "Adjacent fragments can restore an exact prompt");

var splitGlyph = PromptPage.Observe([new("会上滑继迷续观看", low)], keywordsA, promptBand);
Check(splitGlyph is { Kind: ObservedPage.Ad, Immediate: false } &&
      new SwipeEpisode().Observe(splitGlyph, 1_000) == SwipeDecision.None &&
      PromptPage.Observe([new("上滑继承月影", low)], keywordsA, promptBand).Kind == ObservedPage.Unknown,
    "Extra OCR glyphs on an isolated strip are weak evidence; a changed short keyword is not a match");

var regular = Frame(anchor.Box);
var evidence = new TransitionEvidence();
evidence.ObserveNormal([anchor], regular, 1_000);
evidence.ObserveNormal([anchor], regular, 1_500);
var episode = new SwipeEpisode();
Check(episode.Observe(prompt, 2_000) == SwipeDecision.Swipe, "A standalone prompt can act on its first frame");
evidence.Begin(promptBand, low, 2_000);
episode.BeginSwipe();
episode.FinishGesture(2_250, true, 500);
Check(evidence.AfterGesture([], window, low).Kind == ObservedPage.Clear &&
      episode.Observe(evidence.AfterGesture([], window, low), 2_500) == SwipeDecision.None &&
      episode.Observe(evidence.AfterGesture([anchor], window, low), 3_000) == SwipeDecision.None,
    "Gesture completion, a blank screen, and one restored anchor cannot count");
episode.LoseFrame();
Check(episode.Observe(evidence.AfterGesture([anchor], window, low), 3_500) == SwipeDecision.None &&
      episode.Observe(evidence.AfterGesture([anchor], window, low), 4_000) == SwipeDecision.Verified &&
      episode.VerifiedMethod == SwipeMethod.SmartOcr, "Verification needs two consecutive fresh confirmations");
Check(episode.Observe(evidence.AfterGesture([anchor], window, low), 4_500) == SwipeDecision.None,
    "One episode must count at most once");
var scrollOnly = new TransitionEvidence();
scrollOnly.Begin(upperBand, high, 2_000);
Check(scrollOnly.AfterGesture([], window, high).Kind == ObservedPage.Clear, "Prompt absence alone is not success");
scrollOnly.MarkScrolled();
Check(scrollOnly.AfterGesture([], AdaptiveLayout.Discovery(window), high).Kind == ObservedPage.Unknown &&
      scrollOnly.AfterGesture([], window, high).Kind == ObservedPage.Playback,
    "Even a real scroll cannot verify OCR that did not see the prompt region");

var onlyClear = new SwipeEpisode();
onlyClear.Observe(prompt, 2_000);
onlyClear.BeginSwipe();
onlyClear.FinishGesture(2_250, true, 500);
foreach (var now in new[] { 2_500, 3_000, 3_500 })
    Check(onlyClear.Observe(new(ObservedPage.Clear), now) == SwipeDecision.None,
        "Disappearing prompt must never count or train");
Check(onlyClear.Attempts == 0 && onlyClear.VerifiedMethod is null, "Monitoring can rearm after sustained absence");

var lessons = new[] { prompt.Sample!, upper.Sample! };
var profile = new LayoutProfile();
var otherProfile = new LayoutProfile();
for (var i = 0; i < LayoutProfile.Warmup; i++)
{
    profile.Learn(i == 4 ? lessons[0] with { Boundary = 870 } : lessons[0]);
    otherProfile.Learn(lessons[1]);
    if (i != LayoutProfile.Warmup - 1) Check(profile.Active().Length == 0, "Templates should wait for warmup");
}
var templates = profile.Active();
Check(templates.Length == 1 && otherProfile.Active().Length == 1 && profile.CommonBoundary() is >= 926 and <= 935 &&
      low.Fits(profile.Focus(window)) && high.Fits(otherProfile.Focus(window)) && profile.Focus(window).Width < 200,
    "Stable positions narrow the crop while one atypical boundary cannot shift the baseline");
var discovery = AdaptiveLayout.Discovery(window);
Check(high.Fits(AdaptiveLayout.ForFrame(window, discovery, profile.Focus(window), true, false, null)) &&
      AdaptiveLayout.ForFrame(window, discovery, profile.Focus(window), false, true, null) == discovery,
    "Periodic scans must recover moving or unseen prompts outside a learned crop");
var dim = Frame(low, 982, dim: true);
var hit = PromptPage.FromTemplate(dim.Match(templates));
Check(hit is { Kind: ObservedPage.Ad, Immediate: true } &&
      new SwipeEpisode().Observe(hit, 1_000) == SwipeDecision.Swipe &&
      PromptPage.FromTemplate(new("上滑继续", low, .899)).Kind == ObservedPage.Unknown,
    "A normalized dim template can swipe immediately; a borderline match needs OCR");
var miss = new OcrMiss(regular, window, templates);
Check(regular.Match(templates) is null && miss.CanReuseTemplates(regular, templates) &&
      miss.CanReuseOcr(regular, low) && !miss.CanReuseOcr(promptBand, low) &&
      !miss.CanReuseTemplates(promptBand, templates), "Only unchanged pixels may reuse a miss");

var adaptiveGrowth = new LayoutProfile();
for (var i = 0; i < LayoutProfile.Warmup; i++) adaptiveGrowth.Learn(lessons[0]);
var moved = lessons[0] with { Box = low with { X = low.X + 6 } };
for (var i = 0; i < LayoutProfile.VotesPerShape; i++) adaptiveGrowth.Learn(moved with { Pixels = null });
Check(adaptiveGrowth.Active().Length == 1, "A learned box without usable pixels must not activate a template");
for (var i = 0; i < LayoutProfile.VotesPerShape; i++) adaptiveGrowth.Learn(moved);
Check(adaptiveGrowth.Active().Length == 2, "A style that shifts beyond template search must learn its new position");
var mixed = new SwipeEpisode();
mixed.Observe(splitGlyph, 1_000);
Check(mixed.Observe(hit, 1_500) == SwipeDecision.Swipe, "Template should trigger after a weak OCR observation");
mixed.BeginSwipe();
mixed.FinishGesture(1_800, true, 500);
mixed.Observe(new(ObservedPage.Playback), 2_000);
Check(mixed.Observe(new(ObservedPage.Playback), 2_500) == SwipeDecision.Verified &&
      mixed.VerifiedMethod == SwipeMethod.SmartTemplate, "History must credit the actual trigger");

var retry = new SwipeEpisode();
for (var attempt = 0; attempt < SwipeEpisode.MaxAttempts; attempt++)
{
    var t = 1_000 + attempt * 3_600;
    var decision = retry.Observe(hit, t);
    if (attempt > 0)
    {
        Check(decision == SwipeDecision.None, "First frame of a retry cannot double-swipe");
        decision = retry.Observe(hit, t + 500);
    }
    Check(decision == SwipeDecision.Swipe, "Valid retry should reach dispatch");
    retry.BeginSwipe();
    retry.FinishGesture(t + 800, true, 500);
}
retry.Observe(hit, 12_000);
Check(retry.Phase == SwipePhase.Suspended, "Retries must stop at their cap");
Check(RecognitionDefaults.MigrateKeywords("上滑继续观看") == keywordsA[0] &&
      RecognitionDefaults.MigrateKeywords("下一章,继续阅读") == "下一章,继续阅读", "Preserve custom keywords");
var samples = lessons;
var serialized = System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, LayoutProfile> { [keyA] = profile, [keyB] = otherProfile },
    AdaptiveProfileJson.Default.DictionaryStringLayoutProfile);
Console.WriteLine("Generic recognition passed: two apps, mid-screen discovery, darkened template, subtitles, evidence and bounded retries.");
var totals = SwipeTotals.Decode("", 11);
foreach (var method in Enum.GetValues<SwipeMethod>())
    totals = totals.Add(method);
Check(SwipeTotals.Decode(totals.Encode(), 11) == new SwipeTotals(1, 1, 1, 1, 11) &&
      totals.Total == 15 && totals.Verified == 2 && totals.CompletedGestures == 2 &&
      SwipeTotals.Decode(default(SwipeTotals).Encode(), 11).Total == 0,
    "History snapshot must preserve attribution, prior totals, and explicit resets");
Console.WriteLine("History passed: attribution, old counts and reset.");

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

// Load a saved generic archive, then hold the loader and writer separately. Neither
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
        Check(store.Snapshot is null && store.TryLearn(keyA, lesson),
            "A lesson can queue while disk is unavailable at startup");
        allowRead.TrySetResult();
        Check(SpinWait.SpinUntil(() => store.Snapshot is not null, TimeSpan.FromSeconds(5)),
            "Background load should publish the archive");
        var original = store.Snapshot![keyA];
        Check(original.Confirmed is LayoutProfile.Warmup or LayoutProfile.Warmup + 1 && original.Active().Length == templates.Length,
            "The generic archive must retain its learned templates");
        for (var i = 0; i < 5; i++)
            Check(store.TryLearn(keyA, lesson), $"Lesson {i + 2} should be queued");
        await writerEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var visible = store.Snapshot![keyA];
        Check(visible.Confirmed < LayoutProfile.Warmup + 5 &&
            original.Confirmed <= LayoutProfile.Warmup + 1 && store.TryLearn(keyA, lesson),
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
            AdaptiveProfileJson.Default.DictionaryStringLayoutProfile)![keyA];
        Check(saved.Confirmed == LayoutProfile.Warmup + 7 && saved.Active().Length == templates.Length,
            "All queued lessons must persist in order in the existing schema");
    }

    File.WriteAllText(archive, """{"broken":{"Confirmed":30,"Boundaries":null,"Shapes":null}}""");
    await using var damaged = new AdaptiveProfileStore(archive);
    Check(SpinWait.SpinUntil(() => damaged.Snapshot is not null, TimeSpan.FromSeconds(5)) &&
        damaged.Snapshot!["broken"].Active().Length == 0 && damaged.Snapshot["broken"].CommonBoundary() is null,
        "Damaged lists must not throw or prevent recognition");
}
finally
{
    File.Delete(archive);
    File.Delete(archive + ".tmp");
}
Console.WriteLine("Profile migration and ordered background persistence passed, including stalled I/O and damaged lists.");
