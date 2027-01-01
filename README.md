# AutoFlip（短视频自动滑屏）

在其他渠道看到过覆盖本功能的应用，但仅试用30天，要求分享解锁。不喜欢这种宣传推广方式，所以使用AI工具编写了本软件。

AutoFlip 是一款 Android 辅助工具，安装后显示为「翻页识别」。启用无障碍服务、选择目标应用并开始识别后，AutoFlip 仅在已选应用位于前台时检测选区内的文字，命中关键词时执行指定方向的滑动。

## 界面预览

v1.0.3 主界面，包含关键词、翻页方向、自定义识别区域、计数及处理日志。点击图片可查看原图。

<a href="docs/images/autoflip-v1.0.3-ui.png">
  <img src="docs/images/autoflip-v1.0.3-ui.png" alt="AutoFlip v1.0.3 主界面：关键词、滑动设置、自定义识别区域与处理日志" width="360">
</a>

## 应用信息

| 项目 | 信息 |
| --- | --- |
| 应用名称 | 翻页识别（AutoFlip） |
| 包名 | `cn.codex.autoflip` |
| 项目版本 | `1.1.8`，Android 版本代码 `21` |
| 系统要求 | Android 11（API 30）及以上，目标 API 36 |
| 版本查看 | 滚动到应用首页底部 |
| 项目许可证 | MIT License |

公开发行包见 [GitHub Releases](https://github.com/liuan1990/AutoFlip/releases)。本地构建方法见下文，历次变更见 [CHANGELOG.md](CHANGELOG.md)。

## 功能

- 默认关键词为「上滑继续」。可用逗号分隔多个关键词。红果智能模式命中可信模板或明确的底部提示时首帧上滑。正常播放时双图标匹配、静止候选去重可减少 OCR，每帧仍检查模板和新提示。
- 「选择应用」支持多选可从启动器打开的应用。按包名保存；同名应用可在列表中通过包名区分。
- 支持红果智能学习、上中下三分之一识别区和自定义底部区域。智能模式在其他应用中使用下三分之一的通用检测。
- 识别间隔可设为 0.5 至 3 秒，默认 0.5 秒。滑动冷却可设为 0.5 至 10 秒，默认 2 秒。红果智能模式执行上滑，手动区域支持四个方向。
- 悬浮条可暂停或恢复识别，拖动后会贴边缩成悬浮球。悬浮球显示本次应用进程启动以来的次数。
- 首页按识别来源显示历史累计，可通过「清零」重置。红果智能 OCR 和模板只记录已确认翻页；通用 OCR 与无障碍兜底记录 Android 回报完成的手势。旧版未分类计数单独保留。
- 首页底部的处理日志默认实时显示最近 3 条，点按「展开」可查看最近 30 条。日志带时间，区分截图失败、OCR 失败、未命中、命中、冷却和手势结果。连续相同结果合并计数，记录仅在内存中保留，关闭应用时清空。
- OCR 在设备端使用 Google ML Kit 中文识别。手动选区的 OCR 未命中时使用可见无障碍文字辅助。红果智能模式设计与验证见 [智能识别方案](docs/adaptive-recognition.md)。

## 使用与权限

从 `1.0.4` 起，每次全新打开应用时自动检查 GitHub 正式版。确认更新后下载 APK，首次安装可能需要在系统设置中授权，最后在 Android 安装界面确认覆盖更新。

1. 安装 APK，打开「翻页识别」，点按「开启无障碍服务」，在系统设置中启用「翻页识别」后返回首页。
2. 点按「选择应用」，勾选一个或多个目标，核对应用名及包名后点按「保存」。初装或升级后默认没有已选应用；清空并保存会暂停识别。
3. 设置关键词、方向和识别区，点按「开始识别」，再打开已选应用。点按悬浮球可展开，点按展开的悬浮条可暂停或恢复识别。
4. 关闭首页的「显示悬浮条」可隐藏悬浮控件并暂停识别。也可随时通过系统设置关闭无障碍服务。

如需框选，打开已选应用后长按悬浮控件，拖动横向分界线并保存。也可从首页点按「自定义框选」，确认后在 15 秒内切换到已选应用。切回其他应用会关闭正在显示的框选界面。

切到未选应用、桌面、锁屏、分屏或无法确认目标窗口的页面时，不开始截图、OCR 或滑动，悬浮条隐藏。返回已选应用后，若仍为「已开启」，将使用新画面继续识别。为避免键盘和系统界面接收手势，输入法或通知面板覆盖目标时也会等待。首页区分「系统开关已启用」与「无障碍服务已连接」。

Android 14 及以上使用目标窗口截图；Android 11–13 先核对前台窗口，再请求系统截屏，并在裁切后、交给 OCR 前重新核对窗口。项目代码没有上传截图或识别文本的功能。通知权限用于显示识别已开启的状态。请仅在自己有权操作的设备和内容上使用，并确认目标应用允许此类自动化操作。

Android 系统可能会对无障碍服务、通知、后台运行和屏幕截图施加额外限制；不同设备的系统版本和厂商实现可能影响功能。

## 长时间运行排查与真机验证

旧版有两个可从代码复现的停机路径：`OnInterrupt()` 把用户的运行开关持久化为关闭；轮询回调遇到未捕获异常时，下一轮不会再排队，而首页只检查系统设置开关，两者都可能表现成有权限但不工作。旧版识别截图也只释放了 Java 包装对象，未显式关闭截屏的 `HardwareBuffer`。新版分别保留启动状态、保证轮询重新排队并记录异常、关闭底层缓冲区。若系统解绑服务，首页会显示等待连接；系统再次绑定后恢复轮询。厂商是否杀进程、解绑后是否自动重连，须以问题手机的日志为准。

1. 安装 APK 后先保持识别名单为空。启用无障碍服务，确认首页显示「已连接」，在其他应用打开含关键词的页面，确认悬浮条、计数和处理日志没有识别活动。
2. 选择并保存两个不同的应用，取消一次修改，确认旧名单仍生效；关闭再打开 AutoFlip 确认名单保留。开始识别，在已选应用内验证关键词触发；切到含相同关键词的未选应用，确认计数不增加、悬浮条消失。清空名单并保存，确认运行状态关闭。
3. 已开启识别时反复快速切到未选应用、桌面、最近任务、通知栏、键盘、锁屏和分屏，再回到已选应用。前者不应出现新识别或派发手势，后者应重新获取新画面。分别从悬浮条和首页验证自定义框选，并确认未选应用上不会打开框选。
4. 让设备在原先易出问题的条件下运行，至少覆盖一次原故障出现的时长。期间多次熄屏、解锁，从最近任务划掉 AutoFlip 后返回目标应用，并检查是否需要重开权限。划掉任务不等同于系统设置里的「强行停止」。
5. 通过 ADB 保存故障前后的日志和服务状态。`Accessibility service connected/unbound` 表示绑定变化，`Polling heartbeat overdue` 表示轮询停顿后补排，`Pipeline recovery` 表示截图或 OCR 超时、连续失败后重置任务。发生故障时先抓日志，再操作权限开关。
6. 反复打开自定义框选，分别保存、取消和直接切到桌面；然后回到已选应用，确认悬浮条和识别可恢复，且 `adb logcat -b crash -d` 未出现新的 `RegionSelectorView.OnDraw` 崩溃。

```powershell
adb devices -l
adb install -r .\output\AutoFlip-v1.1.8.apk
adb logcat -v threadtime -s KeywordFlipService AndroidRuntime ActivityManager
adb shell dumpsys accessibility
adb shell dumpsys meminfo cn.codex.autoflip
```

`adb install -r` 是应用覆盖安装，不需要刷系统。若提示签名不一致，请用旧安装包的同一证书重新签名；卸载后再安装会清除本应用的设置，并需重新启用无障碍服务。

## 构建

环境需要 .NET 10 SDK、.NET MAUI 工作负载、Android SDK，以及可用于构建 Android 应用的 Java 环境。

```powershell
dotnet workload install maui-android
dotnet build .\AutoFlip\AutoFlip.csproj -c Release -f net10.0-android -r android-arm64 -p:AndroidPackageFormats=apk -p:RunAOTCompilation=false
New-Item -ItemType Directory -Force .\output
Copy-Item .\AutoFlip\bin\Release\net10.0-android\android-arm64\cn.codex.autoflip-Signed.apk .\output\AutoFlip-v1.1.8.apk
```

上述命令生成 ARM64 测试 APK，默认使用本机 Android 调试证书。覆盖升级要求新旧安装包使用同一签名证书。仓库不包含签名密钥，发布时请使用自己的发布密钥并妥善保管。Windows 上若 AAPT 无法读取含中文的构建路径，可通过 ASCII 盘符映射构建目录。

发布在线更新时，递增应用版本和 Android 版本代码，创建形如 `v1.0.4` 的正式 GitHub Release，并上传同版本的 `AutoFlip-v1.0.4.apk` 附件。APK 的包名和签名须与要升级的已安装版本一致。

## 第三方组件与资源

- [.NET MAUI](https://github.com/dotnet/maui)：应用 UI 与 Android 应用框架，MIT License。
- [Xamarin.Google.MLKit.TextRecognition](https://www.nuget.org/packages/Xamarin.Google.MLKit.TextRecognition) 与 [Xamarin.Google.MLKit.TextRecognition.Chinese](https://www.nuget.org/packages/Xamarin.Google.MLKit.TextRecognition.Chinese)：Google ML Kit 文本识别的 .NET Android 绑定；版本见 `AutoFlip/AutoFlip.csproj`。请遵守各 NuGet 包及其依赖项附带的许可证和通知。
- [Open Sans](https://fonts.google.com/specimen/Open+Sans)：项目内的 Regular 与 Semibold 字体文件，依据 SIL Open Font License 1.1 发布；许可证文本见 [OFL.txt](AutoFlip/Resources/Fonts/OFL.txt)。
- Android 无障碍服务、屏幕截图及手势 API：Android 平台 API；具体实现见 `AutoFlip/Platforms/Android/KeywordFlipService.cs`。

依赖及其传递依赖的完整许可证信息以各自发行包中的许可证和通知为准。分发二进制包时，应一并保留适用的第三方许可证和通知。

## 许可证

除明确标注的第三方组件和资源外，本项目代码以 MIT License 授权，详见 [LICENSE](LICENSE)。

## 贡献者

- CodeX

## 免责声明

本软件按“现状”提供，不作任何明示或暗示保证。使用者应自行评估隐私、安全、设备兼容性和目标平台规则，并对使用行为及其后果负责。作者不对因使用本软件导致的账号限制、内容误操作、设备问题或其他损失承担责任。
