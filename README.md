# LovisPlayer

Windows 上的 Emby 客户端和本地播放器，基于 [mpv](https://mpv.io/) 和 WPF。支持网盘播放、双语字幕和本地语音识别。

**Windows x64 · [0.5.10](https://github.com/ByLovis/LovisPlayer/releases/tag/v0.5.10)**　[下载安装版](https://github.com/ByLovis/LovisPlayer/releases/download/v0.5.10/LovisPlayer-0.5.10-Setup-x64.exe) · [下载免安装版](https://github.com/ByLovis/LovisPlayer/releases/download/v0.5.10/LovisPlayer-0.5.10-win-x64.zip) · [校验文件](https://github.com/ByLovis/LovisPlayer/releases/download/v0.5.10/SHA256SUMS.txt)

[使用指南](docs/Guide.md) · [界面预览](docs/Screenshots.md) · [更新记录](CHANGELOG.md) · [反馈问题](https://github.com/ByLovis/LovisPlayer/issues)

![Emby 媒体库首页，显示影片推荐和继续观看列表](docs/images/library.png)

## 开始使用

安装版从开始菜单启动。免安装版请完整解压，再打开 `LovisPlayer.exe`。两者都自带播放内核和 .NET 运行时，共用设置和播放记录。

- **本地文件**　直接拖入视频，或按 `Ctrl + O` 选择文件，无需登录。
- **视频和直播链接**　按 `Ctrl + U` 或 `Ctrl + L` 粘贴直链。默认不保存链接。
- **Emby**　点击首页的「连接 Emby」，填写服务器地址和账号。支持同步进度、按季选集、跳过片头片尾和预载下一集。
- **网盘与共享**　在「媒体源」连接 [PikPak](docs/Sources.md#pikpak)、WebDAV、OpenList / AList 或 Windows 共享。PikPak 通过浏览器只读授权，可看图、播放视频和加载同名字幕。

## 字幕与翻译

**已有文字字幕**　在「设置 → 音轨与字幕 → 配置翻译」添加兼容 OpenAI 的服务。播放时选中字幕轨，打开「AI 字幕翻译」，译文在上，原文在下。

**没有字幕**　在「字幕 → 实时字幕」下载或导入 Whisper 模型，识别当前音轨。语音识别在本机完成，支持 CPU 和 Vulkan。需要译文时，再打开「AI 翻译识别字幕」。

翻译会把文字发给你配置的服务。暂停时仍可能继续翻译已缓冲的对白并产生费用。[翻译设置](docs/Guide.md#ai-字幕翻译) · [实时字幕](docs/Guide.md#实时字幕) · [隐私说明](PRIVACY.md)

![双语字幕和播放时的字幕设置](docs/images/ai-translation-player.png)

## 播放

- 支持硬件解码、HDR 输出、HDR 转 SDR，以及未加密的蓝光和 DVD 原盘。
- 可同时显示两条字幕，分别调整位置。支持合并多个 `danmu_api` 来源的弹幕并去重。
- 点击图钉切换到置顶小窗，拖动边角等比缩放，按 `Esc` 恢复。
- 可为不同[媒体源设置播放线程数](docs/Sources.md#播放线程数)，在「设置 → 播放」调整[网络缓存](docs/Guide.md#网络视频缓存)。播放时按 `I` 查看解码器、画面输出和预读量。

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
