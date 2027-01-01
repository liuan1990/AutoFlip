using Android.App;
using Android.Runtime;

namespace AutoFlip;

[Application]
public class MainApplication : MauiApplication
{
	public MainApplication(IntPtr handle, JniHandleOwnership ownership)
		: base(handle, ownership)
	{
	}

	protected override MauiApp CreateMauiApp() => MauiProgram.CreateMauiApp();

	public override void OnCreate()
	{
		base.OnCreate();
		_ = System.Threading.Tasks.Task.Run(ReportPreviousExit);
	}

	private void ReportPreviousExit()
	{
		try
		{
			var manager = GetSystemService(ActivityService) as ActivityManager;
			using var exit = manager?.GetHistoricalProcessExitReasons(PackageName, 0, 1)?.FirstOrDefault();
			if (exit is null) return;
			var code = (ApplicationExitInfoReason)exit.Reason;
			var reason = code switch
			{
				ApplicationExitInfoReason.Anr => "无响应",
				ApplicationExitInfoReason.Crash => "应用崩溃",
				ApplicationExitInfoReason.CrashNative => "本机代码崩溃",
				ApplicationExitInfoReason.LowMemory => "系统内存不足",
				ApplicationExitInfoReason.ExcessiveResourceUsage => "资源占用过高",
				ApplicationExitInfoReason.InitializationFailure => "初始化失败",
				ApplicationExitInfoReason.Other when exit.Description?.Contains("frozen-exec-service") == true
					=> "服务执行期间进程被冻结，系统已终止进程",
				ApplicationExitInfoReason.Other => "系统终止了进程",
				ApplicationExitInfoReason.Freezer when OperatingSystem.IsAndroidVersionAtLeast(33) => "系统冻结后终止进程",
				_ => null
			};
			if (reason is null) return;
			var at = DateTimeOffset.FromUnixTimeMilliseconds(exit.Timestamp).ToLocalTime();
			ProcessingLog.Add("上次进程异常退出", $"{at:MM-dd HH:mm:ss} · {reason}");
			Android.Util.Log.Warn("KeywordFlipService", $"Previous process exit: {code}, time={at:O}");
		}
		catch (Exception e)
		{
			Android.Util.Log.Warn("KeywordFlipService", $"Exit history unavailable: {e.Message}");
		}
	}
}
