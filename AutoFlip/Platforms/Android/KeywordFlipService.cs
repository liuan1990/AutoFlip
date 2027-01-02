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
public sealed partial class KeywordFlipService : AccessibilityService
{
    private const int NotificationId = 7301;
    private const string NotificationChannelId = "keyword_flip_active";
    private const string RunningKey = "autoflip.running";
    private const string KeywordsKey = "autoflip.keywords";
    private const string DirectionKey = "autoflip.direction";
    private const string RegionKey = "autoflip.region";
    private const string CustomRegionTopKey = "autoflip.customRegionTopPermille";
    private const string IntervalKey = "autoflip.intervalHalfSeconds";
    private const string SwipeCooldownKey = "autoflip.swipeCooldownHalfSeconds";
    private const string OverlayVisibleKey = "autoflip.overlayVisible";
    private const string DebugProfileKey = "autoflip.debugProfile";
    private const long CaptureTimeoutMs = 4_000;
    private const long OcrTimeoutMs = 7_000;
    private int _consecutiveFailures;
    private const long GestureTimeoutMs = 3000;
    private const long FailedGestureRetryMs = 1000;
    private const long MinimumCaptureIntervalMs = 500;
    private const long WindowEventPollSpacingMs = 80;
    private const int MinimumOcrHeightPx = 512;
    private const long OverlayRetryDelayMs = 3000;
    private const long ForegroundRetryDelayMs = 30000;
    private const long RegionSelectionTimeoutMs = 15000;
    private const string ControlsWindowTitle = "AutoFlip controls";
    private const string SelectorWindowTitle = "AutoFlip region selector";
    private static KeywordFlipService? _connectedService;
    private readonly Handler _handler = new(Looper.MainLooper!);
    // Only one capture ID is active. If its worker stalls during native pixel
    // copy, the next request can use an idle/new thread. Keep the executor
    // alive for late system callbacks so their HardwareBuffers can be closed.
    private static readonly IExecutorService ScreenshotExecutor = Executors.NewCachedThreadPool()!;
    private static readonly SemaphoreSlim PixelSlots = new(2, 2);
    private ITextRecognizer? _recognizer;
    private IWindowManager? _windowManager;
    private PowerManager? _powerManager;
    private KeyguardManager? _keyguardManager;
    private string? _savedPackages;
    private HashSet<string> _allowedPackages = new(StringComparer.Ordinal);
    private ForegroundWindow? _foregroundWindow;
    private ForegroundWindow? _regionWindow;
    private long _regionSelectionUntil;
    private long _ocrCaptureId;
    private long _ocrStartedAt;
    private LinearLayout? _overlay;
    private TextView? _overlayLabel;
    private WindowManagerLayoutParams? _overlayParams;
    private RegionSelectorView? _regionSelector;
    private bool _overlayCollapsed;
    private bool _overlayOnRight;
    private long _nextOverlayRetryAt;
    private bool _foregroundActive;
    private bool _windowInvalidated;
    private long _nextForegroundRetryAt;
    private long _lastCaptureAt;
    private readonly CaptureGate _frames = new();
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

    // Use stable Java callback identities. Handler's Action wrapper removes
    // its delegate mapping after invoking it, including any newly posted
    // instance for the same delegate, so delayed work can escape cancellation.
    private readonly ServiceCallback _poll;
    private readonly ServiceCallback _heartbeat;
    private long _pollAt;
    private long _lastPoll;
    private long _lastHeartbeatAt;
    private int _pollsSinceHeartbeat;

    public KeywordFlipService()
    {
        _poll = new(Poll);
        _heartbeat = new(CheckPolling);
    }

    internal static bool IsConnected => _connectedService is not null;

    protected override void OnServiceConnected()
    {
        base.OnServiceConnected();
        if (!ReferenceEquals(_connectedService, this))
        {
            _connectedService?.StopProcessing();
            _connectedService = this;
        }
        _handler.RemoveCallbacks(_poll);
        _handler.RemoveCallbacks(_heartbeat);
        _pollAt = 0;
        _lastPoll = SystemClock.UptimeMillis();
        _lastHeartbeatAt = _lastPoll;
        _pollsSinceHeartbeat = 0;
        ForgetIdentity();
        _consecutiveFailures = 0;
        _powerManager = GetSystemService(PowerService) as PowerManager;
        _keyguardManager = GetSystemService(KeyguardService) as KeyguardManager;
        _ = ProfileStore();
        _nextForegroundRetryAt = 0;
        ProcessingLog.Add("无障碍服务已连接");
        Log.Info("KeywordFlipService", "Accessibility service connected");
        SchedulePoll(0);
        _handler.PostDelayed(_heartbeat, 3_000);
    }

    // Activity callbacks, window events, polling and gesture dispatch are serialized on the main thread.
    internal static void RefreshAfterSettingsChange()
    {
        _connectedService?.SchedulePoll(0);
    }

    private void SchedulePoll(long delay)
    {
        // A burst of accessibility events must not push an already queued
        // poll to the end of the main thread's queue over and over.
        var due = SystemClock.UptimeMillis() + delay;
        if (_pollAt != 0 && _pollAt <= due) return;
        if (_pollAt != 0) _handler.RemoveCallbacks(_poll);
        _pollAt = _handler.PostDelayed(_poll, delay) ? due : 0;
    }

    private void CheckPolling()
    {
        if (!ReferenceEquals(_connectedService, this)) return;
        var now = SystemClock.UptimeMillis();
        if (IsDebugProfilingEnabled())
            Log.Debug("KeywordFlipService", $"Polling heartbeat: polls={_pollsSinceHeartbeat}, span={now - _lastHeartbeatAt}ms");
        _lastHeartbeatAt = now;
        _pollsSinceHeartbeat = 0;
        if (now - _lastPoll >= 3_000)
        {
            _handler.RemoveCallbacks(_poll);
            _pollAt = 0;
            SchedulePoll(0);
            Log.Warn("KeywordFlipService", "Polling heartbeat overdue; poll requeued");
            ProcessingLog.Add("检测到轮询停顿", "已重新安排识别任务");
        }
        _handler.PostDelayed(_heartbeat, 3_000);
    }

    internal static void PrepareRegionSelection() => _connectedService?.RequestRegionSelection();

    public override void OnAccessibilityEvent(AccessibilityEvent? accessibilityEvent)
    {
        if (accessibilityEvent is null || !ReferenceEquals(_connectedService, this))
            return;

        if (accessibilityEvent.EventType == EventTypes.ViewScrolled)
        {
            // Scroll events are evidence only for a recent gesture in the
            // same selected window. They never schedule another capture.
            if (_foregroundWindow is { } scrolled && _episode is { Attempts: > 0 } &&
                _adaptiveGestureUptime != 0 && accessibilityEvent.WindowId == scrolled.Id &&
                accessibilityEvent.PackageName == scrolled.Package &&
                accessibilityEvent.EventTime - _adaptiveGestureUptime is >= 0 and <= 2_000 &&
                (Math.Abs((long)accessibilityEvent.ScrollDeltaY) >= Math.Max(16, scrolled.Height / 12) ||
                 Math.Abs((long)accessibilityEvent.ScrollDeltaX) >= Math.Max(16, scrolled.Width / 12)))
                _evidence.MarkScrolled();
            return;
        }

        if (accessibilityEvent.WindowId == _identityWindow &&
            ((accessibilityEvent.EventType == EventTypes.WindowsChanged &&
              (accessibilityEvent.WindowChanges & (WindowsChange.Removed | WindowsChange.Added)) != 0) ||
             (accessibilityEvent.EventType == EventTypes.WindowStateChanged &&
              accessibilityEvent.PackageName is { } owner && _identityPackage is not null && owner != _identityPackage)))
            ForgetIdentity();

        // Invalidate a pending frame even if the user switches away and back between two polls.
        if (_foregroundWindow is { } target &&
            ((accessibilityEvent.EventType == EventTypes.WindowStateChanged &&
              accessibilityEvent.PackageName is { } package && package != PackageName &&
              (package != target.Package || accessibilityEvent.WindowId != target.Id)) ||
             (accessibilityEvent.EventType == EventTypes.WindowsChanged &&
              accessibilityEvent.WindowId == target.Id &&
              (accessibilityEvent.WindowChanges & (WindowsChange.Removed | WindowsChange.Bounds)) != 0)))
        {
            InvalidateWindow();
        }
        // Cancel stale frames immediately above, but merge the follow-up reads
        // when the window manager emits several changes during an animation.
        SchedulePoll(Math.Max(0, _lastPoll + WindowEventPollSpacingMs - SystemClock.UptimeMillis()));
    }

    public override void OnInterrupt()
    {
        if (!ReferenceEquals(_connectedService, this))
            return;

        InvalidateWindow();
        _activeGestureId = 0;
        _gestureInProgress = false;
        if (_adaptiveGesture)
            FinishAdaptiveGesture(false);
        _nextSwipeAllowedAt = SystemClock.ElapsedRealtime() + FailedGestureRetryMs;
        Log.Info("KeywordFlipService", "System interrupted accessibility feedback; recognition remains armed");
        RefreshAfterSettingsChange();
    }

    private void InvalidateWindow()
    {
        _frames.Cancel();
        _windowInvalidated = true;
    }

    public override bool OnUnbind(Intent? intent)
    {
        Log.Info("KeywordFlipService", "Accessibility service unbound");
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
        CloseRecognizer();
        _poll.Dispose();
        _heartbeat.Dispose();
        base.OnDestroy();
    }

    private void CloseRecognizer()
    {
        var previous = _recognizer;
        _recognizer = null;
        if (previous is null) return;
        try { previous.Close(); }
        catch (Exception e) { Log.Warn("KeywordFlipService", $"OCR cleanup: {e.Message}"); }
    }

    private void StopProcessing()
    {
        _handler.RemoveCallbacks(_poll);
        _handler.RemoveCallbacks(_heartbeat);
        _pollAt = 0;
        ForgetIdentity();
        if (ReferenceEquals(_connectedService, this))
            _connectedService = null;
        _frames.Cancel();
        _ocrCaptureId = 0;
        _windowInvalidated = false;
        SetForegroundWindow(null);
        _regionSelectionUntil = 0;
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

        _pollAt = 0;
        _lastPoll = SystemClock.UptimeMillis();
        _pollsSinceHeartbeat++;
        var pollDelay = 400L;
        try
        {
            PollCore(ref pollDelay);
        }
        catch (Exception exception)
        {
            SetForegroundWindow(null);
            pollDelay = 1000;
            Log.Warn("KeywordFlipService", $"Accessibility poll failed; retry scheduled: {exception}");
        }
        finally
        {
            if (ReferenceEquals(_connectedService, this))
                SchedulePoll(pollDelay);
        }
    }

    private void PollCore(ref long pollDelay)
    {
        if (_windowInvalidated)
        {
            _windowInvalidated = false;
            SetForegroundWindow(null);
        }
        var running = IsRunning();
        var showOverlay = Preferences.Get(OverlayVisibleKey, true);
        UpdateForegroundNotification(running && showOverlay && AllowedPackages().Count > 0);
        var now = SystemClock.ElapsedRealtime();
        if (_ocrCaptureId != 0 && now - _ocrStartedAt >= OcrTimeoutMs)
        {
            CompleteCapture(_ocrCaptureId);
            _ocrCaptureId = 0;
            RecoverPipeline("OCR 超时", resetOcr: true);
        }
        if (_regionSelectionUntil != 0 && now >= _regionSelectionUntil && _regionSelector is null)
        {
            _frames.Cancel();
            CancelRegionSelection();
            ProcessingLog.Add("区域框选已取消", "请在 15 秒内切换到已选应用");
        }
        var selectingRegion = _regionSelectionUntil != 0;
        var activeCaptureId = _frames.Active;
        if (_frames.ReadingText && now > _frames.TextDeadline)
        {
            _frames.Cancel();
            Log.Warn("KeywordFlipService", $"Frame {activeCaptureId}: accessibility text deadline exceeded");
        }
        else if (_frames.CheckingWindow && !_frames.Fresh(activeCaptureId, now))
        {
            _frames.Cancel();
            _episode?.LoseFrame();
            ProcessingLog.Add("窗口确认超时", "已丢弃旧画面，继续检测");
        }
        else if (activeCaptureId != 0 && activeCaptureId != _ocrCaptureId &&
            now - _frames.StartedAt >= CaptureTimeoutMs &&
            CompleteCapture(activeCaptureId))
        {
            WindowReadback.Disable("screenshot callback timed out");
            RecoverPipeline("截图超时", resetOcr: false);
            if (selectingRegion)
            {
                CancelRegionSelection();
                selectingRegion = false;
            }
        }

        var queryAt = SystemClock.ElapsedRealtime();
        SetForegroundWindow(showOverlay || selectingRegion ? ReadForegroundWindow(polling: !selectingRegion) : null);
        now = SystemClock.ElapsedRealtime();
        var windowMs = now - queryAt;

        if (_gestureInProgress && now - _gestureStartedAt >= GestureTimeoutMs)
        {
            var expiredGestureId = _activeGestureId;
            _activeGestureId = 0;
            _gestureInProgress = false;
            _nextSwipeAllowedAt = now + FailedGestureRetryMs;
            if (_adaptiveGesture)
                FinishAdaptiveGesture(false);
            Log.Warn("KeywordFlipService", $"Gesture {expiredGestureId} timed out");
            ProcessingLog.Add("手势结果超时", "系统未返回手势结果，1 秒后可重试");
        }

        if (_foregroundWindow is not { } target)
            return;

        if (selectingRegion)
        {
            if (_regionSelector is null && !_gestureInProgress && _frames.Active == 0 &&
                now - _lastCaptureAt >= MinimumCaptureIntervalMs)
            {
                _lastCaptureAt = now;
                CaptureRegionSelectorScreen(target);
            }
            return;
        }

        if (_overlay is not null && !_overlay.IsAttachedToWindow)
            RemoveOverlay();
        _windowManager ??= GetSystemService(WindowService)?.JavaCast<IWindowManager>();
        CreateOverlay();
        UpdateOverlay();

        if (running && showOverlay && !_gestureInProgress && _ocrCaptureId == 0 &&
            _frames.Active == 0)
        {
            var intervalMs = CaptureIntervalMs();
            var nextCaptureAt = _lastCaptureAt + intervalMs;
            if (_keywordActive && _nextSwipeAllowedAt > _lastCaptureAt)
                nextCaptureAt = Math.Min(nextCaptureAt,
                    Math.Max(_lastCaptureAt + MinimumCaptureIntervalMs, _nextSwipeAllowedAt));
            if (now >= nextCaptureAt)
            {
                CaptureScreen(target, windowMs);
                if (_lastCaptureAt >= now)
                    pollDelay = Math.Clamp(_lastCaptureAt + intervalMs - SystemClock.ElapsedRealtime(), 1, 500);
            }
            else
            {
                pollDelay = Math.Clamp(nextCaptureAt - now, 1, 500);
            }
        }
    }

    private static long CaptureIntervalMs() =>
        Math.Clamp(Preferences.Get(IntervalKey, RecognitionDefaults.Interval), 1, 6) * 500L;

    private void RecoverPipeline(string reason, bool resetOcr)
    {
        _consecutiveFailures = 0;
        _episode?.LoseFrame();
        _ocrMiss = null;
        _retryWide = true;
        if (resetOcr)
            CloseRecognizer();
        if (OperatingSystem.IsAndroidVersionAtLeast(33))
        {
            try { ClearCache(); }
            catch (Exception e) { Log.Warn("KeywordFlipService", $"Window cache reset: {e.Message}"); }
        }
        Log.Warn("KeywordFlipService", $"Pipeline recovery: {reason}, resetOcr={resetOcr}");
        ProcessingLog.Add(reason, "已重置识别任务，正在重新检测");
    }

    private HashSet<string> AllowedPackages()
    {
        var current = RecognitionApps.Read();
        if (!string.Equals(_savedPackages, current, StringComparison.Ordinal))
        {
            _savedPackages = current;
            _allowedPackages = RecognitionApps.Parse(current);
        }
        return _allowedPackages;
    }

    private ForegroundWindow? ReadForegroundWindow(bool polling = false, ForegroundWindow? verified = null)
    {
        var allowed = AllowedPackages();
        if (allowed.Count == 0 || MainActivity.IsForeground ||
            _powerManager?.IsInteractive != true || _keyguardManager?.IsKeyguardLocked != false)
            return null;

        var windows = Windows;
        if (windows is null)
            return null;
        try
        {
            ForegroundWindow? target = null;
            int targetLayer = 0;
            var ownOverlayActive = windows.Any(window => IsOwnOverlay(window) && window.IsActive);
            foreach (var window in windows)
            {
                if (IsOwnOverlay(window))
                    continue;
                if (window.Type == AccessibilityWindowType.InputMethod ||
                    (window.Type != AccessibilityWindowType.Application && (window.IsFocused || window.IsActive)))
                    return null;

                if (window.Type != AccessibilityWindowType.Application)
                    continue;
                if (target is not null || !window.IsFocused ||
                    (!window.IsActive && !ownOverlayActive))
                    return null;
                if (verified is not null && window.Id != verified.Id) return null;
                var package = verified?.Package ?? (polling && OperatingSystem.IsAndroidVersionAtLeast(34)
                    ? PollPackage(window) : ReadPackage(window));
                if (package is null || package == PackageName || !allowed.Contains(package))
                    return null;
                using var bounds = new Android.Graphics.Rect();
                window.GetBoundsInScreen(bounds);
                if (bounds.Width() <= 0 || bounds.Height() <= 0)
                    return null;
                target = new(package, window.Id, bounds.Left, bounds.Top, bounds.Right, bounds.Bottom);
                targetLayer = window.Layer;
            }

            if (target is null)
                return null;

            // Non-focusable windows can still intercept a swipe; treat windows over the
            // interior as obstructions, while allowing regular status and navigation bars.
            var insetY = target.Height / 10;
            var targetBounds = new PixelBox(target.Left, target.Top, target.Width, target.Height);
            var edgeHandleWidth = (int)Math.Ceiling(12 * (Resources?.DisplayMetrics?.Density ?? 1f));
            using var obstruction = new Android.Graphics.Rect();
            foreach (var window in windows)
            {
                if (window.Layer <= targetLayer || IsOwnOverlay(window))
                    continue;
                window.GetBoundsInScreen(obstruction);
                // ColorOS reports its collapsed sidebar handle as an unknown
                // window type. Keep the exclusion exact to passive, tiny edge
                // windows; expanded or focused panels still block recognition.
                if (!window.IsFocused && !window.IsActive &&
                    WindowObstruction.IsPassiveEdgeHandle(
                        new(obstruction.Left, obstruction.Top, obstruction.Width(), obstruction.Height()),
                        targetBounds, edgeHandleWidth))
                    continue;
                if (obstruction.Left < target.Right && obstruction.Right > target.Left &&
                    obstruction.Top < target.Bottom - insetY && obstruction.Bottom > target.Top + insetY)
                    return null;
            }

            return target;
        }
        finally
        {
            foreach (var window in windows)
                window.Dispose();
        }
    }

    private bool IsOwnOverlay(AccessibilityWindowInfo window) =>
        window.Type == AccessibilityWindowType.AccessibilityOverlay &&
        ((_overlay is not null && window.Title == ControlsWindowTitle) ||
         (_regionSelector is not null && window.Title == SelectorWindowTitle));

    private void SetForegroundWindow(ForegroundWindow? target)
    {
        if (_foregroundWindow == target)
            return;

        _foregroundWindow = target;
        _frames.Cancel();
        if (_adaptiveGesture)
        {
            _activeGestureId = 0;
            _gestureInProgress = false;
        }
        ResetKeywordState();
        if (_regionWindow is not null || _regionSelector is not null)
            CancelRegionSelection();
        if (target is null && _overlay is not null)
            _overlay.Visibility = ViewStates.Gone;
        else if (_overlay is not null)
            _overlay.Visibility = ViewStates.Visible;
    }

    private void ResetKeywordState()
    {
        ResetAdaptive();
        _keywordActive = false;
        _consecutiveKeywordMisses = 0;
        _lastMatch = "";
        _lastSwipeWindowId = null;
        _swipeAttempt = 0;
    }

    private sealed record ForegroundWindow(string Package, int Id, int Left, int Top, int Right, int Bottom)
    {
        internal int Width => Right - Left;
        internal int Height => Bottom - Top;
    }

    private void UpdateForegroundNotification(bool running)
    {
        if (running == _foregroundActive)
            return;

        if (!running)
        {
            _foregroundActive = false;
            _nextForegroundRetryAt = 0;
            try
            {
                StopForeground(StopForegroundFlags.Remove);
            }
            catch (Exception exception)
            {
                Log.Warn("KeywordFlipService", $"Could not remove foreground notification: {exception.Message}");
            }
            return;
        }

        var now = SystemClock.ElapsedRealtime();
        if (now < _nextForegroundRetryAt)
            return;

        try
        {
            var manager = GetSystemService(NotificationService) as NotificationManager;
            using var channel = new NotificationChannel(NotificationChannelId, "关键词翻页", NotificationImportance.Low)
            {
                Description = "关键词识别运行期间显示"
            };
            manager?.CreateNotificationChannel(channel);

            using var openAppIntent = new Intent(this, typeof(MainActivity));
            openAppIntent.SetFlags(ActivityFlags.ClearTop | ActivityFlags.SingleTop);
            using var contentIntent = PendingIntent.GetActivity(
                this,
                0,
                openAppIntent,
                PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable);
            using var builder = new Notification.Builder(this, NotificationChannelId);
            using var notification = builder
                .SetSmallIcon(Android.Resource.Drawable.IcMediaPlay)
                .SetContentTitle("翻页识别已开启")
                .SetContentText("仅在已选应用位于前台时识别，点按返回控制页")
                .SetContentIntent(contentIntent)
                .SetCategory(Notification.CategoryService)
                .SetOngoing(true)
                .SetOnlyAlertOnce(true)
                .SetShowWhen(false)
                .Build();

            if (OperatingSystem.IsAndroidVersionAtLeast(34))
                StartForeground(NotificationId, notification, ForegroundService.TypeSpecialUse);
            else
                StartForeground(NotificationId, notification);

            _foregroundActive = true;
        }
        catch (Exception exception)
        {
            _nextForegroundRetryAt = now + ForegroundRetryDelayMs;
            Log.Warn("KeywordFlipService", $"Foreground notification failed: {exception.Message}");
        }
    }

    private void CaptureScreen(ForegroundWindow target, long windowMs)
    {
        // PollCore just validated the target. Older Android versions capture
        // the whole display, so keep the extra check before requesting pixels.
        if (!OperatingSystem.IsAndroidVersionAtLeast(34) && ReadForegroundWindow() != target)
            return;

        var startedAt = SystemClock.ElapsedRealtime();
        var captureId = _frames.TryStart(startedAt);
        if (captureId == 0) return;
        var profiler = new FrameProfiler { StartedAt = startedAt, WindowMs = windowMs,
            IntervalMs = _lastCaptureAt == 0 ? 0 : startedAt - _lastCaptureAt };
        _lastCaptureAt = startedAt;
        var region = Preferences.Get(RegionKey, RecognitionDefaults.Region);
        try
        {
            var capture = new RecognitionCapture(captureId, target,
                region, GetCustomRegionTop(), GetOverlayBounds(), startedAt, profiler, PlanAdaptive(target, region, startedAt));
            RequestScreenshot(target, new ScreenCaptureCallback(this, capture));
        }
        catch (Exception exception)
        {
            RecordCaptureFailure(captureId, "截图请求失败", exception.GetType().Name, exception.Message);
        }
    }

    private void RequestScreenshot(ForegroundWindow target, AccessibilityService.ITakeScreenshotCallback callback)
    {
        if (OperatingSystem.IsAndroidVersionAtLeast(34))
            TakeScreenshotOfWindow(target.Id, ScreenshotExecutor, callback);
        else
            TakeScreenshot(0, ScreenshotExecutor, callback);
    }

    private void CaptureRegionSelectorScreen(ForegroundWindow target)
    {
        if (ReadForegroundWindow() != target)
            return;

        var captureId = _frames.TryStart(SystemClock.ElapsedRealtime());
        if (captureId == 0) return;
        if (_overlay is not null)
            _overlay.Visibility = ViewStates.Invisible;
        _regionWindow = target;
        try
        {
            RequestScreenshot(target, new RegionSelectorCaptureCallback(this, captureId, target));
        }
        catch (Exception exception)
        {
            Log.Warn("KeywordFlipService", $"Region selector screenshot request failed: {exception}");
            FinishRegionSelectorFailure(captureId, "无法读取屏幕，区域框选已取消");
        }
    }

    private static Bitmap? ReadScreenshot(AccessibilityService.ScreenshotResult result, bool current) =>
        ReadScreenshot(result, current, null, out _);

    private static Bitmap? ReadScreenshot(AccessibilityService.ScreenshotResult result, bool current,
        PixelBox? windowCrop, out bool cropped)
    {
        cropped = false;
        using var buffer = result.HardwareBuffer;
        try
        {
            if (!current || buffer is null || !PixelSlots.Wait(0))
                return null;
            try
            {
                using var space = result.ColorSpace;
                if (windowCrop is { } region && WindowReadback.TryCopy(buffer, space, region) is { } pixels)
                {
                    cropped = true;
                    return pixels;
                }
                using var hardwareBitmap = Bitmap.WrapHardwareBuffer(buffer, space);
                return hardwareBitmap?.Copy(Bitmap.Config.Argb8888!, false);
            }
            finally { PixelSlots.Release(); }
        }
        finally
        {
            buffer?.Close();
        }
    }

    private void OnRegionSelectorScreenshot(AccessibilityService.ScreenshotResult result, long captureId, ForegroundWindow target)
    {
        Bitmap? screenshot = null;
        try
        {
            screenshot = ReadScreenshot(result, IsCurrentCapture(captureId));
            if (screenshot is null)
            {
                FinishRegionSelectorFailure(captureId, "屏幕截图为空，区域框选已取消");
                return;
            }
            var (offsetX, offsetY, width, height) = GetScreenshotBounds(screenshot, target);
            if (offsetX != 0 || offsetY != 0 || width != screenshot.Width || height != screenshot.Height)
            {
                var windowBitmap = CopyCrop(screenshot, offsetX, offsetY, width, height, null);
                ReleaseBitmap(screenshot);
                screenshot = windowBitmap;
            }

            var capturedBitmap = screenshot;
            if (_handler.Post(() => OpenRegionSelector(captureId, target, capturedBitmap)))
                screenshot = null;
        }
        catch (Exception exception)
        {
            Log.Warn("KeywordFlipService", $"Region selector screenshot failed: {exception}");
            FinishRegionSelectorFailure(captureId, "屏幕截图失败，区域框选已取消");
        }
        finally
        {
            ReleaseBitmap(screenshot);
        }
    }

    private void OpenRegionSelector(long captureId, ForegroundWindow target, Bitmap bitmap)
    {
        try
        {
            if (!CompleteCapture(captureId) || _regionWindow != target ||
                _regionSelectionUntil <= SystemClock.ElapsedRealtime() || ReadForegroundWindow() != target)
            {
                ReleaseBitmap(bitmap);
                return;
            }
        }
        catch (Exception exception)
        {
            ReleaseBitmap(bitmap);
            Log.Warn("KeywordFlipService", $"Region selector validation failed: {exception}");
            return;
        }
        ShowRegionSelector(bitmap);
    }

    private void ShowRegionSelector(Bitmap screenshot)
    {
        _windowManager ??= GetSystemService(WindowService)?.JavaCast<IWindowManager>();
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
        layout.Title = SelectorWindowTitle;

        try
        {
            _windowManager.AddView(selector, layout);
            _regionSelector = selector;
            ProcessingLog.Add("区域框选已打开");
        }
        catch (Exception exception)
        {
            Log.Warn("KeywordFlipService", $"Region selector overlay failed: {exception}");
            DetachRegionSelector(selector);
            _regionSelectionUntil = 0;
            _regionWindow = null;
            ProcessingLog.Add("无法显示区域框选界面");
            if (_overlay is not null)
                _overlay.Visibility = ViewStates.Visible;
            else
                CreateOverlay();
        }
    }

    private void OnRegionSelectorSaved(float topRatio)
    {
        if (_regionWindow is not { } target || ReadForegroundWindow() != target)
        {
            CancelRegionSelection();
            return;
        }
        var topPermille = Math.Clamp((int)Math.Round(topRatio * 1000), 10, 990);
        Preferences.Set(CustomRegionTopKey, topPermille);
        Preferences.Set(RegionKey, "Custom");
        _regionSelectionUntil = 0;
        _regionWindow = null;
        ProcessingLog.Add("已保存自定义识别区域", $"底部 {(1000 - topPermille) / 10d:0.#}% 屏高");
        RemoveRegionSelector(restoreOverlay: true);
        UpdateOverlay();
    }

    private void OnRegionSelectorCancelled()
    {
        CancelRegionSelection();
        ProcessingLog.Add("已取消区域框选");
    }

    private void CancelRegionSelection()
    {
        _regionSelectionUntil = 0;
        _regionWindow = null;
        RemoveRegionSelector(restoreOverlay: _foregroundWindow is not null);
    }

    private void FinishRegionSelectorFailure(long captureId, string message, string detail = "")
    {
        _handler.Post(() =>
        {
            if (!CompleteCapture(captureId) || !ReferenceEquals(_connectedService, this))
                return;

            CancelRegionSelection();
            ProcessingLog.Add(message, detail);
        });
    }

    private void RemoveRegionSelector(bool restoreOverlay)
    {
        var selector = _regionSelector;
        _regionSelector = null;
        if (selector is not null)
        {
            DetachRegionSelector(selector);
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

    private void DetachRegionSelector(RegionSelectorView selector)
    {
        // RemoveView can defer detachment, so stop drawing and handling touches first.
        selector.ClosePreview();
        try
        {
            _windowManager?.RemoveView(selector);
        }
        catch (Java.Lang.IllegalArgumentException)
        {
            // The system already removed it, or AddView failed before attaching it.
        }
        catch (Exception exception)
        {
            Log.Warn("KeywordFlipService", $"Region selector removal failed: {exception}");
        }
    }

    private void OnScreenshot(AccessibilityService.ScreenshotResult result, RecognitionCapture capture)
    {
        if (capture.Adaptive is { } plan)
        {
            OnAdaptiveScreenshot(result, capture, plan);
            return;
        }
        Bitmap? crop = null;
        try
        {
            var source = ReadScreenshot(result, IsCurrentCapture(capture.Id));
            if (source is null)
            {
                RecordCaptureFailure(capture.Id, "截图失败", "系统未返回图像", null);
                return;
            }
            capture.Profiler.PixelCopyDoneAt = SystemClock.ElapsedRealtime();
            try
            {
                var (offsetX, offsetY, width, windowHeight) = GetScreenshotBounds(source, capture.Target);
                var (top, height) = RecognitionRegion.GetCrop(windowHeight, capture.Region, capture.CustomTop);
                var mask = OperatingSystem.IsAndroidVersionAtLeast(34) ? null : capture.OverlayBounds;
                crop = CopyCrop(source, offsetX, offsetY + top, width, height, mask);
                capture.Profiler.CropDoneAt = SystemClock.ElapsedRealtime();
                if (crop.Height < MinimumOcrHeightPx)
                {
                    var scale = Math.Min(4f, MinimumOcrHeightPx / (float)crop.Height);
                    var scaled = Bitmap.CreateScaledBitmap(
                        crop,
                        Math.Max(1, (int)Math.Round(crop.Width * scale)),
                        Math.Max(1, (int)Math.Round(crop.Height * scale)),
                        true);
                    if (scaled is not null)
                    {
                        ReleaseBitmap(crop);
                        crop = scaled;
                        capture.Profiler.Scaled = true;
                    }
                }
                capture.Profiler.ScaleDoneAt = SystemClock.ElapsedRealtime();
                var image = crop;
                if (_handler.Post(() => StartOcr(capture, image)))
                    crop = null;
            }
            finally
            {
                ReleaseBitmap(source);
            }
        }
        catch (Exception exception)
        {
            RecordCaptureFailure(capture.Id, "截图裁剪或 OCR 初始化失败", exception.GetType().Name, exception.Message);
        }
        finally
        {
            ReleaseBitmap(crop);
        }
    }

    private static (int X, int Y, int Width, int Height) GetScreenshotBounds(Bitmap source, ForegroundWindow target)
    {
        if (OperatingSystem.IsAndroidVersionAtLeast(34))
        {
            if (source.Width != target.Width || source.Height != target.Height)
                throw new InvalidOperationException("Window size changed during capture.");
            return (0, 0, source.Width, source.Height);
        }

        if (target.Left < 0 || target.Top < 0 || target.Right > source.Width || target.Bottom > source.Height)
            throw new InvalidOperationException("Target window is outside the captured display.");
        return (target.Left, target.Top, target.Width, target.Height);
    }

    private static Bitmap CopyCrop(Bitmap source, int x, int y, int width, int height,
        (int Left, int Top, int Right, int Bottom)? mask)
    {
        var crop = Bitmap.CreateBitmap(width, height, Bitmap.Config.Argb8888!);
        try
        {
            using var canvas = new Canvas(crop);
            using var sourceRect = new Android.Graphics.Rect(x, y, x + width, y + height);
            using var cropRect = new Android.Graphics.Rect(0, 0, width, height);
            canvas.DrawBitmap(source, sourceRect, cropRect, null);
            if (mask is { } bounds)
            {
                using var paint = new AndroidPaint { Color = AndroidColor.Black };
                canvas.DrawRect(bounds.Left - x, bounds.Top - y, bounds.Right - x, bounds.Bottom - y, paint);
            }
            return crop;
        }
        catch
        {
            ReleaseBitmap(crop);
            throw;
        }
    }

    private void StartOcr(RecognitionCapture capture, Bitmap bitmap)
    {
        var submitted = false;
        capture.Profiler.MainThreadAt = SystemClock.ElapsedRealtime();
        try
        {
            if (!IsCurrentCapture(capture.Id) || !IsRecognitionWindowCurrent(capture) || _ocrCaptureId != 0)
                return;

            if (_recognizer is null)
            {
                using var builder = new ChineseTextRecognizerOptions.Builder();
                using var options = builder.Build();
                _recognizer = TextRecognition.GetClient(options)
                    ?? throw new InvalidOperationException("OCR is unavailable.");
            }

            using var image = InputImage.FromBitmap(bitmap, 0);
            using var pending = _recognizer.Process(image);
            pending.AddOnCompleteListener(new OcrListener(this, capture, bitmap));
            _ocrCaptureId = capture.Id;
            _ocrStartedAt = SystemClock.ElapsedRealtime();
            capture.Profiler.OcrSubmittedAt = SystemClock.ElapsedRealtime();
            capture.Profiler.OcrWidth = bitmap.Width;
            capture.Profiler.OcrHeight = bitmap.Height;
            submitted = true;
        }
        catch (Exception exception)
        {
            RecordCaptureFailure(capture.Id, "OCR 初始化失败", exception.GetType().Name, exception.Message);
            CloseRecognizer();
        }
        finally
        {
            if (!submitted)
            {
                ReleaseBitmap(bitmap);
                CompleteCapture(capture.Id);
            }
        }
    }

    private void OnOcrCompleted(Android.Gms.Tasks.Task task, Bitmap bitmap, RecognitionCapture capture)
    {
        var profiler = capture.Profiler;
        profiler.OcrCompletedAt = SystemClock.ElapsedRealtime();
        var profiled = false;
        try
        {
            if (!IsCurrentCapture(capture.Id) || !IsRecognitionWindowCurrent(capture))
            {
                return;
            }

            if (!task.IsSuccessful)
            {
                RecordCaptureFailure(capture.Id, "OCR 识别失败", "图像识别未完成", task.Exception?.Message);
                return;
            }
            using var recognized = task.Result as Text;
            if (recognized is null)
                throw new InvalidOperationException("OCR returned no text result.");
            _consecutiveFailures = 0;

            var text = NormalizeForMatch(recognized.GetText() ?? string.Empty);
            var keywords = GetNormalizedKeywords();
            var match = FindKeyword(text, keywords);
            profiler.MatchDoneAt = SystemClock.ElapsedRealtime();
            var elapsedMs = profiler.MatchDoneAt - capture.StartedAt;
            Log.Debug("KeywordFlipService",
                $"Frame {capture.Id}: window={capture.Target.Id}, region={capture.Region}, {bitmap.Width}x{bitmap.Height}, source=original OCR, chars={text.Length}, text=\"{TruncateForLog(text, 60)}\", match={match is not null}, elapsed={elapsedMs}ms");

            if (match is null)
            {
                if (IsDebugProfilingEnabled())
                    Log.Info("KeywordFlipService", $"Frame {capture.Id}: OCR text={text}, keywords=[{string.Join("|", keywords)}]");

                if (!BeginTextFallback(capture, keywords, TruncateForLog(text, 28)))
                {
                    profiled = true;
                    OnKeywordMiss(text);
                }
                return;
            }
            profiled = true;
            ApplyManualMatch(capture, match, SwipeMethod.ManualOcr);
        }
        catch (Exception exception)
        {
            RecordCaptureFailure(capture.Id, "OCR 识别失败", exception.GetType().Name, exception.Message);
        }
        finally
        {
            profiler.FinishedAt = SystemClock.ElapsedRealtime();
            if (profiled)
                EmitFrameProfile(capture);
            if (_ocrCaptureId == capture.Id)
                _ocrCaptureId = 0;
            ReleaseBitmap(bitmap);
            FinishRecognitionFrame(capture);
        }
    }

    private void ApplyManualMatch(RecognitionCapture capture, string match, SwipeMethod method)
    {
        if (!_keywordActive || _lastMatch != match || _lastSwipeWindowId != capture.Target.Id)
            _swipeAttempt = 0;
        _keywordActive = true;
        _consecutiveKeywordMisses = 0;
        _lastMatch = match;
        TrySwipeForPersistentKeyword(SystemClock.ElapsedRealtime(), capture, $"「{match}」", method);
    }

    private bool IsRecognitionCurrent(RecognitionCapture capture)
    {
        if (!IsCaptureContextCurrent(capture))
            return false;

        var currentTarget = ReadForegroundWindow(verified: capture.Target);
        if (currentTarget == capture.Target)
            return true;

        SetForegroundWindow(currentTarget);
        return false;
    }

    private bool IsCaptureContextCurrent(RecognitionCapture capture)
    {
        if (!ReferenceEquals(_connectedService, this) || !IsRunning() || !Preferences.Get(OverlayVisibleKey, true) ||
            _regionSelectionUntil != 0 ||
            Preferences.Get(RegionKey, RecognitionDefaults.Region) != capture.Region ||
            (capture.Region == "Custom" && GetCustomRegionTop() != capture.CustomTop))
            return false;

        return _foregroundWindow == capture.Target && !_windowInvalidated && !MainActivity.IsForeground &&
               AllowedPackages().Contains(capture.Target.Package);
    }

    private bool IsRecognitionWindowCurrent(RecognitionCapture capture)
    {
        if (!IsCaptureContextCurrent(capture))
            return false;

        if (OperatingSystem.IsAndroidVersionAtLeast(34))
            return true; // pixels came from this window ID, not the entire display
        using var root = RootInActiveWindow;
        return root is not null &&
               root.WindowId == capture.Target.Id &&
               root.PackageName == capture.Target.Package;
    }

    private static readonly SemaphoreSlim TextSlots = new(2, 2);

    private bool BeginTextFallback(RecognitionCapture capture, string[] keywords, string preview)
    {
        var margin = (int)Math.Ceiling(16 * (Resources?.DisplayMetrics?.Density ?? 1f));
        if (!TextSlots.Wait(0)) return false;
        var now = SystemClock.ElapsedRealtime();
        if (!_frames.BeginText(capture.Id, now))
        {
            TextSlots.Release();
            return false;
        }
        var deadline = _frames.TextDeadline;
        SchedulePoll(deadline - now + 1);
        _ = System.Threading.Tasks.Task.Run(() =>
        {
            string? match = null;
            try
            {
                if (_frames.IsCurrent(capture.Id) && SystemClock.ElapsedRealtime() <= deadline)
                    match = FindVisibleWindowKeyword(capture, keywords, margin, deadline);
            }
            catch (Exception e)
            {
                Log.Warn("KeywordFlipService", $"Accessibility text read failed: {e.Message}");
            }
            finally { TextSlots.Release(); }
            _handler.Post(() =>
            {
                if (!_frames.IsCurrent(capture.Id) || !_frames.ReadingText) return;
                var p = capture.Profiler;
                p.FallbackDoneAt = SystemClock.ElapsedRealtime();
                try
                {
                    if (!_frames.EndText(capture.Id, p.FallbackDoneAt))
                    {
                        Log.Warn("KeywordFlipService", $"Frame {capture.Id}: accessibility text deadline exceeded");
                        return;
                    }
                    if (!IsCaptureContextCurrent(capture) || !GetNormalizedKeywords().SequenceEqual(keywords))
                        return;
                    if (match is null) OnKeywordMiss(preview);
                    else ApplyManualMatch(capture, match, SwipeMethod.Accessibility);
                }
                catch (Exception e)
                {
                    RecordCaptureFailure(capture.Id, "无障碍文字检查失败", e.GetType().Name, e.Message);
                }
                finally
                {
                    FinishRecognitionFrame(capture);
                    p.FinishedAt = SystemClock.ElapsedRealtime();
                    EmitFrameProfile(capture);
                }
            });
        });
        return true;
    }

    private string? FindVisibleWindowKeyword(RecognitionCapture capture, string[] keywords, int cropMargin, long deadline)
    {
        using var root = RootInActiveWindow;
        var target = capture.Target;
        if (root is null || root.WindowId != target.Id || root.PackageName != target.Package)
            return null;

        var (top, height) = RecognitionRegion.GetCrop(target.Height, capture.Region, capture.CustomTop);
        top += target.Top;
        using var bounds = new Android.Graphics.Rect();
        var nodesRemaining = 120;
        return FindInNode(root);

        string? FindInNode(AccessibilityNodeInfo node)
        {
            nodesRemaining--;
            if (!node.VisibleToUser)
                return null;

            node.GetBoundsInScreen(bounds);
            // Text labels can extend slightly beyond a crop edge; tolerate a small inset
            // while excluding large containers that include text from unrelated regions.
            if (bounds.Top >= top - cropMargin && bounds.Bottom <= top + height + cropMargin &&
                bounds.Width() > 0 && bounds.Height() > 0 &&
                bounds.Left >= target.Left - cropMargin && bounds.Right <= target.Right + cropMargin &&
                bounds.Height() <= height + cropMargin * 2 && bounds.Width() <= target.Width + cropMargin * 2 &&
                node.PackageName == target.Package)
            {
                var match = FindKeyword(NormalizeForMatch(node.Text ?? string.Empty), keywords)
                    ?? FindKeyword(NormalizeForMatch(node.ContentDescription ?? string.Empty), keywords);
                if (match is not null)
                    return match;
            }

            var children = node.ChildCount;
            for (var i = 0; i < children && nodesRemaining > 0; i++)
            {
                if (!_frames.IsCurrent(capture.Id) || SystemClock.ElapsedRealtime() > deadline) break;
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
        if (Looper.MyLooper() == Looper.MainLooper)
            Record();
        else
            _handler.Post(Record);

        void Record()
        {
            if (!CompleteCapture(captureId) || _foregroundWindow is null || MainActivity.IsForeground)
                return;
            _episode?.LoseFrame();
            Log.Warn("KeywordFlipService", $"Frame {captureId}: {title}: {message ?? "unknown error"}");
            ProcessingLog.Add(title, $"{reason}，下一轮继续识别");
            if (++_consecutiveFailures >= 3)
                RecoverPipeline("连续三次识别失败", resetOcr: true);
            RefreshAfterSettingsChange();
        }
    }

    private void OnKeywordMiss(string ocrText)
    {
        _consecutiveKeywordMisses++;
        ProcessingLog.Add("未识别到翻页关键词",
            IsDebugProfilingEnabled()
                ? $"OCR 文本：{TruncateForLog(ocrText, 28)}"
                : "截图 OCR 和页面无障碍节点文本均未匹配关键词");
        if (_consecutiveKeywordMisses < 2)
            return;

        if (_keywordActive)
        {
            _keywordActive = false;
            Log.Info("KeywordFlipService", "Keyword absent in two consecutive OCR frames; treating target as cleared");
        }

        _lastMatch = "";
    }

    private void TrySwipeForPersistentKeyword(long now, RecognitionCapture capture, string matchDetail,
        SwipeMethod? manualMethod = null)
    {
        if (!IsCurrentCapture(capture.Id))
            return;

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

        if (!_frames.BeginCheck(capture.Id, now)) return;
        BeginSwipeCheck(capture, matchDetail, manualMethod, now);
    }

    private void DispatchCheckedSwipe(RecognitionCapture capture, string matchDetail, SwipeMethod? manualMethod)
    {
        var now = SystemClock.ElapsedRealtime();
        if (!_frames.Fresh(capture.Id, now) || _gestureInProgress || now < _nextSwipeAllowedAt ||
            !IsRecognitionCurrent(capture) ||
            (manualMethod is not null && !GetNormalizedKeywords().Contains(_lastMatch)) ||
            (capture.Adaptive is { } plan && (_adaptiveKey != plan.Key ||
                !GetNormalizedKeywords().SequenceEqual(plan.Keywords))))
            return;
        var target = capture.Target;
        float X(float ratio) => target.Left + target.Width * ratio;
        float Y(float ratio) => target.Top + target.Height * ratio;
        var direction = capture.Adaptive is null ? Preferences.Get(DirectionKey, "Up") : "Up";
        var (crossAxis, nearEdge, farEdge, duration) = direction == "Up"
            ? capture.Adaptive is not null
                ? _swipeAttempt switch
                {
                    1 => (0.79f, 0.73f, 0.32f, 270),
                    2 => (0.33f, 0.76f, 0.26f, 340),
                    _ => (0.50f, 0.74f, 0.36f, 240)
                }
                : (_swipeAttempt % 2 == 0 ? 0.18f : 0.82f, 0.60f, 0.40f, 220)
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
                path.MoveTo(X(crossAxis), Y(farEdge));
                path.LineTo(X(crossAxis), Y(nearEdge));
                break;
            case "Left":
                path.MoveTo(X(nearEdge), Y(crossAxis));
                path.LineTo(X(1 - nearEdge), Y(crossAxis));
                break;
            case "Right":
                path.MoveTo(X(1 - nearEdge), Y(crossAxis));
                path.LineTo(X(nearEdge), Y(crossAxis));
                break;
            default:
                path.MoveTo(X(crossAxis), Y(nearEdge));
                path.LineTo(X(crossAxis), Y(farEdge));
                break;
        }

        var gestureId = ++_gestureSequence;
        _activeGestureId = gestureId;
        _gestureInProgress = true;
        _gestureStartedAt = now;
        _lastSwipeWindowId = target.Id;
        var attempt = ++_swipeAttempt;
        ProcessingLog.Add("命中翻页关键词", matchDetail);
        try
        {
            using var builder = new GestureDescription.Builder();
            using var stroke = new GestureDescription.StrokeDescription(path, 0, duration);
            builder.AddStroke(stroke);
            using var gesture = builder.Build() ?? throw new InvalidOperationException("Gesture creation failed.");
            if (!_frames.Fresh(capture.Id, SystemClock.ElapsedRealtime()))
            {
                _gestureInProgress = false;
                _activeGestureId = 0;
                return;
            }
            _adaptiveGesture = capture.Adaptive is not null;
            if (_adaptiveGesture)
            {
                _adaptiveGestureUptime = SystemClock.UptimeMillis();
                _evidence.ClearScroll();
                Episode.BeginSwipe();
            }
            var accepted = DispatchGesture(gesture, new SwipeResultCallback(this, gestureId, manualMethod), _handler);
            if (accepted)
            {
                Log.Info("KeywordFlipService", $"Gesture {gestureId} accepted, frame={capture.Id}, captureToGesture={SystemClock.ElapsedRealtime() - capture.StartedAt}ms, check={capture.Profiler.GestureCheckMs}ms, direction={direction}, attempt={attempt}, cross={crossAxis:0.000}, near={nearEdge:0.000}, far={farEdge:0.000}, duration={duration}ms");
            }
            else
            {
                _gestureInProgress = false;
                _activeGestureId = 0;
                _nextSwipeAllowedAt = now + FailedGestureRetryMs;
                if (_adaptiveGesture)
                    FinishAdaptiveGesture(false);
                Log.Warn("KeywordFlipService", $"Gesture {gestureId} was rejected");
                ProcessingLog.Add("系统未接受滑动", "1 秒后可重试");
            }
        }
        catch (Exception exception)
        {
            _gestureInProgress = false;
            _activeGestureId = 0;
            _nextSwipeAllowedAt = now + FailedGestureRetryMs;
            if (_adaptiveGesture)
                FinishAdaptiveGesture(false);
            Log.Warn("KeywordFlipService", $"Gesture {gestureId} dispatch threw: {exception}");
            ProcessingLog.Add("滑动派发异常", $"{exception.GetType().Name}，1 秒后可重试");
        }
    }

    private void OnGestureResult(long gestureId, bool completed, SwipeMethod? manualMethod)
    {
        if (_activeGestureId != gestureId)
            return;

        _activeGestureId = 0;
        _gestureInProgress = false;
        if (_adaptiveGesture)
        {
            FinishAdaptiveGesture(completed);
            UpdateOverlay();
            return;
        }
        if (completed)
        {
            var cooldownMs = Math.Clamp(Preferences.Get(SwipeCooldownKey, 4), 1, 20) * 500L;
            _nextSwipeAllowedAt = SystemClock.ElapsedRealtime() + cooldownMs;
            if (manualMethod is { } method)
                SwipeHistory.Record(method);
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

    private bool IsCurrentCapture(long captureId) => _frames.IsCurrent(captureId);

    private bool CompleteCapture(long captureId) => _frames.Complete(captureId);

    private static string NormalizeForMatch(string value) =>
        string.Concat(value.Normalize(NormalizationForm.FormKC).Where(character =>
            !char.IsWhiteSpace(character) && char.GetUnicodeCategory(character) != UnicodeCategory.Format));

    private static string TruncateForLog(string value, int maxLength) =>
        value.Length <= maxLength ? value : value[..maxLength] + "…";

    private static bool IsDebugProfilingEnabled() => Preferences.Get(DebugProfileKey, true);

    private void EmitFrameProfile(RecognitionCapture capture)
    {
        if (!IsDebugProfilingEnabled())
            return;

        var p = capture.Profiler;
        static long Ms(long from, long to) => Math.Max(0, to - from);
        var wait = Ms(p.StartedAt, p.ScreenshotReceivedAt);
        var copy = Ms(p.ScreenshotReceivedAt, p.PixelCopyDoneAt);
        var crop = Ms(p.PixelCopyDoneAt, p.CropDoneAt);
        var scale = Ms(p.CropDoneAt, p.ScaleDoneAt);
        var prepare = Ms(p.ScaleDoneAt, p.OcrSubmittedAt);
        var queue = Ms(p.ScaleDoneAt, p.MainThreadAt);
        var ocr = Ms(p.OcrSubmittedAt, p.OcrCompletedAt);
        var match = Ms(p.OcrCompletedAt, p.MatchDoneAt);
        var fallback = Ms(p.MatchDoneAt, p.FallbackDoneAt);
        var total = Ms(p.StartedAt, p.FinishedAt);
        var totalForPct = Math.Max(1, total);

        static string Pct(long value, long total) => $"{value * 100d / total:0.#}%";
        var line = string.Join(", ",
            $"wait={wait}ms({Pct(wait, totalForPct)})",
            $"copy={copy}ms({Pct(copy, totalForPct)})",
            $"crop={crop}ms({Pct(crop, totalForPct)})",
            $"scale={scale}ms({Pct(scale, totalForPct)})",
            $"prepare={prepare}ms({Pct(prepare, totalForPct)})",
            $"ocr={ocr}ms({Pct(ocr, totalForPct)})",
            $"match={match}ms({Pct(match, totalForPct)})",
            $"fallback={fallback}ms({Pct(fallback, totalForPct)})",
            $"total={total}ms, queue={queue}ms, window={p.WindowMs}ms, interval={p.IntervalMs}ms, reuse={p.TemplateReused}, cropped={p.CroppedReadback}");
        Log.Info("KeywordFlipService",
            $"Frame {capture.Id} profile: region={capture.Region}, ocr={p.OcrWidth}x{p.OcrHeight}{(p.Scaled ? " scaled" : "")}: {line}");
    }

    private static string? FindKeyword(string normalizedText, string[] keywords)
    {
        foreach (var keyword in keywords)
        {
            if (keyword.Length > 0 &&
                normalizedText.Contains(keyword, StringComparison.OrdinalIgnoreCase))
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

    private sealed class SwipeResultCallback(KeywordFlipService owner, long gestureId, SwipeMethod? manualMethod)
        : AccessibilityService.GestureResultCallback
    {
        public override void OnCompleted(GestureDescription? gestureDescription) =>
            owner.OnGestureResult(gestureId, completed: true, manualMethod);

        public override void OnCancelled(GestureDescription? gestureDescription) =>
            owner.OnGestureResult(gestureId, completed: false, manualMethod);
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
        _overlayParams.Title = ControlsWindowTitle;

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
            var count = SwipeHistory.SessionCount.ToString();
            if (_overlayLabel.Text != count)
                _overlayLabel.Text = count;
            return;
        }
        var running = IsRunning();
        var label = running
            ? $"识别中 · {_lastMatch}  ·  {SwipeHistory.Read().Total}次".TrimEnd(' ')
            : "识别已暂停  ·  点按切换";
        if (_overlayLabel.Text == label)
            return;
        _overlayLabel.SetTextColor(Android.Graphics.Color.White);
        _overlayLabel.Text = label;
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
            ? SwipeHistory.SessionCount.ToString()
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
        _frames.Cancel();
        ProcessingLog.Add(running ? "已开启识别" : "已暂停识别");
        _nextSwipeAllowedAt = 0;
        ResetKeywordState();
        UpdateOverlay();
        RefreshAfterSettingsChange();
    }

    private void RequestRegionSelection()
    {
        if (AllowedPackages().Count == 0)
            return;

        _frames.Cancel();
        _regionSelectionUntil = SystemClock.ElapsedRealtime() + RegionSelectionTimeoutMs;
        ProcessingLog.Add("正在准备区域框选");
        RefreshAfterSettingsChange();
    }

    private static bool IsRunning() => Preferences.Get(RunningKey, false);
    private static void SetRunning(bool running) => Preferences.Set(RunningKey, running);

    private static string[] GetKeywords() =>
        RecognitionDefaults.MigrateKeywords(Preferences.Get(KeywordsKey, RecognitionDefaults.Keyword))
            .Split(new[] { ',', '，', ';', '；', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(value => value.Trim())
            .Where(value => value.Length > 0)
            .ToArray();

    private static string[] GetNormalizedKeywords() =>
        GetKeywords()
            .Select(NormalizeForMatch)
            .Where(keyword => keyword.Length > 0)
            .ToArray();

    private sealed class RegionSelectorCaptureCallback(KeywordFlipService owner, long captureId, ForegroundWindow target)
        : Java.Lang.Object, AccessibilityService.ITakeScreenshotCallback
    {
        public void OnSuccess(AccessibilityService.ScreenshotResult? screenshot)
        {
            if (screenshot is null)
            {
                owner.FinishRegionSelectorFailure(captureId, "系统未返回截图，区域框选已取消");
                return;
            }

            owner.OnRegionSelectorScreenshot(screenshot, captureId, target);
        }

        public void OnFailure(int errorCode)
        {
            owner.FinishRegionSelectorFailure(captureId, "框选截图失败", DescribeScreenshotError(errorCode));
        }
    }

    private sealed class FrameProfiler
    {
        public long MainThreadAt;
        public long IntervalMs;
        public long WindowMs;
        public long GestureCheckMs;
        public bool TemplateReused;
        public bool CroppedReadback;
        public long StartedAt;
        public long ScreenshotReceivedAt;
        public long PixelCopyDoneAt;
        public long CropDoneAt;
        public long ScaleDoneAt;
        public long OcrSubmittedAt;
        public long OcrCompletedAt;
        public long MatchDoneAt;
        public long FallbackDoneAt;
        public long FinishedAt;
        public int OcrWidth;
        public int OcrHeight;
        public bool Scaled;
    }

    private sealed record RecognitionCapture(long Id, ForegroundWindow Target, string Region, int CustomTop,
        (int Left, int Top, int Right, int Bottom)? OverlayBounds, long StartedAt, FrameProfiler Profiler,
        AdaptivePlan? Adaptive);

    private sealed class ServiceCallback(System.Action callback) : Java.Lang.Object, Java.Lang.IRunnable
    {
        public void Run() => callback();
    }

    private sealed class ScreenCaptureCallback(KeywordFlipService owner, RecognitionCapture capture)
        : Java.Lang.Object, AccessibilityService.ITakeScreenshotCallback
    {
        public void OnSuccess(AccessibilityService.ScreenshotResult? screenshot)
        {
            capture.Profiler.ScreenshotReceivedAt = SystemClock.ElapsedRealtime();
            if (screenshot is null)
            {
                owner.RecordCaptureFailure(capture.Id, "截图失败", "系统未返回截图", null);
                return;
            }
            owner.OnScreenshot(screenshot, capture);
        }

        public void OnFailure(int errorCode)
        {
            owner.RecordCaptureFailure(capture.Id, "截图失败", DescribeScreenshotError(errorCode), $"Android error {errorCode}");
        }
    }

    private sealed class OcrListener(KeywordFlipService owner, RecognitionCapture capture, Bitmap bitmap)
        : Java.Lang.Object, IOnCompleteListener
    {
        public void OnComplete(Android.Gms.Tasks.Task task)
        {
            try
            {
                owner.OnOcrCompleted(task, bitmap, capture);
            }
            finally
            {
                Dispose();
            }
        }
    }

    private sealed class RegionSelectorView : AndroidView
    {
        private Bitmap? _screenshot;
        private readonly System.Action<float> _onSave;
        private readonly System.Action _onCancel;
        private readonly AndroidPaint _paint = new(PaintFlags.AntiAlias);
        private float _topRatio;
        private bool _dragging;
        private int _pressedButton;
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

        public void ClosePreview()
        {
            ReleasePreview();
            Visibility = ViewStates.Gone;
        }

        protected override void OnDetachedFromWindow()
        {
            ReleasePreview();
            base.OnDetachedFromWindow();
        }

        private void ReleasePreview()
        {
            var screenshot = _screenshot;
            _screenshot = null;
            // Do not recycle pixels previously passed to a hardware Canvas: its
            // display list may still hold the Java bitmap after the view closes.
            screenshot?.Dispose();
        }

        protected override void OnDraw(Canvas canvas)
        {
            base.OnDraw(canvas);
            var width = Width;
            var height = Height;
            if (_screenshot is not { } screenshot || width <= 0 || height <= 0)
                return;

            var density = Resources?.DisplayMetrics?.Density ?? 1f;
            var boundaryY = height * _topRatio;
            using var screenRect = new Android.Graphics.Rect(0, 0, width, height);
            _paint.Reset();
            _paint.AntiAlias = true;
            _paint.FilterBitmap = true;
            canvas.DrawBitmap(screenshot, null, screenRect, _paint);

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
            if (_screenshot is null)
                return false;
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
