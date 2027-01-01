using Android.OS;
using Android.Util;
using Android.Views.Accessibility;

namespace AutoFlip;

public sealed partial class KeywordFlipService
{
    private static readonly SemaphoreSlim PollSlots = new(2, 2);
    private static readonly SemaphoreSlim CheckSlots = new(2, 2);

    // Read a fresh root for this exact window without blocking callbacks on
    // the service looper. Focus, bounds and occlusion are re-read on return.
    private void BeginSwipeCheck(RecognitionCapture capture, string detail, SwipeMethod? method, long started)
    {
        var target = capture.Target;
        var snapshot = CopyWindow(target.Id);
        if (snapshot is null || !CheckSlots.Wait(0))
        {
            snapshot?.Dispose();
            _frames.Complete(capture.Id);
            _episode?.LoseFrame();
            return;
        }
        _ = System.Threading.Tasks.Task.Run(() =>
        {
            bool verified = false;
            try
            {
                using (snapshot)
                    verified = _frames.IsCurrent(capture.Id) && ReadPackage(snapshot) == target.Package;
            }
            catch (Exception e)
            {
                Log.Warn("KeywordFlipService", $"Gesture identity check: {e.Message}");
            }
            finally { CheckSlots.Release(); }
            _handler.Post(() =>
            {
                if (!_frames.IsCurrent(capture.Id) || !_frames.CheckingWindow) return;
                try
                {
                    var now = SystemClock.ElapsedRealtime();
                    capture.Profiler.GestureCheckMs = now - started;
                    if (verified && _frames.Fresh(capture.Id, now))
                        DispatchCheckedSwipe(capture, detail, method);
                    else
                    {
                        _episode?.LoseFrame();
                        Log.Warn("KeywordFlipService", $"Dropped frame {capture.Id}: verified={verified}, age={now - capture.StartedAt}ms");
                    }
                }
                catch (Exception e)
                {
                    Log.Warn("KeywordFlipService", $"Gesture validation failed: {e.Message}");
                    _episode?.LoseFrame();
                }
                finally
                {
                    _frames.Complete(capture.Id);
                    if (!_gestureInProgress && ReferenceEquals(_connectedService, this))
                        SchedulePoll(0);
                }
            });
        });
    }

    private AccessibilityWindowInfo? CopyWindow(int id)
    {
        var windows = Windows;
        if (windows is null) return null;
        try
        {
            foreach (var window in windows)
                if (window.Id == id) return AccessibilityWindowInfo.Obtain(window);
            return null;
        }
        finally
        {
            foreach (var window in windows) window.Dispose();
        }
    }

    // A root lookup can wait for the other app's UI thread. Only cache the
    // package for a particular system window ID, never focus, bounds or layers.
    private int _identityWindow = -1;
    private long _identityEpoch;
    private long _identityReadAt;
    private long _identityStartedAt;
    private string? _identityPackage;

    private void ForgetIdentity()
    {
        _identityEpoch++;
        _identityWindow = -1;
        _identityStartedAt = _identityReadAt = 0;
        _identityPackage = null;
    }

    private string? PollPackage(AccessibilityWindowInfo window)
    {
        var id = window.Id;
        var now = SystemClock.ElapsedRealtime();
        if (_identityWindow != id || (_identityStartedAt != 0 && now - _identityStartedAt >= 6_000))
        {
            ForgetIdentity();
            _identityWindow = id;
        }
        var age = now - _identityReadAt;
        if (_identityStartedAt == 0 && (_identityReadAt == 0 || age >= (_identityPackage is null ? 350 : 4_000)))
        {
            var snapshot = AccessibilityWindowInfo.Obtain(window);
            if (snapshot is null) return null;
            if (!PollSlots.Wait(0))
            {
                snapshot.Dispose();
                return age < 6_000 ? _identityPackage : null;
            }
            var epoch = _identityEpoch;
            _identityStartedAt = now;
            _ = System.Threading.Tasks.Task.Run(() =>
            {
                string? package = null;
                try
                {
                    using var root = snapshot.Root;
                    if (root?.WindowId == id) package = root.PackageName;
                }
                catch (Exception e)
                {
                    Log.Warn("KeywordFlipService", $"Window identity lookup failed: {e.Message}");
                }
                finally
                {
                    snapshot.Dispose();
                    PollSlots.Release();
                }
                _handler.Post(() =>
                {
                    if (epoch != _identityEpoch || !ReferenceEquals(_connectedService, this)) return;
                    var changed = _identityPackage != package || _identityReadAt == 0;
                    _identityStartedAt = 0;
                    _identityReadAt = SystemClock.ElapsedRealtime();
                    _identityPackage = _identityReadAt - now >= 6_000 ? null : package;
                    if (_identityReadAt - now >= 250)
                        Log.Info("KeywordFlipService", $"Window {id} background root={_identityReadAt - now}ms");
                    if (changed) RefreshAfterSettingsChange();
                });
            });
        }
        return age < 6_000 ? _identityPackage : null;
    }

    private static string? ReadPackage(AccessibilityWindowInfo window)
    {
        using var root = window.Root;
        return root?.WindowId == window.Id ? root.PackageName : null;
    }
}
