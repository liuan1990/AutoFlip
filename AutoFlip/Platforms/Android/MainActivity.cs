using Android.App;
using Android.Content.PM;
using Android.OS;

namespace AutoFlip;

[Activity(Theme = "@style/Maui.SplashTheme", MainLauncher = true, LaunchMode = LaunchMode.SingleTop, ConfigurationChanges = ConfigChanges.ScreenSize | ConfigChanges.Orientation | ConfigChanges.UiMode | ConfigChanges.ScreenLayout | ConfigChanges.SmallestScreenSize | ConfigChanges.Density)]
public class MainActivity : MauiAppCompatActivity
{
    private static volatile bool _isForeground;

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
    }

    protected override void OnPause()
    {
        _isForeground = false;
        base.OnPause();
    }

    protected override void OnDestroy()
    {
        if (IsFinishing)
            ProcessingLog.Clear();

        base.OnDestroy();
    }
}
