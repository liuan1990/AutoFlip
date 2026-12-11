using Android.Content;
using Android.Content.PM;
using Microsoft.Maui.ApplicationModel;

namespace AutoFlip;

public partial class MainPage
{
    private bool _updateCheckStarted;
    private Func<MainActivity, Task>? _pendingUpdate;

    private async void StartAppUpdateCheck()
    {
        if (_updateCheckStarted)
            return;

        _updateCheckStarted = true;
        try
        {
            var installedVersion = Version.Parse(AppInfo.Current.VersionString);
            var release = await GitHubAppUpdates.CheckAsync(installedVersion, CancellationToken.None);
            if (release is not null)
            {
                _pendingUpdate = activity => OfferUpdateAsync(activity, release);
                ContinueAppUpdate();
            }
        }
        catch (Exception ex)
        {
            Android.Util.Log.Warn("AutoFlip.Update", $"Release check failed: {ex.Message}");
        }
    }

    internal async void ContinueAppUpdate()
    {
        if (!MainActivity.IsForeground || Platform.CurrentActivity is not MainActivity activity ||
            activity.IsFinishing || activity.IsDestroyed || _pendingUpdate is not { } update)
        {
            return;
        }

        _pendingUpdate = null;
        try
        {
            await update(activity);
        }
        catch (OperationCanceledException) when (activity.IsFinishing || activity.IsDestroyed)
        {
        }
        catch (Exception ex)
        {
            Android.Util.Log.Warn("AutoFlip.Update", $"Update failed: {ex.Message}");
            if (MainActivity.IsForeground && !activity.IsFinishing && !activity.IsDestroyed)
                await DisplayAlertAsync("更新失败", "无法完成更新。请稍后重新打开应用重试。", "知道了");
        }
    }

    private async Task OfferUpdateAsync(MainActivity activity, GitHubAppUpdates.Release release)
    {
        var size = release.Size / (1024d * 1024d);
        if (!await DisplayAlertAsync($"发现新版本 {release.Version}",
            $"从 GitHub 下载约 {size:0.#} MB 的安装包？", "下载更新", "稍后"))
        {
            return;
        }

        using var cancellation = new CancellationTokenSource();
        using var builder = new Android.App.AlertDialog.Builder(activity);
        builder.SetTitle("正在下载更新");
        builder.SetMessage("下载并校验安装包，请稍候。");
        builder.SetNegativeButton("取消", (_, _) => cancellation.Cancel());
        builder.SetCancelable(false);
        using var dialog = builder.Create() ?? throw new InvalidOperationException("Unable to create download dialog.");
        dialog.Show();

        try
        {
            var folder = Directory.CreateDirectory(Path.Combine(FileSystem.CacheDirectory, "updates"));
            var path = Path.Combine(folder.FullName, "AutoFlip-update.apk");
            await GitHubAppUpdates.DownloadAsync(release, path, cancellation.Token);
            _pendingUpdate = current => InstallUpdateAsync(current, release.Version, path);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            Android.Util.Log.Warn("AutoFlip.Update", $"Download failed: {ex.Message}");
            _pendingUpdate = _ => DisplayAlertAsync("更新失败", "安装包下载或校验失败。请检查网络后重新打开应用重试。", "知道了");
        }
        finally
        {
            if (!activity.IsFinishing && !activity.IsDestroyed)
                dialog.Dismiss();
        }

        ContinueAppUpdate();
    }

    private async Task InstallUpdateAsync(MainActivity activity, Version version, string path)
    {
        var packageManager = activity.PackageManager!;
#pragma warning disable CS0618 // This overload also supports Android 11 and 12.
        var package = packageManager.GetPackageArchiveInfo(path, (PackageInfoFlags)0);
#pragma warning restore CS0618
        if (package is null ||
            package.PackageName != activity.PackageName ||
            package.VersionName != version.ToString() ||
            !long.TryParse(AppInfo.Current.BuildString, out var installedBuild) ||
            package.LongVersionCode <= installedBuild)
        {
            File.Delete(path);
            await DisplayAlertAsync("无法安装更新", "安装包的应用标识或版本与发布信息不匹配。", "知道了");
            return;
        }

        if (!packageManager.CanRequestPackageInstalls())
        {
            if (!await DisplayAlertAsync("需要安装授权",
                "请在系统设置中允许「翻页识别」安装应用。返回后将打开系统安装界面。",
                "前往设置", "取消") || !await activity.RequestInstallPermissionAsync())
            {
                return;
            }

            if (!MainActivity.IsForeground)
            {
                _pendingUpdate = current => InstallUpdateAsync(current, version, path);
                return;
            }
        }

        using var apk = new Java.IO.File(path);
        using var uri = AndroidX.Core.Content.FileProvider.GetUriForFile(activity, $"{activity.PackageName}.updates", apk);
        using var intent = new Intent(Intent.ActionView);
        intent.SetDataAndType(uri, "application/vnd.android.package-archive");
        intent.AddFlags(ActivityFlags.GrantReadUriPermission);
        activity.StartActivity(intent);
    }
}
