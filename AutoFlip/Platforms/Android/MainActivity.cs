using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;

namespace AutoFlip;

[Activity(Theme = "@style/Maui.SplashTheme", MainLauncher = true, LaunchMode = LaunchMode.SingleTop, ConfigurationChanges = ConfigChanges.ScreenSize | ConfigChanges.Orientation | ConfigChanges.UiMode | ConfigChanges.ScreenLayout | ConfigChanges.SmallestScreenSize | ConfigChanges.Density)]
public class MainActivity : MauiAppCompatActivity
{
    private const int InstallPermissionRequest = 7303;
    private static volatile bool _isForeground;
    private TaskCompletionSource? _installPermissionResult;

    internal static bool IsForeground => _isForeground;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        if (Build.VERSION.SdkInt >= BuildVersionCodes.Tiramisu &&
            CheckSelfPermission(Android.Manifest.Permission.PostNotifications) != Permission.Granted)
        {
            RequestPermissions(
                new[] { Android.Manifest.Permission.PostNotifications },
                7302);
        }
    }

    protected override void OnResume()
    {
        _isForeground = true;
        base.OnResume();
        KeywordFlipService.RefreshAfterSettingsChange();
        if (Microsoft.Maui.Controls.Application.Current?.Windows.FirstOrDefault()?.Page is MainPage page)
            page.ContinueAppUpdate();
    }

    protected override void OnPause()
    {
        _isForeground = false;
        base.OnPause();
        KeywordFlipService.RefreshAfterSettingsChange();
    }

    protected override void OnDestroy()
    {
        _installPermissionResult?.TrySetCanceled();
        if (IsFinishing)
            ProcessingLog.Clear();

        base.OnDestroy();
    }

    internal async Task<bool> RequestInstallPermissionAsync()
    {
        using var settings = new Intent(Android.Provider.Settings.ActionManageUnknownAppSources,
            Android.Net.Uri.Parse($"package:{PackageName}"));
        var result = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _installPermissionResult = result;
        try
        {
            StartActivityForResult(settings, InstallPermissionRequest);
            await result.Task;
            return PackageManager?.CanRequestPackageInstalls() == true;
        }
        finally
        {
            _installPermissionResult = null;
        }
    }

    protected override void OnActivityResult(int requestCode, Result resultCode, Intent? data)
    {
        base.OnActivityResult(requestCode, resultCode, data);
        if (requestCode == InstallPermissionRequest)
            _installPermissionResult?.TrySetResult();
    }
}
