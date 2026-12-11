using Microsoft.Maui.ApplicationModel;
using Microsoft.Maui.Storage;

#if ANDROID
using Android.Content;
using Android.Provider;
#endif

namespace AutoFlip;

public partial class MainPage : ContentPage
{
    private const string RunningKey = "autoflip.running";
    private const string KeywordsKey = "autoflip.keywords";
    private const string DirectionKey = "autoflip.direction";
    private const string RegionKey = "autoflip.region";
    private const string RegionSelectionRequestedKey = "autoflip.regionSelectionRequested";
    private const string IntervalKey = "autoflip.intervalHalfSeconds";
    private const string SwipeCooldownKey = "autoflip.swipeCooldownHalfSeconds";
    private const string OverlayVisibleKey = "autoflip.overlayVisible";
    private const string SwipeCountKey = "autoflip.swipeCount";
    private const string SessionSwipeBaselineKey = "autoflip.sessionSwipeBaseline";
    private const string DefaultKeyword = "上滑继续观看";
    private string _direction = "Up";
    private string _region = "Middle";
    private IDispatcherTimer? _refreshTimer;
    private long _logRevision = -1;
    private bool _logExpanded;
    private bool? _accessibilityEnabled;

    public MainPage()
    {
        InitializeComponent();
        AppVersionLabel.Text = $"版本 {AppInfo.Current.VersionString}";
        var savedKeywords = Preferences.Get(KeywordsKey, "");
        KeywordEntry.Text = string.IsNullOrWhiteSpace(savedKeywords) ? DefaultKeyword : savedKeywords;
        _direction = Preferences.Get(DirectionKey, "Up");
        _region = Preferences.Get(RegionKey, "Middle");
        IntervalSlider.Value = Preferences.Get(IntervalKey, 3) / 2d;
        SwipeCooldownSlider.Value = Preferences.Get(SwipeCooldownKey, 4) / 2d;
        OverlaySwitch.IsToggled = Preferences.Get(OverlayVisibleKey, true);
        UpdateIntervalLabel(IntervalSlider.Value);
        UpdateSwipeCooldownLabel(SwipeCooldownSlider.Value);
        UpdateDirectionButtons();
        UpdateRegionButtons();
        UpdateRunButton();
    }

    protected override void OnAppearing()
    {
        base.OnAppearing();
        RefreshServiceStatus();
        UpdateRunButton();
        UpdateSwipeCount();
        UpdateProcessingLog();
        _refreshTimer ??= Dispatcher.CreateTimer();
        _refreshTimer.Interval = TimeSpan.FromMilliseconds(700);
        _refreshTimer.Tick -= OnRefreshTick;
        _refreshTimer.Tick += OnRefreshTick;
        _refreshTimer.Start();
#if ANDROID
        StartAppUpdateCheck();
#endif
    }

    protected override void OnDisappearing()
    {
        _refreshTimer?.Stop();
        base.OnDisappearing();
    }

    private void OnDirectionClicked(object? sender, EventArgs e)
    {
        if (sender is Button { CommandParameter: string direction })
        {
            _direction = direction;
            Preferences.Set(DirectionKey, direction);
            UpdateDirectionButtons();
        }
    }

    private void OnIntervalChanged(object? sender, ValueChangedEventArgs e)
    {
        var interval = Math.Clamp(Math.Round(e.NewValue * 2, MidpointRounding.AwayFromZero) / 2, 0.5, 3);
        if (Math.Abs(IntervalSlider.Value - interval) > 0.001)
            IntervalSlider.Value = interval;
        UpdateIntervalLabel(interval);
        Preferences.Set(IntervalKey, (int)(interval * 2));
    }

    private void UpdateIntervalLabel(double interval) =>
        IntervalLabel.Text = $"{interval:0.#} 秒";

    private void OnSwipeCooldownChanged(object? sender, ValueChangedEventArgs e)
    {
        var cooldown = Math.Clamp(Math.Round(e.NewValue * 2, MidpointRounding.AwayFromZero) / 2, 0.5, 10);
        if (Math.Abs(SwipeCooldownSlider.Value - cooldown) > 0.001)
            SwipeCooldownSlider.Value = cooldown;
        UpdateSwipeCooldownLabel(cooldown);
        Preferences.Set(SwipeCooldownKey, (int)(cooldown * 2));
    }

    private void UpdateSwipeCooldownLabel(double cooldown) =>
        SwipeCooldownLabel.Text = $"{cooldown:0.#} 秒";

    private void OnOverlayToggled(object? sender, ToggledEventArgs e) =>
        Preferences.Set(OverlayVisibleKey, e.Value);

    private void OnRegionClicked(object? sender, EventArgs e)
    {
        if (sender is Button { CommandParameter: string region })
        {
            _region = region;
            Preferences.Set(RegionKey, region);
            UpdateRegionButtons();
        }
    }

    private async void OnCustomRegionClicked(object? sender, EventArgs e)
    {
        if (!IsAccessibilityServiceEnabled())
        {
            await DisplayAlertAsync("需要无障碍权限", "请先启用“翻页识别”无障碍服务后再框选识别区域。", "前往设置");
            OnServiceClicked(sender, e);
            return;
        }

        Preferences.Set(RegionSelectionRequestedKey, true);
        ProcessingLog.Add("正在准备区域框选");
        Platform.CurrentActivity?.MoveTaskToBack(true);
    }

    private void OnRefreshTick(object? sender, EventArgs e)
    {
#if ANDROID
        if (MainActivity.IsForeground)
            RefreshServiceStatus();
#endif
        UpdateRunButton();
        UpdateProcessingLog();
        UpdateSwipeCount();
        var region = Preferences.Get(RegionKey, "Middle");
        if (_region != region)
        {
            _region = region;
            UpdateRegionButtons();
        }
    }

    private void UpdateProcessingLog()
    {
        var limit = _logExpanded ? ProcessingLog.Capacity : ProcessingLog.PreviewCount;
        var entries = ProcessingLog.ReadChanges(ref _logRevision, limit);
        if (entries is null)
            return;

        BindableLayout.SetItemsSource(LogList, entries);
        EmptyLogLabel.IsVisible = entries.Length == 0;
    }

    private void OnToggleLogClicked(object? sender, EventArgs e)
    {
        _logExpanded = !_logExpanded;
        ToggleLogButton.Text = _logExpanded ? "收起" : "展开";
        SemanticProperties.SetHint(ToggleLogButton, _logExpanded ? "仅显示最近 3 条处理日志" : "显示最近 30 条处理日志");
        _logRevision = -1;
        UpdateProcessingLog();
    }

    private async void OnResetSwipeCountClicked(object? sender, EventArgs e)
    {
        if (!await DisplayAlertAsync("清零自动上滑次数", "要将累计次数清零吗？", "清零", "取消"))
            return;

        var count = Preferences.Get(SwipeCountKey, 0);
        var baseline = Preferences.Get(SessionSwipeBaselineKey, 0);
        // Shift the session's baseline by the same amount as the cumulative count.
        Preferences.Set(SessionSwipeBaselineKey, baseline - count);
        Preferences.Set(SwipeCountKey, 0);
        UpdateSwipeCount();
    }

    private void UpdateSwipeCount()
    {
        var count = Preferences.Get(SwipeCountKey, 0);
        SwipeCountLabel.Text = count.ToString();
        ResetSwipeCountButton.IsEnabled = count > 0;
    }

    private async void OnServiceClicked(object? sender, EventArgs e)
    {
#if ANDROID
        try
        {
            Platform.CurrentActivity?.StartActivity(new Intent(Settings.ActionAccessibilitySettings));
        }
        catch (Exception)
        {
            await DisplayAlertAsync("无法打开设置", "请在系统设置的无障碍服务中启用“翻页识别”。", "知道了");
        }
#else
        await DisplayAlertAsync("Android 功能", "无障碍服务仅支持 Android。", "知道了");
#endif
    }

    private async void OnRunClicked(object? sender, EventArgs e)
    {
        var isRunning = Preferences.Get(RunningKey, false);
        if (!isRunning)
        {
            var keywords = NormalizeKeywords(KeywordEntry.Text);
            if (keywords.Length == 0)
            {
                await DisplayAlertAsync("需要关键词", "先输入至少一个要检测的关键词。", "知道了");
                return;
            }

#if ANDROID
            if (!IsAccessibilityServiceEnabled())
            {
                await DisplayAlertAsync("需要无障碍权限", "请先启用“翻页识别”无障碍服务。", "前往设置");
                OnServiceClicked(sender, e);
                return;
            }
#endif
            Preferences.Set(KeywordsKey, string.Join(",", keywords));
            Preferences.Set(RunningKey, true);
            ProcessingLog.Add("已开启识别");
        }
        else
        {
            Preferences.Set(RunningKey, false);
            ProcessingLog.Add("已暂停识别");
        }

        UpdateRunButton();
        UpdateProcessingLog();
        RefreshServiceStatus();
    }

    private void UpdateDirectionButtons()
    {
        SetButtonSelection(UpButton, _direction == "Up");
        SetButtonSelection(DownButton, _direction == "Down");
        SetButtonSelection(LeftButton, _direction == "Left");
        SetButtonSelection(RightButton, _direction == "Right");
    }

    private void UpdateRegionButtons()
    {
        SetButtonSelection(TopRegionButton, _region == "Top");
        SetButtonSelection(MiddleRegionButton, _region == "Middle");
        SetButtonSelection(BottomRegionButton, _region == "Bottom");
        SetButtonSelection(CustomRegionButton, _region == "Custom");
    }

    private static void SetButtonSelection(Button button, bool selected)
    {
        button.BackgroundColor = selected ? Color.FromArgb("#16866A") : Colors.White;
        button.TextColor = selected ? Colors.White : Color.FromArgb("#40514A");
        button.BorderColor = selected ? Color.FromArgb("#16866A") : Color.FromArgb("#D3DDD8");
        button.BorderWidth = 1;
    }

    private void UpdateRunButton()
    {
        var running = Preferences.Get(RunningKey, false);
        RunButton.Text = running ? "暂停识别" : "开始识别";
        RunButton.BackgroundColor = running ? Color.FromArgb("#B54D3D") : Color.FromArgb("#16866A");
        StatusBadge.Text = running ? "识别中" : "未启动";
        StatusBadge.TextColor = running ? Color.FromArgb("#176B56") : Color.FromArgb("#65736E");
        StatusBadge.BackgroundColor = running ? Color.FromArgb("#D9EEE6") : Color.FromArgb("#E4EAE7");
    }

    private void RefreshServiceStatus()
    {
#if ANDROID
        var enabled = IsAccessibilityServiceEnabled();
        if (_accessibilityEnabled == enabled)
            return;

        _accessibilityEnabled = enabled;
        ServiceDot.Color = enabled ? Color.FromArgb("#16866A") : Color.FromArgb("#E3A63B");
        ServiceStatus.Text = enabled
            ? "无障碍服务已启用，可在悬浮窗暂停或继续"
            : "需先启用系统无障碍服务，之后可在悬浮窗暂停或继续";
        ServiceButton.Text = enabled ? "管理无障碍服务" : "开启无障碍服务";
#endif
    }

#if ANDROID
    private static bool IsAccessibilityServiceEnabled()
    {
        var context = Platform.AppContext;
        var packageName = context.PackageName;
        var serviceClassName = $"{packageName}.{nameof(KeywordFlipService)}";
        var enabledServices = Settings.Secure.GetString(context.ContentResolver, Settings.Secure.EnabledAccessibilityServices);
        if (string.IsNullOrEmpty(enabledServices))
            return false;

        foreach (var service in enabledServices.Split(':', StringSplitOptions.RemoveEmptyEntries))
        {
            using var component = ComponentName.UnflattenFromString(service);
            if (component?.PackageName == packageName && component?.ClassName == serviceClassName)
                return true;
        }

        return false;
    }
#endif

    private static string[] NormalizeKeywords(string? input) =>
        (input ?? "")
            .Split(new[] { ',', '，', ';', '；', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(keyword => keyword.Trim())
            .Where(keyword => keyword.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
}
