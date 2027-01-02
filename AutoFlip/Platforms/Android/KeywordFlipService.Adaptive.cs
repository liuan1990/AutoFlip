using Android.AccessibilityServices;
using Android.Graphics;
using Android.OS;
using Android.Util;
using Microsoft.Maui.Storage;
using Xamarin.Google.MLKit.Vision.Common;
using Xamarin.Google.MLKit.Vision.Text;
using Xamarin.Google.MLKit.Vision.Text.Chinese;
using AndroidRect = Android.Graphics.Rect;
using AndroidColor = Android.Graphics.Color;

namespace AutoFlip;

public sealed partial class KeywordFlipService
{
    private const long DiscoveryMs = 2_000;
    private const long FullDiscoveryMs = 4_000;
    private SwipeEpisode? _episode;
    private SwipeEpisode Episode => _episode!;
    private static AdaptiveProfileStore? _profileStore;
    private IReadOnlyDictionary<string, LayoutProfile>? _appliedProfiles;
    private string? _adaptiveKey;
    private long _lastDiscoveryOcr, _lastFullOcr;
    private long _adaptiveGestureUptime;
    private bool _retryWide;
    private OcrMiss? _ocrMiss;
    private TransitionEvidence _evidence = new();
    private AdaptivePlan? _layout;
    private long _lastAdaptiveResult;
    private bool _adaptiveGesture;
    private bool _adaptiveSilenceReported;

    private sealed record AdaptivePlan(string Key, string[] Keywords, LearnedShape[] Templates,
        PixelBox Window, PixelBox Discovery, PixelBox Focus, PixelBox TemplateArea,
        PixelBox Scan = default, PixelBox Read = default, bool Fresh = false, OcrMiss? Miss = null);

    private sealed record AdaptiveFrame(GrayBand Band, VisualMatch? Visual, PixelBox OcrArea,
        bool Unchanged = false);

    // Accessed from the service looper only. Keep one store across service
    // recreation so a late write can never overwrite a newer service's work.
    private AdaptiveProfileStore ProfileStore() => _profileStore ??=
        new(static () => System.IO.Path.Combine(Android.App.Application.Context.FilesDir!.AbsolutePath, "autoflip-layout-v2.json"),
            (confirmed, templates) => ProcessingLog.Add("识别学习进度", $"已验证 {confirmed} 次 · 启用模板 {templates} 个"),
            text => Log.Warn("KeywordFlipService", text));

    private void ResetAdaptive()
    {
        _episode = null;
        _adaptiveKey = null;
        _lastDiscoveryOcr = _lastFullOcr = 0;
        _adaptiveGestureUptime = 0;
        _retryWide = false;
        _ocrMiss = null;
        _evidence = new();
        _layout = null;
        _lastAdaptiveResult = 0;
        _adaptiveSilenceReported = false;
        _adaptiveGesture = false;
    }

    private AdaptivePlan? PlanAdaptive(ForegroundWindow target, string region, long now)
    {
        if (region != RecognitionDefaults.Region)
            return null;
        var keywords = GetNormalizedKeywords();
        var key = AdaptiveLayout.Key(target.Package, target.Width, target.Height, keywords);
        if (_adaptiveKey != key)
        {
            ResetAdaptive();
            _adaptiveKey = key;
            _episode = new SwipeEpisode();
            _lastAdaptiveResult = now;
        }
        if (!_adaptiveSilenceReported && now - _lastAdaptiveResult > 15_000)
        {
            _adaptiveSilenceReported = true;
            ProcessingLog.Add("智能识别暂未取得有效画面", "正在继续检测；可在日志查看截图或 OCR 异常");
        }
        var profiles = ProfileStore().Snapshot;
        if (!ReferenceEquals(_appliedProfiles, profiles))
        {
            _appliedProfiles = profiles;
            _layout = null;
            _ocrMiss = null;
        }
        if (_layout is null)
        {
            var height = Math.Max(1, (int)Math.Round(target.Height * (double)GrayBand.GridWidth / target.Width));
            var window = new PixelBox(0, 0, GrayBand.GridWidth, height);
            var discovery = AdaptiveLayout.Discovery(window);
            LayoutProfile? profile = null;
            profiles?.TryGetValue(key, out profile);
            var focus = profile?.Focus(window) ?? discovery;
            var templates = profile?.Active().Where(t => t.Box.Fits(window)).ToArray() ?? [];
            var templateArea = templates.Aggregate(focus, (area, shape) => area.Union(shape.Box.Grow(GrayBand.SearchX, GrayBand.SearchY, window)));
            _layout = new(key, keywords, templates, window, discovery, focus, templateArea);
        }
        var fullDue = _lastFullOcr == 0 || now - _lastFullOcr >= FullDiscoveryMs;
        var discoveryDue = _retryWide || _lastDiscoveryOcr == 0 || now - _lastDiscoveryOcr >= DiscoveryMs;
        var focusBox = Episode.NeedsFreshOcr && Episode.PromptBox.Fits(_layout.Window)
            ? _evidence.VerifyArea(Episode.PromptBox, _layout.Window) : (PixelBox?)null;
        var scan = AdaptiveLayout.ForFrame(_layout.Window, _layout.Discovery, _layout.Focus,
            fullDue, discoveryDue, focusBox);
        // Read window context only when it is needed to check anchors or learn
        // a boundary. OCR itself receives the tighter scan rectangle.
        var read = scan.Union(_layout.TemplateArea);
        read = _evidence.IncludeAnchors(read, now);
        return _layout with { Keywords = keywords, Scan = scan, Read = read,
            Fresh = fullDue || discoveryDue || Episode.NeedsFreshOcr, Miss = _ocrMiss };
    }

    private void OnAdaptiveScreenshot(AccessibilityService.ScreenshotResult result, RecognitionCapture capture,
        AdaptivePlan plan)
    {
        Bitmap? source = null;
        Bitmap? ocr = null;
        try
        {
            var windowCapture = OperatingSystem.IsAndroidVersionAtLeast(34);
            var target = capture.Target;
            var window = new PixelBox(0, 0, target.Width, target.Height);
            var readArea = MapFromGrid(plan.Read, plan, window);
            source = ReadScreenshot(result, IsCurrentCapture(capture.Id), windowCapture ? readArea : null, out var cropped);
            if (source is null)
            {
                RecordCaptureFailure(capture.Id, "截图失败", "系统未返回图像", null);
                return;
            }
            capture.Profiler.PixelCopyDoneAt = SystemClock.ElapsedRealtime();
            capture.Profiler.CroppedReadback = cropped;
            var (offsetX, offsetY, width, height) = cropped
                ? (-readArea.X, -readArea.Y, target.Width, target.Height) : GetScreenshotBounds(source, target);
            var mask = windowCapture ? null : capture.OverlayBounds;
            var sourceWindow = new PixelBox(offsetX, offsetY, width, height);
            var band = MakeBand(source, MapFromGrid(plan.Read, plan, sourceWindow), plan.Read, plan.Window.Height, mask);
            var reuseMiss = plan.Miss?.CanReuseTemplates(band, plan.Templates) == true;
            var visual = reuseMiss ? null : band.Match(plan.Templates);
            capture.Profiler.TemplateReused = reuseMiss;
            var roi = plan.Scan;
            var trustTemplate = visual is { Score: >= PromptPage.TemplateThreshold };
            if (visual is not null && !trustTemplate && !plan.Fresh)
                roi = visual.Box.Grow(14, 10, plan.Read);
            var unchanged = visual is null && !plan.Fresh && plan.Miss?.CanReuseOcr(band, roi) == true;
            capture.Profiler.CropDoneAt = SystemClock.ElapsedRealtime();
            if (!trustTemplate && !unchanged)
            {
                var ocrSource = MapFromGrid(roi, plan, sourceWindow);
                var size = OcrInput.Size(ocrSource, roi, width, visual?.Box, plan.Fresh && roi != plan.Window);
                ocr = DrawAdaptiveCrop(source, ocrSource, size.Width, size.Height, mask);
                capture.Profiler.Scaled = size.Width != ocrSource.Width;
            }
            capture.Profiler.ScaleDoneAt = SystemClock.ElapsedRealtime();
            var frame = new AdaptiveFrame(band, visual, roi, unchanged);
            var image = ocr;
            if (_handler.Post(() => StartAdaptiveOcr(capture, plan, frame, image)))
                ocr = null;
        }
        catch (Exception e)
        {
            RecordCaptureFailure(capture.Id, "智能识别截图处理失败", e.GetType().Name, e.Message);
        }
        finally
        {
            ReleaseBitmap(source);
            ReleaseBitmap(ocr);
        }
    }

    private static GrayBand MakeBand(Bitmap source, PixelBox sourceArea, PixelBox gridArea, int gridHeight,
        (int Left, int Top, int Right, int Bottom)? mask)
    {
        var bandBitmap = DrawAdaptiveCrop(source, sourceArea, gridArea.Width, gridArea.Height, mask);
        try
        {
            var pixels = new byte[gridArea.Width * gridArea.Height];
            var packed = System.Buffers.ArrayPool<int>.Shared.Rent(pixels.Length);
            try
            {
                bandBitmap.GetPixels(packed, 0, gridArea.Width, 0, 0, gridArea.Width, gridArea.Height);
                for (var i = 0; i < pixels.Length; i++)
                {
                    var color = packed[i];
                    pixels[i] = (byte)((77 * ((color >> 16) & 255) + 150 * ((color >> 8) & 255) + 29 * (color & 255)) >> 8);
                }
            }
            finally
            {
                System.Buffers.ArrayPool<int>.Shared.Return(packed);
            }
            return new GrayBand(gridArea, gridHeight, pixels);
        }
        finally
        {
            ReleaseBitmap(bandBitmap);
        }
    }

    private static PixelBox MapFromGrid(PixelBox b, AdaptivePlan plan, PixelBox window)
    {
        var x = window.X + b.X * window.Width / plan.Window.Width;
        var y = window.Y + b.Y * window.Height / plan.Window.Height;
        var right = window.X + (int)Math.Ceiling(b.Right * (double)window.Width / plan.Window.Width);
        var bottom = window.Y + (int)Math.Ceiling(b.Bottom * (double)window.Height / plan.Window.Height);
        return new(x, y, right - x, bottom - y);
    }

    private static Bitmap DrawAdaptiveCrop(Bitmap source, PixelBox area, int width, int height,
        (int Left, int Top, int Right, int Bottom)? mask)
    {
        var crop = Bitmap.CreateBitmap(width, height, Bitmap.Config.Argb8888!);
        try
        {
            using var canvas = new Canvas(crop);
            using var src = new AndroidRect(area.X, area.Y, area.Right, area.Bottom);
            using var dest = new AndroidRect(0, 0, width, height);
            using var paint = new Android.Graphics.Paint { FilterBitmap = true };
            canvas.DrawBitmap(source, src, dest, paint);
            if (mask is { } bounds)
            {
                paint.Color = AndroidColor.Black;
                var sx = (float)width / area.Width;
                var sy = (float)height / area.Height;
                canvas.DrawRect((bounds.Left - area.X) * sx, (bounds.Top - area.Y) * sy,
                    (bounds.Right - area.X) * sx, (bounds.Bottom - area.Y) * sy, paint);
            }
            return crop;
        }
        catch
        {
            ReleaseBitmap(crop);
            throw;
        }
    }

    private bool AdaptiveFrameCurrent(RecognitionCapture capture, AdaptivePlan plan) =>
        IsCurrentCapture(capture.Id) && _adaptiveKey == plan.Key &&
        (OperatingSystem.IsAndroidVersionAtLeast(34) ? IsCaptureContextCurrent(capture) : IsRecognitionWindowCurrent(capture)) &&
        GetNormalizedKeywords().SequenceEqual(plan.Keywords);

    private void StartAdaptiveOcr(RecognitionCapture capture, AdaptivePlan plan, AdaptiveFrame frame, Bitmap? bitmap)
    {
        var submitted = false;
        capture.Profiler.MainThreadAt = SystemClock.ElapsedRealtime();
        try
        {
            if (!AdaptiveFrameCurrent(capture, plan))
                return;
            if (bitmap is null)
            {
                var p = capture.Profiler;
                p.OcrSubmittedAt = p.OcrCompletedAt = p.MatchDoneAt = SystemClock.ElapsedRealtime();
                ApplyAdaptivePage(capture, plan, frame.Band, PromptPage.FromTemplate(frame.Visual));
                if (IsDebugProfilingEnabled())
                    Log.Debug("KeywordFlipService", $"Smart frame {capture.Id}: no OCR, unchanged={frame.Unchanged}, score={frame.Visual?.Score:0.000}");
                p.FinishedAt = SystemClock.ElapsedRealtime();
                EmitFrameProfile(capture);
                return;
            }
            if (_ocrCaptureId != 0)
                return;
            if (_recognizer is null)
            {
                using var builder = new ChineseTextRecognizerOptions.Builder();
                using var options = builder.Build();
                _recognizer = TextRecognition.GetClient(options)
                    ?? throw new InvalidOperationException("OCR is unavailable.");
            }
            using var image = InputImage.FromBitmap(bitmap, 0);
            _ocrCaptureId = capture.Id;
            _ocrStartedAt = SystemClock.ElapsedRealtime();
            _retryWide = true; // Keep recovery armed until a valid result arrives.
            capture.Profiler.OcrSubmittedAt = _ocrStartedAt;
            capture.Profiler.OcrWidth = bitmap.Width;
            capture.Profiler.OcrHeight = bitmap.Height;
            using var pending = _recognizer.Process(image);
            pending.AddOnCompleteListener(new AdaptiveOcrListener(this, capture, plan, frame, bitmap));
            submitted = true;
        }
        catch (Exception e)
        {
            if (_ocrCaptureId == capture.Id)
                _ocrCaptureId = 0;
            RecordCaptureFailure(capture.Id, "智能识别 OCR 启动失败", e.GetType().Name, e.Message);
        }
        finally
        {
            if (!submitted)
            {
                ReleaseBitmap(bitmap);
                FinishRecognitionFrame(capture);
            }
        }
    }

    private void OnAdaptiveOcr(Android.Gms.Tasks.Task task, RecognitionCapture capture, AdaptivePlan plan,
        AdaptiveFrame frame, Bitmap bitmap)
    {
        var p = capture.Profiler;
        p.OcrCompletedAt = SystemClock.ElapsedRealtime();
        try
        {
            if (!AdaptiveFrameCurrent(capture, plan))
                return;
            if (!task.IsSuccessful || task.Result is not Text recognized)
            {
                RecordCaptureFailure(capture.Id, "智能识别 OCR 失败", "将在下一轮继续", task.Exception?.Message);
                return;
            }
            using (recognized)
            {
                var lines = ReadAdaptiveLines(recognized, frame.OcrArea, bitmap.Width, bitmap.Height);
                var page = PromptPage.Observe(lines, plan.Keywords, frame.Band);
                var discovery = plan.Discovery.Fits(frame.OcrArea);
                if (discovery) _lastDiscoveryOcr = _ocrStartedAt;
                if (frame.OcrArea == plan.Window) _lastFullOcr = _ocrStartedAt;
                _retryWide = false;
                var now = SystemClock.ElapsedRealtime();
                if (page.Kind == ObservedPage.Unknown && frame.Visual is null)
                {
                    if (Episode.Attempts != 0)
                        page = _evidence.AfterGesture(lines, frame.OcrArea, Episode.PromptBox);
                    else if (discovery)
                        _evidence.ObserveNormal(lines, frame.Band, now);
                    _ocrMiss = Episode.NeedsFreshOcr ? null : new(frame.Band, frame.OcrArea, plan.Templates);
                }
                else _ocrMiss = null;
                p.MatchDoneAt = SystemClock.ElapsedRealtime();
                if (IsDebugProfilingEnabled())
                    Log.Debug("KeywordFlipService", $"Smart frame {capture.Id}: {page.Kind}, {page.Source}, " +
                        $"ROI={frame.OcrArea}, score={frame.Visual?.Score:0.00}");
                ApplyAdaptivePage(capture, plan, frame.Band, page);

            }
        }
        catch (Exception e)
        {
            RecordCaptureFailure(capture.Id, "智能识别 OCR 结果异常", e.GetType().Name, e.Message);
        }
        finally
        {
            p.FinishedAt = SystemClock.ElapsedRealtime();
            EmitFrameProfile(capture);
            if (_ocrCaptureId == capture.Id)
                _ocrCaptureId = 0;
            ReleaseBitmap(bitmap);
            FinishRecognitionFrame(capture);
        }
    }

    private void FinishRecognitionFrame(RecognitionCapture capture)
    {
        if (!_frames.FinishRecognition(capture.Id) || _gestureInProgress) return;
        // A window event can run a poll while this frame is busy. Restore the
        // next capture deadline after that poll, without adding a redundant poll.
        SchedulePoll(Math.Max(0, _lastCaptureAt + CaptureIntervalMs() - SystemClock.ElapsedRealtime()));
    }

    private static List<DetectedLine> ReadAdaptiveLines(Text text, PixelBox bound, int imageWidth, int imageHeight)
    {
        var lines = new List<DetectedLine>();
        foreach (var block in text.TextBlocks)
        {
            using var ownedBlock = block;
            foreach (var line in block.Lines)
            {
                using var ownedLine = line;
                using var rect = line.BoundingBox;
                if (rect is null) continue;
                var left = bound.X + rect.Left * bound.Width / imageWidth;
                var top = bound.Y + rect.Top * bound.Height / imageHeight;
                var right = bound.X + (int)Math.Ceiling(rect.Right * (double)bound.Width / imageWidth);
                var bottom = bound.Y + (int)Math.Ceiling(rect.Bottom * (double)bound.Height / imageHeight);
                var box = new PixelBox(left, top, right - left, bottom - top);
                if (box.Fits(bound)) lines.Add(new(line.Text ?? "", box));
            }
        }
        return lines;
    }

    private void ApplyAdaptivePage(RecognitionCapture capture, AdaptivePlan plan, GrayBand band, PageObservation page)
    {
        _consecutiveFailures = 0;
        var now = SystemClock.ElapsedRealtime();
        var hadSilence = _adaptiveSilenceReported;
        _lastAdaptiveResult = now;
        _adaptiveSilenceReported = false;
        if (hadSilence)
            ProcessingLog.Add("智能识别已恢复");
        var episode = Episode;
        var decision = episode.Observe(page, now);
        _lastMatch = page.Kind switch
        {
            ObservedPage.Ad => page.Line,
            ObservedPage.Playback => "翻页已确认",
            _ => ""
        };
        if (decision == SwipeDecision.Swipe)
        {
            _swipeAttempt = episode.Attempts;
            if (episode.Attempts == 0)
                _evidence.Begin(band, page.Box, now);
            TrySwipeForPersistentKeyword(now, capture,
                $"「{page.Line}」 · {page.Source} · 本帧识别 {now - capture.StartedAt} ms");
        }
        else if (decision == SwipeDecision.Verified)
        {
            if (episode.VerifiedMethod is { } method)
                SwipeHistory.Record(method);
            ProcessingLog.Add("已确认翻页", $"{page.Source} · 连续两帧未见提示");
            if (episode.Sample is { } sample && !ProfileStore().TryLearn(plan.Key, sample))
                Log.Warn("KeywordFlipService", "Skipped layout learning: profile writer queue is full");
        }
        else if (decision == SwipeDecision.Exhausted)
            ProcessingLog.Add("暂未确认翻页", "已停止重试，确认提示消失后恢复监控");
    }

    private void FinishAdaptiveGesture(bool completed)
    {
        _adaptiveGesture = false;
        if (!completed) _evidence.ClearScroll();
        var cooldown = Math.Clamp(Preferences.Get(SwipeCooldownKey, 4), 1, 20) * 500L;
        Episode.FinishGesture(SystemClock.ElapsedRealtime(), completed, cooldown);
        if (completed)
            ProcessingLog.Add("上滑手势完成", "正在验证页面是否翻动");
        RefreshAfterSettingsChange();
    }

    private sealed class AdaptiveOcrListener(KeywordFlipService owner, RecognitionCapture capture,
        AdaptivePlan plan, AdaptiveFrame frame, Bitmap bitmap) : Java.Lang.Object, Android.Gms.Tasks.IOnCompleteListener
    {
        public void OnComplete(Android.Gms.Tasks.Task task)
        {
            try { owner.OnAdaptiveOcr(task, capture, plan, frame, bitmap); }
            finally { Dispose(); }
        }
    }
}
