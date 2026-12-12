using Android.AccessibilityServices;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Graphics;
using Android.OS;
using Android.Views;
using Android.Views.Accessibility;
using Android.Widget;
using Android.Graphics.Drawables;
using Android.Util;
using Android.Gms.Tasks;
using Xamarin.Google.MLKit.Vision.Common;
using Xamarin.Google.MLKit.Vision.Text;
using Xamarin.Google.MLKit.Vision.Text.Chinese;
using Microsoft.Maui.Storage;
using Java.Util.Concurrent;
using Java.Interop;
using System.Globalization;
using System.Text;
using System.Threading;
using AndroidView = Android.Views.View;
using AndroidPaint = Android.Graphics.Paint;
using AndroidRectF = Android.Graphics.RectF;
using AndroidColor = Android.Graphics.Color;
using ScreenshotError = Android.Accessibilityservice.AccessibilityService.TakeScreenshotError;

namespace AutoFlip;

[Service(
    Name = "cn.codex.autoflip.KeywordFlipService",
    Label = "翻页识别",
    Permission = "android.permission.BIND_ACCESSIBILITY_SERVICE",
    ForegroundServiceType = ForegroundService.TypeSpecialUse,
    Exported = true)]
[IntentFilter(new[] { "android.accessibilityservice.AccessibilityService" })]
[MetaData("android.accessibilityservice", Resource = "@xml/keyword_flip_service")]
[MetaData("android.app.PROPERTY_SPECIAL_USE_FGS_SUBTYPE", Value = "用户主动开启的屏幕关键词识别与自动翻页")]
public sealed class KeywordFlipService : AccessibilityService
{
    private const int NotificationId = 7301;
    private const string NotificationChannelId = "keyword_flip_active";
    private const string RunningKey = "autoflip.running";
    private const string KeywordsKey = "autoflip.keywords";
    private const string DirectionKey = "autoflip.direction";
    private const string RegionKey = "autoflip.region";
    private const string CustomRegionTopKey = "autoflip.customRegionTopPermille";
    private const string RegionSelectionRequestedKey = "autoflip.regionSelectionRequested";
    private const string IntervalKey = "autoflip.intervalHalfSeconds";
    private const string SwipeCooldownKey = "autoflip.swipeCooldownHalfSeconds";
    private const string OverlayVisibleKey = "autoflip.overlayVisible";
    private const string SwipeCountKey = "autoflip.swipeCount";
    private const string SessionSwipeBaselineKey = "autoflip.sessionSwipeBaseline";
    private const long CaptureTimeoutMs = 10000;
    private const long GestureTimeoutMs = 3000;
    private const long FailedGestureRetryMs = 1000;
    private const long MinimumCaptureIntervalMs = 500;
    private const long OverlayRetryDelayMs = 3000;
    private static KeywordFlipService? _connectedService;
    private readonly Handler _handler = new(Looper.MainLooper!);
    private readonly IExecutor _screenshotExecutor = Executors.NewSingleThreadExecutor()!;
    private ITextRecognizer? _recognizer;
    private IWindowManager? _windowManager;
    private LinearLayout? _overlay;
    private TextView? _overlayLabel;
    private WindowManagerLayoutParams? _overlayParams;
    private RegionSelectorView? _regionSelector;
    private bool _overlayCollapsed;
    private bool _overlayOnRight;
    private long _nextOverlayRetryAt;
    private bool _foregroundActive;
    private long _lastCaptureAt;
    private long _captureStartedAt;
    private long _captureSequence;
    private long _activeCaptureId;
    private long _nextSwipeAllowedAt;
    private long _gestureStartedAt;
    private long _gestureSequence;
    private long _activeGestureId;
    private bool _gestureInProgress;
    private bool _keywordActive;
    private int _consecutiveKeywordMisses;
    private string _lastMatch = "";
    private int? _lastSwipeWindowId;
    private int _swipeAttempt;

    private readonly System.Action _poll;

    public KeywordFlipService()
    {
        _poll = Poll;
    }

    protected override void OnServiceConnected()
    {
        base.OnServiceConnected();
        if (!ReferenceEquals(_connectedService, this))
        {
            _connectedService?.StopProcessing();
            _connectedService = this;
        }
        _handler.RemoveCallbacks(_poll);
        _recognizer ??= TextRecognition.GetClient(new ChineseTextRecognizerOptions.Builder().Build());
        _windowManager = GetSystemService(WindowService)?.JavaCast<IWindowManager>();
        ProcessingLog.Add("无障碍服务已连接");
        Log.Info("KeywordFlipService", "Accessibility service connected");
        CreateOverlay();
        _handler.Post(_poll);
    }

    internal static void RefreshOverlayAfterResume()
    {
        var service = _connectedService;
        if (service is null)
            return;

        service._handler.Post(() =>
        {
            if (!ReferenceEquals(_connectedService, service) ||
                !Preferences.Get(OverlayVisibleKey, true))
            {
                return;
            }

            service._windowManager ??= service.GetSystemService(WindowService)?.JavaCast<IWindowManager>();
            if (service._overlay is not null && !service._overlay.IsAttachedToWindow)
                service.RemoveOverlay();

            service.CreateOverlay();
            if (service._overlay is not null)
                service._overlay.Visibility = ViewStates.Visible;
            service.UpdateOverlay();
        });
    }

    public override void OnAccessibilityEvent(AccessibilityEvent? e)
    {
        // Screen capture is timer-driven so the service works even when apps emit few events.
    }

    public override void OnInterrupt()
    {
        if (!ReferenceEquals(_connectedService, this))
            return;

        SetRunning(false);
        ProcessingLog.Add("识别已暂停", "无障碍服务收到系统中断通知");
        UpdateOverlay();
    }

    public override bool OnUnbind(Intent? intent)
    {
        StopProcessing();
        return base.OnUnbind(intent);
    }

    public override void OnTaskRemoved(Intent? rootIntent)
    {
        ProcessingLog.Clear();
        base.OnTaskRemoved(rootIntent);
    }

    public override void OnDestroy()
    {
        StopProcessing();
        _recognizer?.Close();
        base.OnDestroy();
    }

    private void StopProcessing()
    {
        if (ReferenceEquals(_connectedService, this))
            _connectedService = null;
        _handler.RemoveCallbacks(_poll);
        Interlocked.Exchange(ref _activeCaptureId, 0);
        _activeGestureId = 0;
        _gestureInProgress = false;
        RemoveRegionSelector(restoreOverlay: false);
        RemoveOverlay();
        UpdateForegroundNotification(false);
    }

    private void Poll()
    {
        if (!ReferenceEquals(_connectedService, this))
            return;

        var running = IsRunning();
        UpdateForegroundNotification(running);
        var selectingRegion = Preferences.Get(RegionSelectionRequestedKey, false);
        var appInForeground = MainActivity.IsForeground;
        var now = SystemClock.ElapsedRealtime();
        if (selectingRegion)
        {
            if (!appInForeground && _regionSelector is null && !_gestureInProgress && Interlocked.Read(ref _activeCaptureId) == 0 &&
                now - _lastCaptureAt >= MinimumCaptureIntervalMs)
            {
                _lastCaptureAt = now;
                CaptureRegionSelectorScreen();
            }
        }
        else if (Preferences.Get(OverlayVisibleKey, true))
        {
            if (_overlay is not null && !_overlay.IsAttachedToWindow)
                RemoveOverlay();
            CreateOverlay();
            if (_overlay is not null)
                _overlay.Visibility = ViewStates.Visible;
            UpdateOverlay();
        }
        else
        {
            RemoveOverlay();
        }

        var activeCaptureId = Interlocked.Read(ref _activeCaptureId);
        if (activeCaptureId != 0 &&
            now - Interlocked.Read(ref _captureStartedAt) >= CaptureTimeoutMs &&
            CompleteCapture(activeCaptureId) && !appInForeground)
        {
            Log.Warn("KeywordFlipService", $"Capture {activeCaptureId} timed out; polling resumed");
            ProcessingLog.Add("处理超时", "截图或识别未在 10 秒内返回，已恢复轮询");
        }

        if (_gestureInProgress && now - _gestureStartedAt >= GestureTimeoutMs)
        {
            var expiredGestureId = _activeGestureId;
            _activeGestureId = 0;
            _gestureInProgress = false;
            _nextSwipeAllowedAt = now + FailedGestureRetryMs;
            Log.Warn("KeywordFlipService", $"Gesture {expiredGestureId} timed out");
            ProcessingLog.Add("手势结果超时", "系统未返回手势结果，1 秒后可重试");
        }

        var pollDelay = 400L;
        if (!appInForeground && !selectingRegion && running && Preferences.Get(OverlayVisibleKey, true) && !_gestureInProgress &&
            Interlocked.Read(ref _activeCaptureId) == 0)
        {
            var intervalMs = Math.Clamp(Preferences.Get(IntervalKey, 3), 1, 6) * 500L;
            var nextCaptureAt = _lastCaptureAt + intervalMs;
            if (_keywordActive && _nextSwipeAllowedAt > _lastCaptureAt)
                nextCaptureAt = Math.Min(nextCaptureAt,
                    Math.Max(_lastCaptureAt + MinimumCaptureIntervalMs, _nextSwipeAllowedAt));
            if (now >= nextCaptureAt)
            {
                _lastCaptureAt = now;
                CaptureScreen();
            }
            else
            {
                pollDelay = Math.Clamp(nextCaptureAt - now, 25, pollDelay);
            }
        }

        _handler.PostDelayed(_poll, pollDelay);
    }

    private void UpdateForegroundNotification(bool running)
    {
        if (running == _foregroundActive)
            return;

        if (!running)
        {
            StopForeground(StopForegroundFlags.Remove);
            _foregroundActive = false;
            return;
        }

        try
        {
            if (Build.VERSION.SdkInt >= BuildVersionCodes.O)
            {
                var manager = GetSystemService(NotificationService) as NotificationManager;
                manager?.CreateNotificationChannel(new NotificationChannel(
                    NotificationChannelId,
                    "关键词翻页",
                    NotificationImportance.Low)
                {
                    Description = "关键词识别运行期间显示"
                });
            }

            var openAppIntent = new Intent(this, typeof(MainActivity));
            openAppIntent.SetFlags(ActivityFlags.ClearTop | ActivityFlags.SingleTop);
            var contentIntent = PendingIntent.GetActivity(
                this,
                0,
                openAppIntent,
                PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable);
            var notification = new Notification.Builder(this, NotificationChannelId)
                .SetSmallIcon(Android.Resource.Drawable.IcMediaPlay)
                .SetContentTitle("翻页识别正在运行")
                .SetContentText("屏幕关键词识别已开启，点按返回控制页")
                .SetContentIntent(contentIntent)
                .SetCategory(Notification.CategoryService)
                .SetOngoing(true)
                .SetOnlyAlertOnce(true)
                .SetShowWhen(false)
                .Build();

            if (Build.VERSION.SdkInt >= BuildVersionCodes.UpsideDownCake)
                StartForeground(NotificationId, notification, ForegroundService.TypeSpecialUse);
            else
                StartForeground(NotificationId, notification);

            _foregroundActive = true;
        }
        catch (Exception exception)
        {
            Log.Warn("KeywordFlipService", $"Foreground notification failed: {exception.Message}");
        }
    }

    private void CaptureScreen()
    {
        if (Build.VERSION.SdkInt < BuildVersionCodes.R || _recognizer is null)
            return;

        using var activeWindow = RootInActiveWindow;
        if (activeWindow?.PackageName == PackageName)
            return;

        var captureId = Interlocked.Increment(ref _captureSequence);
        if (Interlocked.CompareExchange(ref _activeCaptureId, captureId, 0) != 0)
            return;
        Interlocked.Exchange(ref _captureStartedAt, SystemClock.ElapsedRealtime());
        var capture = new RecognitionCapture(captureId, activeWindow?.WindowId,
            Preferences.Get(RegionKey, "Middle"), GetCustomRegionTop(), GetOverlayBounds());
        try
        {
            TakeScreenshot(0, _screenshotExecutor, new ScreenCaptureCallback(this, capture));
        }
        catch (Exception exception)
        {
            RecordCaptureFailure(captureId, "截图请求失败", exception.GetType().Name, exception.Message);
        }
    }

    private void CaptureRegionSelectorScreen()
    {
        if (Build.VERSION.SdkInt < BuildVersionCodes.R || _windowManager is null)
        {
            Preferences.Set(RegionSelectionRequestedKey, false);
            ProcessingLog.Add("当前设备不支持区域框选");
            return;
        }

        var captureId = Interlocked.Increment(ref _captureSequence);
        if (Interlocked.CompareExchange(ref _activeCaptureId, captureId, 0) != 0)
            return;
        if (_overlay is not null)
            _overlay.Visibility = ViewStates.Invisible;
        Interlocked.Exchange(ref _captureStartedAt, SystemClock.ElapsedRealtime());
        try
        {
            TakeScreenshot(0, _screenshotExecutor, new RegionSelectorCaptureCallback(this, captureId));
        }
        catch (Exception exception)
        {
            CompleteCapture(captureId);
            Log.Warn("KeywordFlipService", $"Region selector screenshot request failed: {exception}");
            FinishRegionSelectorFailure("无法读取屏幕，区域框选已取消");
        }
    }

    private void OnRegionSelectorScreenshot(AccessibilityService.ScreenshotResult result, long captureId)
    {
        if (!IsCurrentCapture(captureId))
        {
            result.HardwareBuffer?.Close();
            return;
        }

        Bitmap? screenshot = null;
        try
        {
            using (var hardwareBitmap = Bitmap.WrapHardwareBuffer(result.HardwareBuffer, result.ColorSpace))
            {
                if (hardwareBitmap is not null)
                    screenshot = hardwareBitmap.Copy(Bitmap.Config.Argb8888!, false);
            }
            result.HardwareBuffer?.Close();
            if (screenshot is null)
            {
                CompleteCapture(captureId);
                FinishRegionSelectorFailure("屏幕截图为空，区域框选已取消");
                return;
            }

            var capturedBitmap = screenshot;
            screenshot = null;
            _handler.Post(() =>
            {
                if (!IsCurrentCapture(captureId))
                {
                    ReleaseBitmap(capturedBitmap);
                    return;
                }

                CompleteCapture(captureId);
                ShowRegionSelector(capturedBitmap);
            });
        }
        catch (Exception exception)
        {
            Log.Warn("KeywordFlipService", $"Region selector screenshot failed: {exception}");
            ReleaseBitmap(screenshot);
            result.HardwareBuffer?.Close();
            CompleteCapture(captureId);
            FinishRegionSelectorFailure("屏幕截图失败，区域框选已取消");
        }
    }

    private void ShowRegionSelector(Bitmap screenshot)
    {
        if (_windowManager is null || _regionSelector is not null)
        {
            ReleaseBitmap(screenshot);
            return;
        }

        var topPermille = Math.Clamp(Preferences.Get(CustomRegionTopKey, 900), 10, 990);
        var selector = new RegionSelectorView(
            this,
            screenshot,
            topPermille / 1000f,
            OnRegionSelectorSaved,
            OnRegionSelectorCancelled);
        var layout = new WindowManagerLayoutParams(
            WindowManagerLayoutParams.MatchParent,
            WindowManagerLayoutParams.MatchParent,
            WindowManagerTypes.AccessibilityOverlay,
            WindowManagerFlags.NotFocusable |
            WindowManagerFlags.LayoutInScreen |
            WindowManagerFlags.LayoutNoLimits,
            Format.Translucent)
        {
            Gravity = GravityFlags.Top | GravityFlags.Left
        };

        try
        {
            _windowManager.AddView(selector, layout);
            _regionSelector = selector;
            ProcessingLog.Add("区域框选已打开");
        }
        catch (Exception exception)
        {
            Log.Warn("KeywordFlipService", $"Region selector overlay failed: {exception}");
            selector.DisposeImage();
            Preferences.Set(RegionSelectionRequestedKey, false);
            ProcessingLog.Add("无法显示区域框选界面");
            if (_overlay is not null)
                _overlay.Visibility = ViewStates.Visible;
            else
                CreateOverlay();
        }
    }

    private void OnRegionSelectorSaved(float topRatio)
    {
        var topPermille = Math.Clamp((int)Math.Round(topRatio * 1000), 10, 990);
        Preferences.Set(CustomRegionTopKey, topPermille);
        Preferences.Set(RegionKey, "Custom");
        Preferences.Set(RegionSelectionRequestedKey, false);
        ProcessingLog.Add("已保存自定义识别区域", $"底部 {(1000 - topPermille) / 10d:0.#}% 屏高");
        RemoveRegionSelector(restoreOverlay: true);
        UpdateOverlay();
    }

    private void OnRegionSelectorCancelled()
    {
        Preferences.Set(RegionSelectionRequestedKey, false);
        ProcessingLog.Add("已取消区域框选");
        RemoveRegionSelector(restoreOverlay: true);
    }

    private void FinishRegionSelectorFailure(string message, string detail = "")
    {
        _handler.Post(() =>
        {
            if (!ReferenceEquals(_connectedService, this))
                return;

            Preferences.Set(RegionSelectionRequestedKey, false);
            ProcessingLog.Add(message, detail);
            RemoveRegionSelector(restoreOverlay: true);
            CreateOverlay();
        });
    }

    private void RemoveRegionSelector(bool restoreOverlay)
    {
        if (_regionSelector is not null)
        {
            try
            {
                _windowManager?.RemoveView(_regionSelector);
            }
            catch (Exception)
            {
            }
            _regionSelector.DisposeImage();
            _regionSelector = null;
        }

        if (restoreOverlay && Preferences.Get(OverlayVisibleKey, true))
        {
            if (_overlay is not null)
                _overlay.Visibility = ViewStates.Visible;
            else
                CreateOverlay();
            UpdateOverlay();
        }
    }

    private void OnScreenshot(AccessibilityService.ScreenshotResult result, RecognitionCapture capture)
    {
        using var buffer = result.HardwareBuffer;
        Bitmap? crop = null;
        try
        {
            if (!IsCurrentCapture(capture.Id))
                return;
            if (MainActivity.IsForeground)
            {
                CompleteCapture(capture.Id);
                return;
            }

            using var hardware = Bitmap.WrapHardwareBuffer(buffer, result.ColorSpace);
            var source = hardware?.Copy(Bitmap.Config.Argb8888!, false)
                ?? throw new InvalidOperationException("Screenshot bitmap is unavailable.");
            try
            {
                var (top, height) = RecognitionRegion.GetCrop(source.Height, capture.Region, capture.CustomTop);
                crop = Bitmap.CreateBitmap(source.Width, height, Bitmap.Config.Argb8888!);
                using (var canvas = new Canvas(crop))
                {
                    using var sourceRect = new Android.Graphics.Rect(0, top, source.Width, top + height);
                    using var cropRect = new Android.Graphics.Rect(0, 0, source.Width, height);
                    canvas.DrawBitmap(source, sourceRect, cropRect, null);
                    if (capture.OverlayBounds is { } bounds)
                    {
                        using var paint = new AndroidPaint { Color = AndroidColor.Black };
                        canvas.DrawRect(bounds.Left, bounds.Top - top, bounds.Right, bounds.Bottom - top, paint);
                    }
                }

                StartOcr(capture with { Width = source.Width, Height = source.Height }, crop);
                crop = null;
            }
            finally
            {
                ReleaseBitmap(source);
            }
        }
        catch (Exception exception)
        {
            ReleaseBitmap(crop);
            RecordCaptureFailure(capture.Id, "截图裁剪或 OCR 初始化失败", exception.GetType().Name, exception.Message);
        }
    }

    private void StartOcr(RecognitionCapture capture, Bitmap bitmap)
    {
        var recognizer = _recognizer ?? throw new InvalidOperationException("OCR is unavailable.");
        var listener = new OcrListener(this, capture, bitmap);
        recognizer.Process(InputImage.FromBitmap(bitmap, 0))
            .AddOnSuccessListener(listener)
            .AddOnFailureListener(listener);
    }

    private void OnOcrResult(Java.Lang.Object? value, Bitmap bitmap, RecognitionCapture capture)
    {
        try
        {
            if (!IsCurrentCapture(capture.Id) || !IsRecognitionCurrent(capture))
            {
                return;
            }

            using var recognized = value as Text;
            if (recognized is null)
                throw new InvalidOperationException("OCR returned no text result.");

            var text = NormalizeForMatch(recognized.GetText() ?? string.Empty);
            var keywords = GetKeywords();
            var match = FindKeyword(text, keywords);
            Log.Debug("KeywordFlipService",
                $"Frame {capture.Id}: window={capture.WindowId}, region={capture.Region}, {bitmap.Width}x{bitmap.Height}, source=original OCR, chars={text.Length}, match={match is not null}");

            if (match is null)
            {
                match = FindVisibleWindowKeyword(capture, keywords);
                if (match is null)
                {
                    OnKeywordMiss();
                    return;
                }
            }

            if (!_keywordActive || _lastMatch != match || _lastSwipeWindowId != capture.WindowId)
            {
                _swipeAttempt = 0;
                Log.Info("KeywordFlipService", $"Frame {capture.Id}: keyword matched through OCR or accessibility text");
            }
            _keywordActive = true;
            _consecutiveKeywordMisses = 0;
            _lastMatch = match;
            TrySwipeForPersistentKeyword(SystemClock.ElapsedRealtime(), capture, $"「{match}」");
        }
        catch (Exception exception)
        {
            RecordCaptureFailure(capture.Id, "OCR 识别失败", exception.GetType().Name, exception.Message);
        }
        finally
        {
            ReleaseBitmap(bitmap);
            CompleteCapture(capture.Id);
        }
    }

    private bool IsRecognitionCurrent(RecognitionCapture capture)
    {
        if (MainActivity.IsForeground || !IsRunning() || !Preferences.Get(OverlayVisibleKey, true) ||
            Preferences.Get(RegionSelectionRequestedKey, false) ||
            Preferences.Get(RegionKey, "Middle") != capture.Region ||
            (capture.Region == "Custom" && GetCustomRegionTop() != capture.CustomTop))
            return false;

        using var window = RootInActiveWindow;
        return window?.PackageName != PackageName && window?.WindowId == capture.WindowId;
    }

    private string? FindVisibleWindowKeyword(RecognitionCapture capture, string[] keywords)
    {
        using var root = RootInActiveWindow;
        if (root is null || root.WindowId != capture.WindowId)
            return null;

        var (top, height) = RecognitionRegion.GetCrop(capture.Height, capture.Region, capture.CustomTop);
        using var bounds = new Android.Graphics.Rect();
        var nodesRemaining = 120;
        return FindInNode(root);

        string? FindInNode(AccessibilityNodeInfo node)
        {
            nodesRemaining--;
            if (!node.VisibleToUser)
                return null;

            node.GetBoundsInScreen(bounds);
            // A node can represent an entire container; only use labels contained in the crop.
            if (bounds.Top >= top && bounds.Bottom <= top + height &&
                bounds.Width() > 0 && bounds.Height() > 0 && bounds.Right > 0 && bounds.Left < capture.Width)
            {
                var match = FindKeyword(NormalizeForMatch(node.Text ?? string.Empty), keywords)
                    ?? FindKeyword(NormalizeForMatch(node.ContentDescription ?? string.Empty), keywords);
                if (match is not null)
                    return match;
            }

            for (var i = 0; i < node.ChildCount && nodesRemaining > 0; i++)
            {
                using var child = node.GetChild(i);
                if (child is null)
                    continue;
                var match = FindInNode(child);
                if (match is not null)
                    return match;
            }

            return null;
        }
    }

    private void RecordCaptureFailure(long captureId, string title, string reason, string? message)
    {
        if (!CompleteCapture(captureId) || MainActivity.IsForeground)
            return;
        Log.Warn("KeywordFlipService", $"Frame {captureId}: {title}: {message ?? "unknown error"}");
        ProcessingLog.Add(title, $"{reason}，下一轮继续识别");
    }

    private void OnKeywordMiss()
    {
        _consecutiveKeywordMisses++;
        ProcessingLog.Add("未识别到翻页关键词", "截图 OCR 和页面无障碍节点文本均未匹配关键词");
        if (_consecutiveKeywordMisses < 2)
            return;

        if (_keywordActive)
        {
            _keywordActive = false;
            Log.Info("KeywordFlipService", "Keyword absent in two consecutive OCR frames; treating target as cleared");
        }

        _lastMatch = "";
    }

    private void TrySwipeForPersistentKeyword(long now, RecognitionCapture capture, string matchDetail)
    {
        if (_gestureInProgress)
        {
            ProcessingLog.Add("命中翻页关键词，等待手势结果", matchDetail);
            return;
        }

        if (now < _nextSwipeAllowedAt)
        {
            ProcessingLog.Add("命中翻页关键词，冷却中", matchDetail);
            return;
        }

        var width = capture.Width;
        var height = capture.Height;
        var direction = Preferences.Get(DirectionKey, "Up");
        var (crossAxis, nearEdge, farEdge, duration) = direction == "Up"
            ? (_swipeAttempt % 2 == 0 ? 0.18f : 0.82f, 0.60f, 0.40f, 220)
            : (_swipeAttempt % 3) switch
        {
            1 => (0.42f, 0.84f, 0.25f, 240),
            2 => (0.60f, 0.73f, 0.20f, 400),
            _ => (0.50f, 0.78f, 0.32f, 320)
        };
        using var path = new Android.Graphics.Path();
        switch (direction)
        {
            case "Down":
                path.MoveTo(width * crossAxis, height * farEdge);
                path.LineTo(width * crossAxis, height * nearEdge);
                break;
            case "Left":
                path.MoveTo(width * nearEdge, height * crossAxis);
                path.LineTo(width * (1 - nearEdge), height * crossAxis);
                break;
            case "Right":
                path.MoveTo(width * (1 - nearEdge), height * crossAxis);
                path.LineTo(width * nearEdge, height * crossAxis);
                break;
            default:
                path.MoveTo(width * crossAxis, height * nearEdge);
                path.LineTo(width * crossAxis, height * farEdge);
                break;
        }

        var gestureId = ++_gestureSequence;
        _activeGestureId = gestureId;
        _gestureInProgress = true;
        _gestureStartedAt = now;
        _lastSwipeWindowId = capture.WindowId;
        var attempt = ++_swipeAttempt;
        ProcessingLog.Add("命中翻页关键词", matchDetail);
        try
        {
            using var builder = new GestureDescription.Builder();
            using var stroke = new GestureDescription.StrokeDescription(path, 0, duration);
            builder.AddStroke(stroke);
            using var gesture = builder.Build() ?? throw new InvalidOperationException("Gesture creation failed.");
            var accepted = DispatchGesture(gesture, new SwipeResultCallback(this, gestureId), _handler);
            if (accepted)
            {
                Log.Info("KeywordFlipService", $"Gesture {gestureId} accepted, frame={capture.Id}, direction={direction}, attempt={attempt}, cross={crossAxis:0.000}, near={nearEdge:0.000}, far={farEdge:0.000}, duration={duration}ms");
            }
            else
            {
                _gestureInProgress = false;
                _activeGestureId = 0;
                _nextSwipeAllowedAt = now + FailedGestureRetryMs;
                Log.Warn("KeywordFlipService", $"Gesture {gestureId} was rejected");
                ProcessingLog.Add("系统未接受滑动", "1 秒后可重试");
            }
        }
        catch (Exception exception)
        {
            _gestureInProgress = false;
            _activeGestureId = 0;
            _nextSwipeAllowedAt = now + FailedGestureRetryMs;
            Log.Warn("KeywordFlipService", $"Gesture {gestureId} dispatch threw: {exception}");
            ProcessingLog.Add("滑动派发异常", $"{exception.GetType().Name}，1 秒后可重试");
        }
    }

    private void OnGestureResult(long gestureId, bool completed)
    {
        if (_activeGestureId != gestureId)
            return;

        _activeGestureId = 0;
        _gestureInProgress = false;
        if (completed)
        {
            var cooldownMs = Math.Clamp(Preferences.Get(SwipeCooldownKey, 4), 1, 20) * 500L;
            _nextSwipeAllowedAt = SystemClock.ElapsedRealtime() + cooldownMs;
            Preferences.Set(SwipeCountKey, Preferences.Get(SwipeCountKey, 0) + 1);
            Log.Info("KeywordFlipService", $"Gesture {gestureId} completed; next swipe allowed in {cooldownMs}ms after a fresh match");
            ProcessingLog.Add("翻页手势已完成", $"Android 已确认滑动，冷却 {cooldownMs / 1000d:0.#} 秒");
        }
        else
        {
            _nextSwipeAllowedAt = SystemClock.ElapsedRealtime() + FailedGestureRetryMs;
            Log.Warn("KeywordFlipService", $"Gesture {gestureId} was cancelled");
            ProcessingLog.Add("滑动被系统取消", "1 秒后可重试");
        }

        UpdateOverlay();
    }

    private bool IsCurrentCapture(long captureId) =>
        Interlocked.Read(ref _activeCaptureId) == captureId;

    private bool CompleteCapture(long captureId) =>
        Interlocked.CompareExchange(ref _activeCaptureId, 0, captureId) == captureId;

    private static string NormalizeForMatch(string value) =>
        string.Concat(value.Normalize(NormalizationForm.FormKC).Where(character =>
            !char.IsWhiteSpace(character) && char.GetUnicodeCategory(character) != UnicodeCategory.Format));

    private static string? FindKeyword(string normalizedText, string[] keywords)
    {
        foreach (var keyword in keywords)
        {
            var normalizedKeyword = NormalizeForMatch(keyword);
            if (normalizedKeyword.Length > 0 &&
                normalizedText.Contains(normalizedKeyword, StringComparison.OrdinalIgnoreCase))
                return keyword;
        }

        return null;
    }

    private static void ReleaseBitmap(Bitmap? bitmap)
    {
        if (bitmap is null)
            return;

        try
        {
            if (!bitmap.IsRecycled)
                bitmap.Recycle();
        }
        catch (Exception exception)
        {
            Log.Warn("KeywordFlipService", $"Bitmap pixel release failed: {exception.Message}");
        }
        finally
        {
            bitmap.Dispose();
        }
    }

    private int GetCustomRegionTop() => Math.Clamp(Preferences.Get(CustomRegionTopKey, 900), 0, 990);

    private (int Left, int Top, int Right, int Bottom)? GetOverlayBounds()
    {
        if (_overlay is not { IsShown: true, Width: > 0, Height: > 0 } overlay)
            return null;

        var location = new int[2];
        overlay.GetLocationOnScreen(location);
        return (location[0], location[1], location[0] + overlay.Width, location[1] + overlay.Height);
    }

    private static string DescribeScreenshotError(int errorCode)
    {
        var reason = (ScreenshotError)errorCode switch
        {
            ScreenshotError.InternalError => "系统截图内部错误",
            ScreenshotError.NoAccessibilityAccess => "无障碍截图权限不可用",
            ScreenshotError.IntervalTimeShort => "截图间隔过短",
            ScreenshotError.InvalidDisplay => "目标显示屏不可用",
            ScreenshotError.InvalidWindow => "目标窗口不可用",
            ScreenshotError.SecureWindow => "目标窗口限制截图",
            _ => "系统未提供具体原因"
        };
        return $"{reason}（错误码 {errorCode}）";
    }

    private sealed class SwipeResultCallback(KeywordFlipService owner, long gestureId) : AccessibilityService.GestureResultCallback
    {
        public override void OnCompleted(GestureDescription? gestureDescription) =>
            owner.OnGestureResult(gestureId, completed: true);

        public override void OnCancelled(GestureDescription? gestureDescription) =>
            owner.OnGestureResult(gestureId, completed: false);
    }

    private void CreateOverlay()
    {
        if (_windowManager is null || _overlay is not null || !Preferences.Get(OverlayVisibleKey, true))
            return;
        if (SystemClock.ElapsedRealtime() < _nextOverlayRetryAt)
            return;

        var density = Resources?.DisplayMetrics?.Density ?? 1f;
        _overlayLabel = new TextView(this)
        {
            Text = "识别已暂停  ·  点按切换",
            TextSize = 13,
            Gravity = GravityFlags.Center
        };
        _overlayLabel.SetTextColor(Android.Graphics.Color.White);
        _overlayLabel.SetPadding((int)(15 * density), (int)(11 * density), (int)(15 * density), (int)(11 * density));

        _overlay = new LinearLayout(this)
        {
            Orientation = Orientation.Horizontal,
        };
        _overlay.SetGravity(GravityFlags.Center);
        _overlay.Background = new GradientDrawable();
        ((GradientDrawable)_overlay.Background).SetColor(Android.Graphics.Color.Argb(145, 25, 42, 36));
        ((GradientDrawable)_overlay.Background).SetCornerRadius(24 * density);
        _overlayLabel.SetIncludeFontPadding(false);
        _overlay.AddView(_overlayLabel);
        _overlay.SetOnTouchListener(new OverlayTouchListener(this));

        _overlayParams = new WindowManagerLayoutParams(
            (int)(220 * density),
            WindowManagerLayoutParams.WrapContent,
            WindowManagerTypes.AccessibilityOverlay,
            WindowManagerFlags.NotFocusable | WindowManagerFlags.LayoutInScreen,
            Format.Translucent)
        {
            Gravity = GravityFlags.Top | GravityFlags.Left,
            X = (int)(12 * density),
            Y = (int)(260 * density)
        };

        try
        {
            _windowManager.AddView(_overlay, _overlayParams);
            _nextOverlayRetryAt = 0;
        }
        catch (Exception exception)
        {
            Log.Warn("KeywordFlipService", $"Floating overlay creation failed: {exception}");
            _nextOverlayRetryAt = SystemClock.ElapsedRealtime() + OverlayRetryDelayMs;
            RemoveOverlay();
        }
    }

    private void RemoveOverlay()
    {
        var overlay = _overlay;
        _overlay = null;
        _overlayLabel = null;
        _overlayParams = null;
        _overlayCollapsed = false;

        if (overlay is not null)
        {
            try
            {
                _windowManager?.RemoveView(overlay);
            }
            catch (Exception)
            {
            }
            finally
            {
                overlay.Dispose();
            }
        }
    }

    private void UpdateOverlay()
    {
        if (_overlayLabel is null)
            return;
        if (_overlayCollapsed)
        {
            var sessionCount = Math.Max(
                0,
                Preferences.Get(SwipeCountKey, 0) - Preferences.Get(SessionSwipeBaselineKey, 0));
            _overlayLabel.Text = sessionCount.ToString();
            return;
        }
        _overlayLabel.SetTextColor(Android.Graphics.Color.White);
        var running = IsRunning();
        _overlayLabel.Text = running
            ? $"识别中 · {_lastMatch}  ·  {Preferences.Get(SwipeCountKey, 0)}次".TrimEnd(' ')
            : "识别已暂停  ·  点按切换";
        _overlayLabel.Alpha = running ? 1f : 0.75f;
    }

    private void SetOverlayCollapsed(bool collapsed)
    {
        if (_overlay is null || _overlayLabel is null || _overlayParams is null || _windowManager is null)
            return;

        var density = Resources?.DisplayMetrics?.Density ?? 1f;
        const int collapsedDiameterDp = 36;
        var width = (int)((collapsed ? collapsedDiameterDp : 220) * density);
        _overlayCollapsed = collapsed;
        _overlayParams.Width = width;
        _overlayParams.Height = collapsed ? width : WindowManagerLayoutParams.WrapContent;
        _overlayLabel.Text = collapsed
            ? Math.Max(0, Preferences.Get(SwipeCountKey, 0) - Preferences.Get(SessionSwipeBaselineKey, 0)).ToString()
            : "";
        _overlayLabel.TextSize = collapsed ? 10 : 13;
        _overlayLabel.SetTextColor(Android.Graphics.Color.White);
        if (_overlay.Background is GradientDrawable background)
            background.SetColor(Android.Graphics.Color.Argb(145, 25, 42, 36));
        _overlayLabel.Gravity = GravityFlags.Center;
        _overlayLabel.LayoutParameters = new LinearLayout.LayoutParams(
            collapsed ? width : WindowManagerLayoutParams.WrapContent,
            collapsed ? width : WindowManagerLayoutParams.WrapContent);
        _overlayLabel.SetPadding(
            collapsed ? 0 : (int)(15 * density),
            collapsed ? 0 : (int)(11 * density),
            collapsed ? 0 : (int)(15 * density),
            collapsed ? 0 : (int)(11 * density));
        var screenWidth = Resources?.DisplayMetrics?.WidthPixels ?? width;
        _overlayParams.X = _overlayOnRight ? Math.Max(0, screenWidth - width) : 0;
        try
        {
            _windowManager.UpdateViewLayout(_overlay, _overlayParams);
        }
        catch (Exception)
        {
        }
    }

    private void ToggleRunning()
    {
        var running = !IsRunning();
        SetRunning(running);
        ProcessingLog.Add(running ? "已开启识别" : "已暂停识别");
        _nextSwipeAllowedAt = 0;
        _keywordActive = false;
        _consecutiveKeywordMisses = 0;
        UpdateOverlay();
    }

    private void RequestRegionSelection()
    {
        Preferences.Set(RegionSelectionRequestedKey, true);
        ProcessingLog.Add("正在准备区域框选");
    }

    private static bool IsRunning() => Preferences.Get(RunningKey, false);
    private static void SetRunning(bool running) => Preferences.Set(RunningKey, running);

    private static string[] GetKeywords() =>
        Preferences.Get(KeywordsKey, "上滑继续观看")
            .Split(new[] { ',', '，', ';', '；', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(value => value.Trim())
            .Where(value => value.Length > 0)
            .ToArray();

    private sealed class RegionSelectorCaptureCallback(KeywordFlipService owner, long captureId)
        : Java.Lang.Object, AccessibilityService.ITakeScreenshotCallback
    {
        public void OnSuccess(AccessibilityService.ScreenshotResult? screenshot)
        {
            if (screenshot is null)
            {
                if (!owner.IsCurrentCapture(captureId))
                    return;
                owner.CompleteCapture(captureId);
                owner.FinishRegionSelectorFailure("系统未返回截图，区域框选已取消");
                return;
            }

            owner.OnRegionSelectorScreenshot(screenshot, captureId);
        }

        public void OnFailure(int errorCode)
        {
            if (!owner.IsCurrentCapture(captureId))
                return;
            owner.CompleteCapture(captureId);
            Log.Warn("KeywordFlipService", $"Region selector screenshot failed with error {errorCode}");
            owner.FinishRegionSelectorFailure("框选截图失败", DescribeScreenshotError(errorCode));
        }
    }

    private sealed record RecognitionCapture(long Id, int? WindowId, string Region, int CustomTop,
        (int Left, int Top, int Right, int Bottom)? OverlayBounds, int Width = 0, int Height = 0);

    private sealed class ScreenCaptureCallback(KeywordFlipService owner, RecognitionCapture capture)
        : Java.Lang.Object, AccessibilityService.ITakeScreenshotCallback
    {
        public void OnSuccess(AccessibilityService.ScreenshotResult? screenshot)
        {
            if (screenshot is null)
            {
                owner.RecordCaptureFailure(capture.Id, "截图失败", "系统未返回截图", null);
                return;
            }
            owner.OnScreenshot(screenshot, capture);
        }

        public void OnFailure(int errorCode)
        {
            if (!owner.CompleteCapture(capture.Id) || MainActivity.IsForeground)
                return;

            Log.Warn("KeywordFlipService", $"Frame {capture.Id}: screenshot failed with error {errorCode}");
            ProcessingLog.Add("截图失败", $"{DescribeScreenshotError(errorCode)}，本轮未执行 OCR");
        }
    }

    private sealed class OcrListener(KeywordFlipService owner, RecognitionCapture capture, Bitmap bitmap)
        : Java.Lang.Object, IOnSuccessListener, IOnFailureListener
    {
        public void OnSuccess(Java.Lang.Object? result)
        {
            try
            {
                owner.OnOcrResult(result, bitmap, capture);
            }
            finally
            {
                Dispose();
            }
        }

        public void OnFailure(Java.Lang.Exception? error)
        {
            try
            {
                ReleaseBitmap(bitmap);
                owner.RecordCaptureFailure(capture.Id, "OCR 识别失败", "原图识别失败", error?.Message);
            }
            finally
            {
                Dispose();
            }
        }
    }

    private sealed class RegionSelectorView : AndroidView
    {
        private readonly Bitmap _screenshot;
        private readonly System.Action<float> _onSave;
        private readonly System.Action _onCancel;
        private readonly AndroidPaint _paint = new(PaintFlags.AntiAlias);
        private float _topRatio;
        private bool _dragging;
        private int _pressedButton;
        private bool _disposed;
        private AndroidRectF _cancelBounds = new();
        private AndroidRectF _saveBounds = new();

        public RegionSelectorView(
            KeywordFlipService owner,
            Bitmap screenshot,
            float initialTopRatio,
            System.Action<float> onSave,
            System.Action onCancel) : base(owner)
        {
            _screenshot = screenshot;
            _topRatio = initialTopRatio;
            _onSave = onSave;
            _onCancel = onCancel;
            ContentDescription = "自定义识别区域。拖动水平分界线调整区域高度。";
        }

        public void DisposeImage()
        {
            if (_disposed)
                return;
            _disposed = true;
            ReleaseBitmap(_screenshot);
        }

        protected override void OnDraw(Canvas canvas)
        {
            base.OnDraw(canvas);
            var width = Width;
            var height = Height;
            if (width <= 0 || height <= 0 || _screenshot.IsRecycled)
                return;

            var density = Resources?.DisplayMetrics?.Density ?? 1f;
            var boundaryY = height * _topRatio;
            var screenRect = new Android.Graphics.Rect(0, 0, width, height);
            _paint.Reset();
            _paint.AntiAlias = true;
            _paint.FilterBitmap = true;
            canvas.DrawBitmap(_screenshot, null, screenRect, _paint);

            _paint.Reset();
            _paint.Color = AndroidColor.Argb(168, 4, 9, 8);
            canvas.DrawRect(0, 0, width, boundaryY, _paint);

            _paint.Color = AndroidColor.Argb(28, 16, 190, 133);
            canvas.DrawRect(0, boundaryY, width, height, _paint);

            _paint.Color = AndroidColor.Argb(62, 242, 255, 250);
            _paint.StrokeWidth = Math.Max(1, density * 0.6f);
            for (var x = width / 3f; x < width; x += width / 3f)
                canvas.DrawLine(x, boundaryY, x, height, _paint);
            for (var y = boundaryY + (height - boundaryY) / 3f; y < height; y += (height - boundaryY) / 3f)
                canvas.DrawLine(0, y, width, y, _paint);

            _paint.Color = AndroidColor.Rgb(38, 226, 172);
            _paint.StrokeWidth = Math.Max(2, density * 2);
            canvas.DrawLine(0, boundaryY, width, boundaryY, _paint);

            var handleWidth = 34 * density;
            var handleHeight = 7 * density;
            var handle = new AndroidRectF(
                width / 2f - handleWidth / 2f,
                boundaryY - handleHeight / 2f,
                width / 2f + handleWidth / 2f,
                boundaryY + handleHeight / 2f);
            _paint.Color = AndroidColor.Argb(210, 0, 0, 0);
            canvas.DrawRoundRect(handle, handleHeight / 2f, handleHeight / 2f, _paint);
            handle.Inset(1.5f * density, 1.5f * density);
            _paint.Color = AndroidColor.White;
            canvas.DrawRoundRect(handle, handleHeight / 2f, handleHeight / 2f, _paint);

            DrawTitle(canvas, width, density);
            DrawActionButtons(canvas, width, height, boundaryY, density);
        }

        private void DrawTitle(Canvas canvas, int width, float density)
        {
            var left = 16 * density;
            var top = 54 * density;
            var title = new AndroidRectF(left, top, width - left, top + 42 * density);
            _paint.Color = AndroidColor.Argb(220, 15, 23, 21);
            canvas.DrawRoundRect(title, 12 * density, 12 * density, _paint);
            _paint.Color = AndroidColor.White;
            _paint.TextSize = 16 * density;
            _paint.SetTypeface(Typeface.Create("sans-serif-medium", TypefaceStyle.Normal));
            _paint.TextAlign = AndroidPaint.Align.Left;
            var centerY = (title.Top + title.Bottom) / 2f;
            canvas.DrawText("自定义识别区域", title.Left + 14 * density, centerY + 5 * density, _paint);
            _paint.TextSize = 13 * density;
            _paint.Color = AndroidColor.Rgb(158, 242, 217);
            _paint.TextAlign = AndroidPaint.Align.Right;
            canvas.DrawText("全屏宽", title.Right - 14 * density, centerY + 4 * density, _paint);
        }

        private void DrawActionButtons(Canvas canvas, int width, int height, float boundaryY, float density)
        {
            var margin = 16 * density;
            var gap = 10 * density;
            var buttonHeight = 44 * density;
            var safeGap = 12 * density;
            var selectedSpace = height - boundaryY;
            var discardedSpace = boundaryY;

            var fitsSelected = selectedSpace >= buttonHeight + safeGap * 2;
            var fitsDiscarded = discardedSpace >= buttonHeight + safeGap * 2;
            var useSelected = fitsSelected || (!fitsDiscarded && selectedSpace >= discardedSpace);
            var top = useSelected
                ? Math.Min(height - buttonHeight - safeGap, boundaryY + safeGap)
                : Math.Max(safeGap, boundaryY - buttonHeight - safeGap);
            var buttonWidth = (width - margin * 2 - gap) / 2f;
            _cancelBounds = new AndroidRectF(margin, top, margin + buttonWidth, top + buttonHeight);
            _saveBounds = new AndroidRectF(margin + buttonWidth + gap, top, width - margin, top + buttonHeight);

            DrawButton(canvas, _cancelBounds, "取消", AndroidColor.Rgb(39, 49, 46), density);
            DrawButton(canvas, _saveBounds, "保存", AndroidColor.Rgb(22, 168, 120), density);
        }

        private void DrawButton(Canvas canvas, AndroidRectF bounds, string text, AndroidColor background, float density)
        {
            _paint.Color = background;
            canvas.DrawRoundRect(bounds, 8 * density, 8 * density, _paint);
            _paint.Color = AndroidColor.White;
            _paint.TextSize = 16 * density;
            _paint.SetTypeface(Typeface.Create("sans-serif-medium", TypefaceStyle.Normal));
            _paint.TextAlign = AndroidPaint.Align.Center;
            canvas.DrawText(text, (bounds.Left + bounds.Right) / 2f, (bounds.Top + bounds.Bottom) / 2f + 5 * density, _paint);
        }

        public override bool OnTouchEvent(MotionEvent? e)
        {
            if (e is null)
                return true;

            var density = Resources?.DisplayMetrics?.Density ?? 1f;
            var boundaryY = Height * _topRatio;
            switch (e.Action)
            {
                case MotionEventActions.Down:
                    _pressedButton = _cancelBounds.Contains(e.GetX(), e.GetY()) ? 1 :
                        _saveBounds.Contains(e.GetX(), e.GetY()) ? 2 : 0;
                    _dragging = _pressedButton == 0 && Math.Abs(e.GetY() - boundaryY) <= 34 * density;
                    return true;
                case MotionEventActions.Move:
                    if (_dragging)
                    {
                        var minTop = Math.Max(40 * density, Height * 0.01f);
                        var maxTop = Height - Math.Max(40 * density, Height * 0.01f);
                        _topRatio = Math.Clamp(e.GetY(), minTop, maxTop) / Math.Max(1f, Height);
                        Invalidate();
                    }
                    return true;
                case MotionEventActions.Up:
                    if (_pressedButton == 1 && _cancelBounds.Contains(e.GetX(), e.GetY()))
                        _onCancel();
                    else if (_pressedButton == 2 && _saveBounds.Contains(e.GetX(), e.GetY()))
                        _onSave(_topRatio);
                    _dragging = false;
                    _pressedButton = 0;
                    return true;
                case MotionEventActions.Cancel:
                    _dragging = false;
                    _pressedButton = 0;
                    return true;
                default:
                    return true;
            }
        }
    }

    private sealed class OverlayTouchListener(KeywordFlipService owner) : Java.Lang.Object, Android.Views.View.IOnTouchListener
    {
        private float _downX;
        private float _downY;
        private int _startX;
        private int _startY;
        private bool _moved;

        public bool OnTouch(Android.Views.View? view, MotionEvent? e)
        {
            if (e is null || owner._overlayParams is null || owner._overlay is null || owner._windowManager is null)
                return false;

            switch (e.Action)
            {
                case MotionEventActions.Down:
                    _downX = e.RawX;
                    _downY = e.RawY;
                    _startX = owner._overlayParams.X;
                    _startY = owner._overlayParams.Y;
                    _moved = false;
                    return true;
                case MotionEventActions.Move:
                    var dx = e.RawX - _downX;
                    var dy = e.RawY - _downY;
                    if (Math.Abs(dx) + Math.Abs(dy) > 12)
                        _moved = true;
                    if (_moved)
                    {
                        owner._overlayParams.X = _startX + (int)dx;
                        owner._overlayParams.Y = _startY + (int)dy;
                        owner._windowManager.UpdateViewLayout(owner._overlay, owner._overlayParams);
                    }
                    return true;
                case MotionEventActions.Up:
                    if (_moved)
                    {
                        var screenWidth = owner.Resources?.DisplayMetrics?.WidthPixels ?? 0;
                        owner._overlayOnRight = owner._overlayParams.X + owner._overlay.Width / 2 >= screenWidth / 2;
                        owner._overlayParams.X = owner._overlayOnRight
                            ? Math.Max(0, screenWidth - owner._overlay.Width)
                            : 0;
                        owner._windowManager.UpdateViewLayout(owner._overlay, owner._overlayParams);
                        owner.SetOverlayCollapsed(true);
                    }
                    else if (e.EventTime - e.DownTime >= 700)
                        owner.RequestRegionSelection();
                    else if (owner._overlayCollapsed)
                        owner.SetOverlayCollapsed(false);
                    else
                        owner.ToggleRunning();
                    return true;
                default:
                    return true;
            }
        }
    }
}
