# LovisPlayer

Windows 上的 Emby 客户端和本地播放器，基于 [mpv](https://mpv.io/) 和 WPF。

[下载 Windows 版](https://github.com/ByLovis/LovisPlayer/releases/latest) · [使用指南](docs/Guide.md) · [界面预览](docs/Screenshots.md) · [更新记录](CHANGELOG.md)

![LovisPlayer 的 Emby 首页，显示影片推荐和继续观看列表](docs/images/library.png)

## 开始使用

[已发布的 0.5.8](https://github.com/ByLovis/LovisPlayer/releases/tag/v0.5.8) 提供安装版和免安装版，均适用于 Windows x64，自带播放内核和 .NET 运行时。

- **安装版**　运行 `*-Setup-x64.exe`，安装后从开始菜单启动。
- **免安装版**　完整解压 `*-win-x64.zip`，双击 `LovisPlayer.exe`。

把视频拖进窗口即可播放，无需登录。按 `Ctrl + O` 打开文件。点击顶栏的链接图标，或按 `Ctrl + U` / `Ctrl + L` 输入视频或直播直链。使用 Emby 时，在首页选择「连接 Emby」，填入自己的服务器地址和账号。

## 播放与媒体库

- **追剧**　同步 Emby 观看进度，按季选集，跳过片头片尾。连播时可以提前加载下一集。
- **字幕与弹幕**　同时显示两条字幕，分别调整位置。支持多个 `danmu_api` 来源，可合并弹幕并去重。
- **画面**　支持硬件解码、HDR 输出和 HDR 转 SDR。播放时按 `I` 查看解码器和实际输出。
- **小窗**　点击右上角的图钉，视频就会置顶。拖动边角可按原比例缩放，按 `Esc` 恢复。
- **媒体源**　支持 WebDAV、OpenList、AList、Windows 共享，以及未加密的蓝光和 DVD 原盘。

![播放界面，底部可切换音轨、字幕和播放队列](docs/images/video-glass.png)

## 0.5.9 开发版

以下功能已合入源码，尚未发布。要提前试用，请按下方说明构建。

- **[AI 字幕翻译](docs/Guide.md#ai-字幕翻译)**　在「设置 → 音轨与字幕 → 配置翻译」填写兼容 OpenAI 的接口，获取模型列表或手动输入模型名。播放时选中文字字幕，开启翻译后优先处理当前对白，分批显示上方译文和下方原文。默认同时请求 3 批，可调为 1–6 批。服务商会收到字幕文字，可能按量收费。
- **[实时字幕](docs/Guide.md#实时字幕)**　影片没有字幕时，打开「字幕 → 实时字幕」，下载或导入模型。whisper.cpp 在本机转写当前音轨，支持 CPU 和 Vulkan。还可按片开启「AI 翻译识别字幕」，将识别文字发给配置的翻译服务，选择双语显示或仅显示译文。
- **[PikPak](docs/Sources.md#pikpak)**　在「媒体源」选择「连接 PikPak」，通过系统浏览器完成官方授权。可以只读浏览个人网盘、查看图片、预览和播放视频。

[双语字幕预览](docs/images/ai-subtitles.png) · [配置翻译](docs/images/ai-translation-settings.png) · [播放时管理翻译](docs/images/ai-translation-player.png) · [PikPak 目录示例](docs/images/pikpak-folder.png)

双语预览使用模拟翻译接口和原创全景短片，字幕由播放器实际渲染。

## 从源码构建

在 Windows x64 上打开 PowerShell，进入项目目录。

```powershell
.\tools\Build.ps1 -PinnedSdk -Test -Publish
```

首次构建需要联网。生成的程序和压缩包在 `dist` 目录。详见[构建说明](docs/Building.md)。

## 许可

LovisPlayer 自有代码采用 [GPL-3.0-or-later](LICENSE)。第三方组件遵循[各自的许可](THIRD-PARTY-NOTICES.md)。

[隐私说明](PRIVACY.md) · [服务条款](TERMS.md) · [参与开发](CONTRIBUTING.md) · [报告安全问题](SECURITY.md)

友情链接　[LINUX DO](https://linux.do/)

© 2026 ByLovis
