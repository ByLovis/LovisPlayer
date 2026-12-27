# 构建 LovisPlayer

需要 Windows x64 和 PowerShell 5.1 或 7。在仓库根目录执行下列命令。首次还原需要网络，解压内核需要支持 7z 的系统 tar 或 [7-Zip](https://www.7-zip.org/)。

## 构建和测试

```powershell
.\tools\Build.ps1 -PinnedSdk -Test -Publish
```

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

## 一次生成安装包、ZIP 和源码

另需 Python 3.10 或更高版本，命令名为 `python`。

```powershell
.\tools\Release.ps1
```

首次运行会下载 [Inno Setup 7](https://jrsoftware.org/inno-setup/downloads)，校验 SHA-256 与发布者签名，以便携模式放在 `.artifacts\inno`。已有编译器可传 `-Iscc "C:\Program Files\Inno Setup 7\ISCC.exe"`。发布脚本还会下载并校验约 1 GiB 的[内核源码归档](Dependencies.md)，中断后可重新执行以续传。缓存齐备后可加 `-Offline`。

脚本运行离线测试和成品自检，用同一份文件生成两个程序包。结果保存在 `dist\LovisPlayer-版本号-release`。重复执行时另建带时间的目录，保留旧包。脚本不创建标签或上传文件。

- `*-Setup-x64.exe`　当前用户安装程序，支持覆盖升级和卸载。
- `*-win-x64.zip`　免安装版，完整解压后运行。
- `*-source.zip`　应用源码、项目资源、测试、文档和安装脚本。
- `libmpv-source-20261204.tar.xz`　内核、依赖源码、补丁和构建脚本。
- `SHA256SUMS.txt`　以上四份文件的 SHA-256。

可再次运行 `python .\tools\Verify-Release.py --folder "输出目录" --installer --core-source`。加 `--installed "安装目录"`，逐个核对安装文件与 ZIP。可选的[离线样片](Samples.md)另行打包。

## 发布前

- 将上述五份文件放在同一发布页。更换内核时，同步更新[第三方声明](../THIRD-PARTY-NOTICES.md)、对应源码、构建脚本和哈希。
- 默认不签名。已有可信代码签名证书并将 Windows SDK 的 `signtool.exe` 放入 PATH 后，可传 `-SigningThumbprint` 指定当前用户证书存储中的证书指纹。签名使用时间戳服务，需要网络。不要把证书私钥提交到仓库。
- 在普通用户环境检查首装、打开媒体、覆盖升级、卸载和新版 ZIP 续用原有设置。不要将真实用户配置打包。
- 正式版本标签写成 `v主版本.次版本.修订号`，与 `Directory.Build.props` 一致。内置更新检查读取 [GitHub 最新正式版](https://docs.github.com/en/rest/releases/releases#get-the-latest-release)的标签。仅推送标签、保存草稿或发布预览版不会触发正式版提示。

## 工程

[Core](../src/LovisPlayer.Core) 管理媒体源与协议，[Playback](../src/LovisPlayer.Playback) 调用 libmpv，[Desktop](../src/LovisPlayer.Desktop) 负责 WPF 界面。应用界面和播放队列独立实现，部分功能设计参考 [SenPlayer](https://www.senmuse.com/)。
