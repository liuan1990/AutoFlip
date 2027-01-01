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
    private const long OcrFallbackMs = 1_000;
    private const long WideScanMs = 2_000;
    private SwipeEpisode? _episode;
    private SwipeEpisode Episode => _episode!;
    private static AdaptiveProfileStore? _profileStore;
    private IReadOnlyDictionary<string, LayoutProfile>? _appliedProfiles;
    private string? _adaptiveKey;
    private long _lastAdaptiveOcr;
    private long _lastWideOcr;
    private bool _retryWide;
    private MissedRow? _missedRow;
    private PlaybackReference? _playbackReference;
    private AdaptivePlan? _layout;
    private long _lastAdaptiveResult;
    private bool _adaptiveGesture;
    private bool _adaptiveSilenceReported;
    private ObservedPage _lastObserved;

    private sealed record AdaptivePlan(string Key, string[] Keywords, LearnedShape[] Templates,
        PixelBox Wide, PixelBox Focus, int GridHeight, ScanPolicy Policy, bool CheckRecoveryIcons = false);

    private sealed record AdaptiveFrame(GrayBand Band, VisualMatch? Visual, PixelBox OcrArea, bool FullScan,
        bool PlaybackIconsFound = false, PixelBox? Hint = null, bool Unchanged = false);

    // Accessed from the service looper only. Keep one store across service
    // recreation so a late write can never overwrite a newer service's work.
    private AdaptiveProfileStore ProfileStore() => _profileStore ??=
        new(static () => System.IO.Path.Combine(Android.App.Application.Context.FilesDir!.AbsolutePath, "autoflip-layout-v1.json"),
            (confirmed, templates) => ProcessingLog.Add("识别学习进度", $"已验证 {confirmed} 次 · 启用模板 {templates} 个"),
            text => Log.Warn("KeywordFlipService", text));

    private void ResetAdaptive()
    {
        _episode = null;
        _adaptiveKey = null;
        _lastAdaptiveOcr = 0;
        _lastWideOcr = 0;
        _retryWide = false;
        _missedRow = null;
        _playbackReference = null;
        _layout = null;
        _lastAdaptiveResult = 0;
        _adaptiveSilenceReported = false;
        _adaptiveGesture = false;
        _lastObserved = ObservedPage.Unknown;
    }

    private AdaptivePlan? PlanAdaptive(ForegroundWindow target, string region, long now)
    {
        if (region != RecognitionDefaults.Region || target.Package != RecognitionDefaults.Hongguo)
            return null;
        var keywords = GetNormalizedKeywords();
        var key = $"{target.Package}:{target.Width}x{target.Height}:{string.Join(',', keywords)}";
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
            _playbackReference = null;
        }
        if (_layout is null)
        {
            var height = Math.Max(1, (int)Math.Round(target.Height * (double)GrayBand.GridWidth / target.Width));
            var top = height * 79 / 100;
            var wide = new PixelBox(0, top, GrayBand.GridWidth, height - top);
            LayoutProfile? profile = null;
            profiles?.TryGetValue(key, out profile);
            _layout = new(key, keywords, profile?.Active() ?? [], wide, profile?.Focus(wide, height) ?? wide,
                height, default);
        }
        var policy = new ScanPolicy(Episode.NeedsFreshOcr || _retryWide,
            _lastWideOcr == 0 || now - _lastWideOcr >= WideScanMs,
            _layout.Templates.Length == 0 || now - _lastAdaptiveOcr >= OcrFallbackMs, _missedRow,
            _playbackReference);
        return _layout with { Policy = policy, CheckRecoveryIcons = Episode.CanRearmFromIcons(now) };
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
            var rail = PlaybackIcons.Region(plan.GridHeight);
            var needsRail = rail.Height > 132 &&
                (plan.CheckRecoveryIcons || !plan.Policy.RequireWide && !plan.Policy.WideDue && plan.Policy.OcrDue);
            var window = new PixelBox(0, 0, target.Width, target.Height);
            var top = MapFromGrid(needsRail ? rail : plan.Wide, plan, window).Y;
            PixelBox? readArea = windowCapture ? new(0, top, target.Width, target.Height - top) : null;
            source = ReadScreenshot(result, IsCurrentCapture(capture.Id), readArea, out var cropped);
            if (source is null)
            {
                RecordCaptureFailure(capture.Id, "截图失败", "系统未返回图像", null);
                return;
            }
            capture.Profiler.PixelCopyDoneAt = SystemClock.ElapsedRealtime();
            capture.Profiler.CroppedReadback = cropped;
            var (offsetX, offsetY, width, height) = cropped
                ? (0, -top, target.Width, target.Height) : GetScreenshotBounds(source, target);
            var mask = windowCapture ? null : capture.OverlayBounds;
            var sourceWindow = new PixelBox(offsetX, offsetY, width, height);
            var band = MakeBand(source, MapFromGrid(plan.Wide, plan, sourceWindow), plan.Wide, plan.GridHeight, mask);
            var reuseMiss = !plan.Policy.RequireWide &&
                plan.Policy.Playback?.CanReuseMiss(band, plan.Templates) == true;
            var visual = reuseMiss ? null : band.Match(plan.Templates, hongguo: true);
            capture.Profiler.TemplateReused = reuseMiss;
            var choice = plan.Policy.Choose(band, plan.Focus, visual);
            var area = choice.Area;
            var iconsFound = false;
            if (choice.CheckPlaybackIcons ||
                (plan.CheckRecoveryIcons && choice.Hint is null && visual is null))
            {
                if (rail.Height > 132 && PlaybackIcons.Match(MakeBand(source,
                    MapFromGrid(rail, plan, sourceWindow), rail, plan.GridHeight, mask)))
                {
                    iconsFound = true;
                    if (choice.CheckPlaybackIcons) area = null;
                }
            }
            capture.Profiler.CropDoneAt = SystemClock.ElapsedRealtime();
            // Reuse the same screenshot. Avoid upscaling a full-width strip just
            // because it is short; OCR needs readable glyphs, not a fixed height.
            if (area is { } roi)
            {
                var ocrSource = MapFromGrid(roi, plan, sourceWindow);
                var size = OcrInput.Size(ocrSource, roi, width, choice.Hint,
                    plan.Policy.RequireWide || choice.Hint is not null && roi == plan.Wide || visual is not null);
                ocr = DrawAdaptiveCrop(source, ocrSource, size.Width, size.Height, mask);
                capture.Profiler.Scaled = size.Width != ocrSource.Width;
            }
            capture.Profiler.ScaleDoneAt = SystemClock.ElapsedRealtime();
            var frame = new AdaptiveFrame(band, visual, area ?? default, area == plan.Wide, iconsFound,
                choice.Hint, choice.Unchanged);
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
        var x = window.X + b.X * window.Width / plan.Wide.Width;
        var y = window.Y + b.Y * window.Height / plan.GridHeight;
        var right = window.X + (int)Math.Ceiling(b.Right * (double)window.Width / plan.Wide.Width);
        var bottom = window.Y + (int)Math.Ceiling(b.Bottom * (double)window.Height / plan.GridHeight);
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
                if (!frame.Unchanged)
                    _missedRow = null;
                if (frame.Visual is not null)
                    _playbackReference = null;
                ApplyAdaptivePage(capture, plan, HongguoPage.FromTemplate(frame.Visual));
                if (frame.PlaybackIconsFound)
                    _lastMatch = "播放控件";
                else if (frame.Unchanged && plan.Policy.Playback is not null)
                    _lastMatch = "正常播放";
                if (IsDebugProfilingEnabled())
                    Log.Debug("KeywordFlipService", $"Smart frame {capture.Id}: no OCR, icons={frame.PlaybackIconsFound}, unchanged={frame.Unchanged}, score={frame.Visual?.Score:0.000}");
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
            _ocrStartedAt = _lastAdaptiveOcr = SystemClock.ElapsedRealtime();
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
                var page = ReadAdaptivePage(recognized, plan, frame, bitmap.Width, bitmap.Height);
                _playbackReference = frame.FullScan && page.Kind == ObservedPage.Playback &&
                    frame.Hint is null && frame.Visual is null && !plan.CheckRecoveryIcons
                        ? new(frame.Band, plan.Templates) : null;
                _missedRow = MissedRow.AfterOcr(plan.Policy.Miss, frame.Band, frame.Hint, frame.FullScan, page.Kind);
                if (frame.FullScan)
                    _lastWideOcr = _ocrStartedAt;
                _retryWide = (!frame.FullScan || p.Scaled && !plan.Policy.RequireWide) &&
                    page.Kind is ObservedPage.Unknown or ObservedPage.Blocked;
                p.MatchDoneAt = SystemClock.ElapsedRealtime();
                if (IsDebugProfilingEnabled())
                    Log.Debug("KeywordFlipService", $"Smart frame {capture.Id}: {page.Kind}, {page.Source}, " +
                        $"full={frame.FullScan}, ROI={frame.OcrArea}, score={frame.Visual?.Score:0.00}");
                ApplyAdaptivePage(capture, plan, page);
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

    private static PageObservation ReadAdaptivePage(Text text, AdaptivePlan plan, AdaptiveFrame frame,
        int imageWidth, int imageHeight)
    {
        return HongguoPage.Observe(Lines(), plan.Keywords, frame.Band, frame.FullScan, frame.Visual,
            plan.CheckRecoveryIcons && frame.PlaybackIconsFound);

        IEnumerable<DetectedLine> Lines()
        {
            foreach (var block in text.TextBlocks)
            {
                using var ownedBlock = block;
                foreach (var line in block.Lines)
                {
                    using var ownedLine = line;
                    using var rect = line.BoundingBox;
                    if (rect is null)
                        continue;
                    var bound = frame.OcrArea;
                    var left = bound.X + rect.Left * bound.Width / imageWidth;
                    var top = bound.Y + rect.Top * bound.Height / imageHeight;
                    var box = new PixelBox(left, top,
                        Math.Max(1, (int)Math.Ceiling(rect.Width() * (double)bound.Width / imageWidth)),
                        Math.Max(1, (int)Math.Ceiling(rect.Height() * (double)bound.Height / imageHeight)));
                    yield return new(line.Text ?? "", box);
                }
            }
        }
    }

    private void ApplyAdaptivePage(RecognitionCapture capture, AdaptivePlan plan, PageObservation page)
    {
        _consecutiveFailures = 0;
        var now = SystemClock.ElapsedRealtime();
        var hadSilence = _adaptiveSilenceReported;
        _lastAdaptiveResult = now;
        _adaptiveSilenceReported = false;
        if (hadSilence)
            ProcessingLog.Add("智能识别已恢复");
        if (page.Kind != ObservedPage.Unknown && page.Kind != _lastObserved)
        {
            if (page.Kind == ObservedPage.Blocked)
                ProcessingLog.Add("检测到暗化的广告提示", "等待高置信模板命中或清晰的文字复核");
            else if (page.Kind == ObservedPage.Playback)
                ProcessingLog.Add("检测到播放页");
            _lastObserved = page.Kind;
        }
        var episode = Episode;
        var decision = episode.Observe(page, now);
        _lastMatch = page.Kind switch
        {
            ObservedPage.Ad => page.Line,
            ObservedPage.Playback => "正常播放",
            ObservedPage.Blocked => "等待浮层",
            _ => ""
        };
        if (decision == SwipeDecision.Swipe)
        {
            _swipeAttempt = episode.Attempts;
            TrySwipeForPersistentKeyword(now, capture,
                $"「{page.Line}」 · {page.Source} · 本帧识别 {now - capture.StartedAt} ms");
        }
        else if (decision == SwipeDecision.Verified)
        {
            if (episode.VerifiedMethod is { } method)
                SwipeHistory.Record(method);
            ProcessingLog.Add("已确认返回播放页", "连续识别到正常播放控件");
            if (episode.Sample is { } sample && !ProfileStore().TryLearn(plan.Key, sample))
                Log.Warn("KeywordFlipService", "Skipped layout learning: profile writer queue is full");
        }
        else if (decision == SwipeDecision.Exhausted)
            ProcessingLog.Add("暂未确认翻页", "已停止对这条提示重试，继续等待正常播放页");
    }

    private void FinishAdaptiveGesture(bool completed)
    {
        _adaptiveGesture = false;
        var cooldown = Math.Clamp(Preferences.Get(SwipeCooldownKey, 4), 1, 20) * 500L;
        Episode.FinishGesture(SystemClock.ElapsedRealtime(), completed, cooldown);
        if (completed)
            ProcessingLog.Add("上滑手势完成", "正在验证是否返回正常播放");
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
