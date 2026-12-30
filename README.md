<h1 align="center">
  <img src="src/LovisPlayer.Desktop/Assets/LovisPlayer.ico" width="96" height="96" alt=""><br>
  LovisPlayer
</h1>

<div align="center">

适用于 Windows x64 的媒体播放器，支持本地文件、网络直链、网盘、Emby 和飞牛影视

[v0.5.13](https://github.com/ByLovis/LovisPlayer/releases/tag/v0.5.13) · **[安装版 EXE](https://github.com/ByLovis/LovisPlayer/releases/download/v0.5.13/LovisPlayer-0.5.13-Setup-x64.exe)** · **[免安装 ZIP](https://github.com/ByLovis/LovisPlayer/releases/download/v0.5.13/LovisPlayer-0.5.13-win-x64.zip)** · [SHA-256](https://github.com/ByLovis/LovisPlayer/releases/download/v0.5.13/SHA256SUMS.txt)

[使用指南](docs/Guide.md) · [界面预览](docs/Screenshots.md) · [更新日志](CHANGELOG.md) · [反馈问题](https://github.com/ByLovis/LovisPlayer/issues)

</div>

![LovisPlayer 的 Emby 媒体库首页，展示影片推荐和继续观看列表](docs/images/library.png)

## 开始使用

安装版从开始菜单启动。免安装版请完整解压，再打开 `LovisPlayer.exe`。两种版本都自带播放内核和 .NET 运行时，共用设置和播放记录。

| 来源 | 打开方式 |
| --- | --- |
| 本地 | 把文件拖到窗口，或按 `Ctrl + O` 选择文件，无需登录。 |
| Emby | 在首页点「连接 Emby」。可同步进度、按季选集、跳过片头片尾、预载下一集。 |
| 飞牛影视 | 在「媒体源」添加[局域网内的飞牛影视](docs/Guide.md#局域网连接飞牛影视实验性)，支持原文件播放、分季选集和进度同步。实验性功能。 |
| 网盘 | 在「媒体源」连接 [PikPak](docs/Sources.md#pikpak)（只读）、WebDAV、OpenList / AList 或 Windows 共享。 |
| 网络直链 | 按 `Ctrl + U` 或 `Ctrl + L`，粘贴视频、直播或网盘文件的直链。默认不记入历史。 |

## 字幕与翻译

**已有文字字幕**　在「设置 → 音轨与字幕」里[配置翻译服务](docs/Guide.md#ai-字幕翻译)。支持 OpenAI 兼容的 Chat Completions 接口，可选本机、局域网或云端服务。播放时选中字幕轨，打开「AI 字幕翻译」。译文在上，原文在下。

**没有字幕**　在「字幕 → [实时字幕](docs/Guide.md#实时字幕)」下载或导入 Whisper 模型，识别可预读的内置音轨。语音识别在本机完成，支持 CPU 和 Vulkan。需要译文时，再打开「AI 翻译识别字幕」。

开启翻译后，字幕文字会发给你配置的服务。暂停时仍可能翻译已缓冲的对白并产生费用。[隐私说明](PRIVACY.md)

![《潮汐以外》的双语字幕示例，中文译文「信号是从山那边传来的。」位于英文原文上方，右侧为字幕设置](docs/images/ai-translation-player.png)

## 播放与控制

- **画面**　支持硬件解码、[HDR 输出](docs/Guide.md#windows-hdr)和 HDR 转 SDR，可播放未加密的蓝光和 DVD 原盘。
- 在 Emby 详情页手动切换[播放版本](docs/Playback.md#选择版本音轨和字幕)后，播放器会记住这部电影或整部剧的选择，连播下一集时优先匹配。
- **字幕与弹幕**　两条字幕可同时显示、分别调节位置。多个 `danmu_api` 来源的弹幕可合并去重。
- **置顶小窗**　点击右上角的图钉，拖动边角等比缩放，按 `Esc` 恢复。
- **网络播放**　按来源设置[播放线程数](docs/Sources.md#播放线程数)，在「设置 → 播放」调整[预读缓存](docs/Guide.md#网络视频缓存)。按 `I` 查看解码器、画面输出和预读量。

## 从源码构建

LovisPlayer 基于 [mpv](https://mpv.io/) 和 WPF。在项目目录打开 PowerShell，运行以下命令。

```powershell
.\tools\Build.ps1 -PinnedSdk -Test -Publish
```

首次构建需要联网，生成的程序和压缩包位于 `dist` 目录。详见[构建说明](docs/Building.md)。

## 许可

LovisPlayer 自有代码采用 [GPL-3.0-or-later](LICENSE)。第三方组件遵循[各自的许可](THIRD-PARTY-NOTICES.md)。

[服务条款](TERMS.md) · [参与开发](CONTRIBUTING.md) · [报告安全问题](SECURITY.md)

© 2026 ByLovis　·　友情链接 [LINUX DO](https://linux.do/)

## 贡献者

<a href="https://github.com/ByLovis"><img src="https://avatars.githubusercontent.com/u/187276159?v=4&amp;s=96" width="48" height="48" alt="ByLovis"></a>
<a href="https://github.com/huanjinm"><img src="https://avatars.githubusercontent.com/u/111633673?v=4&amp;s=96" width="48" height="48" alt="huanjinm"></a>

[查看全部贡献者](https://github.com/ByLovis/LovisPlayer/graphs/contributors)
