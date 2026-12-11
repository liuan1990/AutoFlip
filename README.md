# AutoFlip（短视频自动滑屏）

在其他渠道看到过覆盖本功能的应用，但仅试用30天，要求分享解锁。不喜欢这种宣传推广方式，所以使用AI工具编写了本软件。

AutoFlip 是一款 Android 辅助工具，安装后显示为「翻页识别」。启用无障碍服务并开始识别后，应用定时检测屏幕选区内的文字，命中关键词时执行指定方向的滑动。它适用于短视频提示语触发的翻页，也可用于其他按屏幕文字触发滑动的场景。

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
| 当前版本 | `1.0.4`，Android 版本代码 `5` |
| 系统要求 | Android 11（API 30）及以上，目标 API 36 |
| 版本查看 | 滚动到应用首页底部 |
| 项目许可证 | MIT License |

本地安装包位于 `output/AutoFlip-v1.0.4.apk`，使用本机 Android 调试证书签名。公开发行包见 [GitHub Releases](https://github.com/liuan1990/AutoFlip/releases)。历次变更见 [CHANGELOG.md](CHANGELOG.md)。

## 功能

- 默认关键词为「上滑继续观看」。可用逗号分隔多个关键词，命中任一词即可触发。
- 支持上、中、下三分之一识别区，也支持自定义底部区域。
- 支持上、下、左、右四个方向。识别间隔可设为 0.5 至 3 秒，默认 1.5 秒。滑动冷却可设为 0.5 至 10 秒，默认 2 秒。
- 悬浮条可暂停或恢复识别，拖动后会贴边缩成悬浮球。悬浮球显示本次应用进程启动以来的次数。
- 首页显示累计手势次数，可通过「清零」重置累计值。计数以 Android 的手势完成回调为准，目标页面是否翻页需另行观察。
- 首页底部的处理日志默认实时显示最近 3 条，点按「展开」可查看最近 30 条。日志带时间，区分截图失败、OCR 失败、未命中、命中、冷却和手势结果。连续相同结果合并计数，记录仅在内存中保留，关闭应用时清空。
- OCR 在设备端使用 Google ML Kit 中文识别。原图未命中时，应用对同一选区放大并增强对比度后再识别，并使用选区内可见的无障碍文字辅助匹配。

## 使用与权限

从 `1.0.4` 起，每次全新打开应用时自动检查 GitHub 正式版。确认更新后下载 APK，首次安装可能需要在系统设置中授权，最后在 Android 安装界面确认覆盖更新。

1. 安装 APK，打开「翻页识别」，点按「开启无障碍服务」，在系统设置中启用「翻页识别」后返回首页。
2. 设置关键词、方向和识别区。要精确识别底部提示文字，先打开目标页面，再长按悬浮控件进入框选。上下拖动横向分界线，保留线下方的全宽区域，然后点按「保存」。也可从首页的「自定义框选」进入。
3. 在首页点按「开始识别」，然后回到目标页面。点按悬浮球可展开，点按展开的悬浮条可暂停或恢复识别。
4. 关闭首页的「显示悬浮条」可隐藏悬浮控件并暂停识别。也可随时通过系统设置关闭无障碍服务。

返回首页时，无障碍状态会自动刷新。AutoFlip 在前台时暂停截图，切换到目标应用后继续识别。

识别运行时，无障碍服务截取屏幕、读取当前窗口的可见文字，并在命中关键词后执行滑动。应用只将所选区域交给 OCR，项目代码没有上传截图或识别文本的功能。通知权限用于显示识别运行状态。请仅在自己有权操作的设备和内容上使用，并确认目标应用允许此类自动化操作。

Android 系统可能会对无障碍服务、通知、后台运行和屏幕截图施加额外限制；不同设备的系统版本和厂商实现可能影响功能。

## 构建

环境需要 .NET 10 SDK、.NET MAUI 工作负载、Android SDK，以及可用于构建 Android 应用的 Java 环境。

```powershell
dotnet workload install maui-android
dotnet restore .\AutoFlip\AutoFlip.csproj
dotnet build .\AutoFlip\AutoFlip.csproj -c Release -f net10.0-android -p:AndroidPackageFormats=apk
```

签名 APK 的构建输出位于 `AutoFlip/bin/Release/net10.0-android/cn.codex.autoflip-Signed.apk`。覆盖升级要求新旧安装包使用同一签名证书。仓库不包含签名密钥，发布时请使用自己的发布密钥并妥善保管。Windows 上若 AAPT 无法读取含中文的构建路径，可通过 ASCII 盘符映射构建目录。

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
