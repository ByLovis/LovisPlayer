# 构建 LovisPlayer

需要 Windows x64 和 PowerShell 5.1 或 7。在仓库根目录执行下列命令。首次还原需要网络，解压内核需要支持 7z 的系统 tar 或 [7-Zip](https://www.7-zip.org/)。

## 构建和测试

```powershell
.\tools\Build.ps1 -PinnedSdk -Test -Publish
```

首次还原会下载 Whisper.net 及其 Windows x64 CPU、Vulkan 运行库。语音识别模型独立于程序包，用户在「字幕 → 实时字幕」里按需下载或导入。编译和默认回归无需模型、翻译服务密钥或 PikPak 账号。

默认构建 Release。程序目录、免安装 ZIP 和对应的 SHA-256 文件在 `dist`。只想编译时去掉 `-Test -Publish`。

| 参数 | 用途 |
| --- | --- |
| `-PinnedSdk` | 指定已验证的 .NET 10 SDK，缺少时下载到项目目录。见[依赖版本与哈希](Dependencies.md)。 |
| `-Test` | 使用模拟服务和真实播放内核，检查媒体源、弹幕、进度和播放。 |
| `-UiTest` | 在交互桌面运行离屏 WPF 测试，使用临时配置和测试片。 |
| `-DisplayTest` | 需要本地图形设备和动画支持，检查全屏、缩放、置顶、控件和视频折射。 |
| `-Offline` | 使用已准备好的 SDK、播放内核和 NuGet 缓存。首次使用前先完成正常构建。 |

运行解压目录或安装目录中的 `.\LovisPlayer.exe --check-install` 可静音检查资源和 HDR10 解码。退出码 0 表示通过。详见[验证记录](Verification.md)与[界面测试](BackgroundTesting.md)。

GitHub Actions 中的「Windows x64 构建检查」可以手动运行，只检查编译、离线测试和 ZIP 内容，不上传安装包。

### 本机开发与覆盖验证

开发完成后默认只验证并覆盖当前用户已安装的副本。只有明确要求公开发布时才准备正式版、创建标签并上传 GitHub。使用新的构建目录，保留原配置和安装任务。

```powershell
$out = Join-Path '.artifacts' ('local-' + (Get-Date -Format yyyyMMdd-HHmmss))
.\tools\Build.ps1 -Offline -LocalBuild -Test -UiTest -Installer -OutputDirectory $out
.\tools\Install-Local.ps1 -OutputDirectory $out -RestartRunning
```

本机已有其他位置的 Inno Setup 7 时，构建命令可加 `-Iscc` 指定编译器路径。`-LocalBuild` 会在「关于」标出本地开发版。同版本号的正式版发布后，开发版仍可以在应用内升级到该正式版。覆盖前会检查安装记录、版本和安装包校验值。覆盖后核对可执行文件哈希并运行 `--check-install`。播放器正在运行时，`-RestartRunning` 会请求正常关闭并在自检后重新打开，无法正常退出时停止安装。省略该参数则只在播放器已退出时安装。

核心测试的可选参数 `--update-download` 会从 GitHub 下载当前正式版安装程序，核验哈希和版本后清除临时副本，不运行安装程序。核验依据见 [GitHub 发布附件元数据](https://docs.github.com/en/rest/releases/assets)。应用内更新的安装选项见 [Inno Setup 命令行参数](https://jrsoftware.org/ishelp/topic_setupcmdline.htm)，项目自定义的 `/LOVISUPDATEPID` 用于等待原进程退出。

本机安装脚本另支持 `-OpenAfterInstall`，即使安装前播放器已退出，也会在自检通过后打开媒体库。

### 分项复测

完成 Release 构建后，可在交互式 Windows 桌面运行以下命令。翻译与网盘请求由模拟服务处理。PikPak 测试需要独占 `127.0.0.1:17896`，请先结束正在进行的浏览器授权，并按顺序运行核心与界面测试。

```powershell
$deps = & .\tools\Bootstrap.ps1 -PinnedSdk -Offline
$env:DOTNET_ROOT = $deps.DotnetRoot
$core = "tests\LovisPlayer.Tests\bin\Release\net10.0-windows\LovisPlayer.Tests.dll"
$ui = "tests\LovisPlayer.UiTests\bin\Release\net10.0-windows\LovisPlayer.UiTests.dll"
& $deps.Dotnet $core --translation
& $deps.Dotnet $core --caption-audio
& $deps.Dotnet $ui --translation
& $deps.Dotnet $ui --caption-checks
& $deps.Dotnet $ui --speech-settings
& $deps.Dotnet $ui --cache-settings
& $deps.Dotnet $ui --source-threads
& $deps.Dotnet $ui --pikpak
```

核心 PikPak 回调用例包含在 `-Test` 中。真实模型识别可使用[本地合成语音样片](LiveCaptions.md#用真实模型验证)。翻译和网盘实现分别见[播放说明](Playback.md#ai-字幕翻译)和[PikPak 接入说明](Sources.md#pikpak)。

## 一次生成安装包、ZIP 和源码

另需 Python 3.10 或更高版本，命令名为 `python`。

```powershell
.\tools\Release.ps1
```

首次运行会下载 [Inno Setup 7](https://jrsoftware.org/inno-setup/downloads)，校验 SHA-256 与发布者签名，以便携模式放在 `.artifacts\inno`。已有编译器可传 `-Iscc "C:\Program Files\Inno Setup 7\ISCC.exe"`。

脚本运行离线测试和成品自检，用同一份文件生成两个程序包。结果保存在 `dist\LovisPlayer-版本号-release`。重复执行时另建带时间的目录，保留旧包。脚本不创建标签或上传文件。常规发布只需上传以下四个附件。

- `*-Setup-x64.exe`　当前用户安装程序，支持覆盖升级和卸载。
- `*-win-x64.zip`　免安装版，完整解压后运行。
- `*-source.zip`　应用源码、项目资源、测试、文档和安装脚本。
- `SHA256SUMS.txt`　以上三个包的 SHA-256。`#` 注释另列内核源码的固定链接和 SHA-256。

每版 libmpv 的源码只上传一次。沿用当前内核时，脚本通过 GitHub 的只读接口核对 [v0.5.10 所附源码归档](https://github.com/ByLovis/LovisPlayer/releases/download/v0.5.10/libmpv-source-20261204.tar.xz)的下载地址、上传状态和 SHA-256。核对通过后跳过下载和复制。[首次发布新内核](Dependencies.md#发布-libmpv-源码)时，请将源码归档作为第五个附件一同上传。

构建依赖齐备后可加 `-Offline` 禁止联网。此时脚本只在清单中引用内核源码，无法为新内核准备首次发布的归档。若采用离线打包，发布前请联网运行 `python .\tools\libmpv_source.py --check-remote` 核对远端归档。

可运行 `python .\tools\Verify-Release.py --folder "输出目录" --installer --core-source` 复查本地文件。`--core-source` 核对清单中的源码链接和 SHA-256。若目录中有随版发布的内核源码归档，则直接校验该文件，兼容旧版清单。加 `--installed "安装目录"`，逐个核对安装文件与 ZIP。可选的[离线样片](Samples.md)另行打包。

## 发布前

- 在更新日志和 GitHub Release 正文中为社区贡献注明原作者的 GitHub 用户名和对应的 PR 链接，首次贡献时补上 README 末尾的头像。
- 核对发布目录中的 `runtimes\win-x64` 与 `runtimes\vulkan\win-x64`。两者都需随安装版和免安装版分发。不要打包个人模型、翻译密钥、网盘凭据或缓存。
- PikPak 使用公共客户端与 PKCE，回调为 `http://127.0.0.1:17896/callback`。自行分发派生应用时，请使用自己的客户端注册信息，同步更新测试夹具，并保持只读授权范围。
- 将发布目录中的附件上传到该版发布页。把脚本输出的 Markdown 粘贴到发布正文的下载区域，保留内核源码的固定链接和 SHA-256。
- 默认不签名。已有可信代码签名证书并将 Windows SDK 的 `signtool.exe` 放入 PATH 后，可传 `-SigningThumbprint` 指定当前用户证书存储中的证书指纹。签名使用时间戳服务，需要网络。不要把证书私钥提交到仓库。
- 在普通用户环境检查首装、打开媒体、覆盖升级、卸载和新版 ZIP 续用原有设置。不要将真实用户配置打包。
- 正式版本标签写成 `v主版本.次版本.修订号`，与 `Directory.Build.props` 一致。内置更新检查读取 [GitHub 最新正式版](https://docs.github.com/en/rest/releases/releases#get-the-latest-release)的标签。仅推送标签、保存草稿或发布预览版不会触发正式版提示。

## 工程

[Core](../src/LovisPlayer.Core) 管理媒体源与协议，[Playback](../src/LovisPlayer.Playback) 调用 libmpv，[Desktop](../src/LovisPlayer.Desktop) 负责 WPF 界面。应用界面和播放队列独立实现，部分功能设计参考 [SenPlayer](https://www.senmuse.com/)。
