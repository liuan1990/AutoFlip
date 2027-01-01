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
    private const string IntervalKey = "autoflip.intervalHalfSeconds";
    private const string SwipeCooldownKey = "autoflip.swipeCooldownHalfSeconds";
    private const string OverlayVisibleKey = "autoflip.overlayVisible";
    private const string DebugProfileKey = "autoflip.debugProfile";
    private string _direction = "Up";
    private string _region = RecognitionDefaults.Region;
    private IDispatcherTimer? _refreshTimer;
    private long _logRevision = -1;
    private bool _logExpanded;
    private SwipeTotals? _displayedTotals;
    private (bool Enabled, bool Connected)? _accessibilityStatus;

    public MainPage()
    {
        InitializeComponent();
        AppVersionLabel.Text = $"版本 {AppInfo.Current.VersionString}";
        var savedKeywords = RecognitionDefaults.MigrateKeywords(Preferences.Get(KeywordsKey, ""));
        KeywordEntry.Text = savedKeywords;
        _direction = Preferences.Get(DirectionKey, "Up");
        _region = Preferences.Get(RegionKey, RecognitionDefaults.Region);
        IntervalSlider.Value = Preferences.Get(IntervalKey, RecognitionDefaults.Interval) / 2d;
        SwipeCooldownSlider.Value = Preferences.Get(SwipeCooldownKey, 4) / 2d;
        OverlaySwitch.IsToggled = Preferences.Get(OverlayVisibleKey, true);
        DebugSwitch.IsToggled = Preferences.Get(DebugProfileKey, true);
        UpdateIntervalLabel(IntervalSlider.Value);
        UpdateSwipeCooldownLabel(SwipeCooldownSlider.Value);
        UpdateDirectionButtons();
        UpdateRegionButtons();
        UpdateRunButton();
        UpdateRecognitionAppsLabel();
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

    private void OnOverlayToggled(object? sender, ToggledEventArgs e)
    {
        Preferences.Set(OverlayVisibleKey, e.Value);
#if ANDROID
        KeywordFlipService.RefreshAfterSettingsChange();
#endif
    }

    private void OnDebugToggled(object? sender, ToggledEventArgs e)
    {
        Preferences.Set(DebugProfileKey, e.Value);
#if ANDROID
        KeywordFlipService.RefreshAfterSettingsChange();
#endif
    }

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

#if ANDROID
        if (!KeywordFlipService.IsConnected || RecognitionApps.Read().Length == 0)
        {
            await DisplayAlertAsync("暂不能框选", "请等待无障碍服务连接，并先选择要识别的应用。", "知道了");
            return;
        }

        if (!await DisplayAlertAsync("自定义框选",
                "继续后请在 15 秒内切换到已选应用；也可直接在目标应用里长按悬浮条框选。", "继续", "取消"))
            return;

        KeywordFlipService.PrepareRegionSelection();
        Platform.CurrentActivity?.MoveTaskToBack(true);
#endif
    }

    private void UpdateRecognitionAppsLabel()
    {
#if ANDROID
        var count = RecognitionApps.Parse(RecognitionApps.Read()).Count;
        RecognitionAppsLabel.Text = count == 0 ? "尚未选择应用，识别不会运行" : $"已选 {count} 个应用 · 仅在它们位于前台时识别";
#endif
    }

    private async void OnChooseAppsClicked(object? sender, EventArgs e)
    {
#if ANDROID
        if (Platform.CurrentActivity is not { } activity)
            return;

        try
        {
            var apps = await Task.Run(() => RecognitionApps.List(Platform.AppContext));
            if (!MainActivity.IsForeground || activity.IsFinishing || activity.IsDestroyed)
                return;
            if (apps.Count == 0)
            {
                await DisplayAlertAsync("没有可选应用", "没有找到可以从启动器打开的应用。", "知道了");
                return;
            }

            var saved = RecognitionApps.Parse(RecognitionApps.Read());
            var labels = apps.Select(app => $"{app.Label}\n{app.Package}").ToArray();
            var selected = apps.Select(app => saved.Contains(app.Package)).ToArray();
            using var builder = new Android.App.AlertDialog.Builder(activity);
            builder.SetTitle("选择允许识别的应用");
            builder.SetMultiChoiceItems(labels, selected, (_, args) => selected[args.Which] = args.IsChecked);
            builder.SetNegativeButton("取消", (_, _) => { });
            builder.SetPositiveButton("保存", (_, _) =>
            {
                var packages = apps.Where((_, index) => selected[index]).Select(app => app.Package).ToArray();
                RecognitionApps.Save(packages);
                if (packages.Length == 0)
                    Preferences.Set(RunningKey, false);
                KeywordFlipService.RefreshAfterSettingsChange();
                UpdateRecognitionAppsLabel();
                UpdateRunButton();
            });
            builder.Show();
        }
        catch (Exception exception)
        {
            Android.Util.Log.Warn("KeywordFlipService", $"Could not load recognition app picker: {exception}");
            await DisplayAlertAsync("无法读取应用列表", "请稍后重新打开应用列表。", "知道了");
        }
#endif
    }

    private void OnRefreshTick(object? sender, EventArgs e)
    {
#if ANDROID
        if (!MainActivity.IsForeground) return;
        RefreshServiceStatus();
#endif
        UpdateRunButton();
        UpdateProcessingLog();
        UpdateSwipeCount();
        var region = Preferences.Get(RegionKey, RecognitionDefaults.Region);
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
        if (!await DisplayAlertAsync("清零历史累计", "所有模式的历史次数都会清零，已学习的模板会保留。", "清零", "取消"))
            return;

        SwipeHistory.Clear();
        UpdateSwipeCount();
    }

    private void UpdateSwipeCount()
    {
        var totals = SwipeHistory.Read();
        if (_displayedTotals == totals)
            return;
        _displayedTotals = totals;
        SwipeCountLabel.Text = totals.Total.ToString("N0");
        SmartOcrCountLabel.Text = totals.SmartOcr.ToString("N0");
        SmartTemplateCountLabel.Text = totals.SmartTemplate.ToString("N0");
        ManualOcrCountLabel.Text = totals.ManualOcr.ToString("N0");
        AccessibilityCountLabel.Text = totals.Accessibility.ToString("N0");
        LegacyCountLabel.Text = totals.Legacy.ToString("N0");
        LegacyCountRow.IsVisible = totals.Legacy > 0;
        ResetSwipeCountButton.IsEnabled = totals.Total > 0;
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
#if ANDROID
        if (RecognitionApps.Read().Length == 0)
        {
            OnChooseAppsClicked(sender, e);
            return;
        }
#endif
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
            if (!KeywordFlipService.IsConnected)
            {
                await DisplayAlertAsync("等待无障碍服务连接", "系统开关已启用，但服务还没有连接。请稍后刷新状态。", "知道了");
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

#if ANDROID
        KeywordFlipService.RefreshAfterSettingsChange();
#endif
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
        SetButtonSelection(AutoRegionButton, _region == RecognitionDefaults.Region);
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
#if ANDROID
        running &= RecognitionApps.Read().Length != 0;
#endif
        RunButton.Text = running ? "暂停识别" : "开始识别";
        RunButton.BackgroundColor = running ? Color.FromArgb("#B54D3D") : Color.FromArgb("#16866A");
        StatusBadge.Text = !running ? "未启动" : _accessibilityStatus is not (true, true) ? "未连接" :
            !OverlaySwitch.IsToggled ? "待机" : "已开启";
        StatusBadge.TextColor = running ? Color.FromArgb("#176B56") : Color.FromArgb("#65736E");
        StatusBadge.BackgroundColor = running ? Color.FromArgb("#D9EEE6") : Color.FromArgb("#E4EAE7");
    }

    private void RefreshServiceStatus()
    {
#if ANDROID
        var enabled = IsAccessibilityServiceEnabled();
        var connected = KeywordFlipService.IsConnected;
        if (_accessibilityStatus == (enabled, connected))
            return;

        _accessibilityStatus = (enabled, connected);
        ServiceDot.Color = connected ? Color.FromArgb("#16866A") : Color.FromArgb("#E3A63B");
        ServiceStatus.Text = (enabled, connected) switch
        {
            (true, true) => "无障碍服务已连接；仅在已选应用中识别",
            (true, false) => "系统开关已启用，正在等待无障碍服务连接",
            _ => "请先在系统设置中启用无障碍服务"
        };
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
