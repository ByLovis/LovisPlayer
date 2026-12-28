# LovisPlayer 第三方组件与许可

LovisPlayer 自有代码由 ByLovis 按 [GNU GPL 第 3 版或更高版本](LICENSE) 授权。Copyright © 2026 ByLovis。下列第三方组件保留各自的版权和许可。安装版和免安装版使用相同的程序文件。

Windows 安装程序由 [Inno Setup](https://jrsoftware.org/inno-setup) 生成。Inno Setup © 1997–2026 Jordan Russell，部分代码 © 2000–2026 Martijn Laan。参见[工具许可](licenses/Inno-Setup-LICENSE.txt)。

## 播放内核

随包的 `libmpv-2.dll` 取自 shinchiro 的 [20261204 版](https://github.com/shinchiro/mpv-winbuild-cmake/releases/tag/20261204)。[原始开发包](https://github.com/shinchiro/mpv-winbuild-cmake/releases/download/20261204/mpv-dev-x86_64-20261204-git-97f1d50712.7z)与[构建脚本使用的镜像](https://github.com/getmydia/media_kit_hdr/releases/download/libmpv-source-20261204/mpv-dev-x86_64-20261204-git-97f1d50712.7z)哈希相同。LovisPlayer 未修改 DLL。

- [下载内核源码、补丁和构建脚本](https://github.com/ByLovis/LovisPlayer/releases/download/v0.5.10/libmpv-source-20261204.tar.xz)，由 [getmydia/media_kit_hdr](https://github.com/getmydia/media_kit_hdr/releases/tag/libmpv-source-20261204) 汇集。解压后先读 `README`，按说明运行 `prepare.sh`，再参照 `recipe/README.md` 构建。保留归档中的依赖版本，跳过 `ninja update`。
- [依赖版本表](licenses/libmpv-REVISIONS.txt)来自归档中的 `REVISIONS.tsv`。87 项中，63 项见构建日志，7 项由构建脚本指定，16 项根据分支记录推定，curl 根据二进制版本信息和构建时间推定。未独立重编内核或验证逐字节复现。
- [版权与许可汇编](licenses/libmpv-NOTICES.txt)收录归档中的组件和随附依赖声明，包含构建工具和其他平台的源文件。具体编译选项见[上游构建任务](https://github.com/shinchiro/mpv-winbuild-cmake/actions/runs/47232390722)和[对应构建脚本](https://github.com/shinchiro/mpv-winbuild-cmake/tree/75033c1e5b207aee88d0c44a5839331ba64dfb5d/packages)。

| 文件 | SHA-256 |
| --- | --- |
| `mpv-dev-x86_64-20261204-git-97f1d50712.7z` | `eab23d8f7ccdc68e09c12372338a23fee8e279e6f74ddccc5b449cf2919ad201` |
| `libmpv-2.dll` | `c9df787df3da482524d5156819b5dbd348fc7daa9b93f2d35f5dad234b1eb1ea` |
| `libmpv-source-20261204.tar.xz` | `9822f7d95a0932607ec54bd05166b1d8519742c3e1699c7ef713cfd826f27ebc` |

### 主要组件

- **mpv v0.42.0-248-g97f1d5071**　版权归 mpv、MPlayer 和 mplayer2 的贡献者所有。见[上游版本](https://github.com/mpv-player/mpv/tree/97f1d50712d2f1256a6a99a5031a91ba9804e65b)、[版权说明](licenses/mpv-Copyright.txt)、[GPL v2](licenses/mpv-LICENSE.GPL.txt) 和 [LGPL v2.1](licenses/mpv-LICENSE.LGPL.txt)。
- **FFmpeg N-129488-g2c28a8c9a**　[上游构建](https://github.com/shinchiro/mpv-winbuild-cmake/blob/75033c1e5b207aee88d0c44a5839331ba64dfb5d/packages/ffmpeg.cmake)启用了 `--enable-gpl` 和 `--enable-version3`。见[上游版本](https://github.com/FFmpeg/FFmpeg/tree/2c28a8c9aae2e2fbcea959c7102922808a835b01)、[许可说明](licenses/FFmpeg-LICENSE.md)、[GPL v3](licenses/FFmpeg-COPYING.GPLv3.txt) 和 [LGPL v3](licenses/FFmpeg-COPYING.LGPLv3.txt)。
- **libplacebo v7.403.0**　版本字符串为 `v7.387.0-208-g40a885d-dirty`。[构建脚本](https://github.com/shinchiro/mpv-winbuild-cmake/blob/75033c1e5b207aee88d0c44a5839331ba64dfb5d/packages/libplacebo.cmake)会将 glad 与 fast_float 目录替换为独立源目录的符号链接。见[基准提交](https://github.com/haasn/libplacebo/tree/40a885d63faf387477bddc62f2a147939eea9d3d)和[许可](licenses/libplacebo-LICENSE.txt)。
- **字幕与排版**　[libass](licenses/libass-COPYING.txt) · [FriBidi](licenses/FriBidi-COPYING.txt) · [HarfBuzz](licenses/HarfBuzz-COPYING.txt) · [Unicode](licenses/HarfBuzz-Unicode.txt) · [subrandr](licenses/subrandr-LICENSE.txt)
- **图像与网络**　[libjpeg-turbo](licenses/libjpeg-turbo/LICENSE.md) · [IJG](licenses/libjpeg-turbo/README.ijg) · [OpenSSL](licenses/OpenSSL-LICENSE.txt)

This software is based in part on the work of the Independent JPEG Group.

Portions of this software are copyright © 2026 The FreeType Project (www.freetype.org). All rights reserved.

## Vulkan Loader 1.4.370.0

`vulkan-1.dll` 是播放内核的依赖。它来自 [LunarG 的 x64 运行时组件](https://sdk.lunarg.com/sdk/download/1.4.370.0/windows/VulkanRT-X64-1.4.370.0-Components.zip)，放在程序目录，不安装系统组件。SHA-256 为 `9498883131ff5cf0519700bdcda52713c917b2355cc277af8fade5fd2fe45969`。版权归 The Khronos Group Inc.、LunarG, Inc.、Valve Corporation 及其他贡献者所有。见[加载器源码](https://github.com/KhronosGroup/Vulkan-Loader/tree/664d675319b3b59671709f9af46563ac65a51e6b)、[运行时声明](licenses/VulkanRT-License.txt)和[加载器许可](licenses/Vulkan-Loader-LICENSE.txt)。

## 本地实时字幕

- [Whisper.net 1.9.6](https://github.com/sandrohanea/whisper.net) 及其 Windows x64 CPU、Vulkan 运行库，见 [Whisper.net 许可](licenses/whisper-net-license.txt) 和 [whisper.cpp / GGML 许可](licenses/whisper-license.txt)。
- [Microsoft.Extensions.AI.Abstractions 11.1.0](https://www.nuget.org/packages/Microsoft.Extensions.AI.Abstractions/11.1.0) 为绑定库的依赖，见 [Microsoft Extensions 许可](licenses/microsoft-extensions-license.txt)。
- 随播放器嵌入的 [Silero VAD 6.2.0 GGML 文件](https://huggingface.co/ggml-org/whisper-vad/tree/9ffd54a1e1ee413ddf265af9913beaf518d1639b) 来自 ggml-org，见 [Silero 许可](licenses/silero-license.txt)。SHA-256 为 `2aa269b785eeb53a82983a20501ddf7c1d9c48e33ab63a41391ac6c9f7fb6987`。
- [Whisper 多语言模型](https://huggingface.co/ggerganov/whisper.cpp/tree/5359861c739e955e79d9a303bcbc70fb988958b1) 由用户按需下载或导入，不含在源码包和便携包内，见 [OpenAI Whisper 许可](licenses/openai-license.txt)。

## Microsoft .NET 10.0.16

以下条目适用于随包携带 .NET 运行时的 win-x64 自包含构建。两个 Microsoft 运行时包的元数据都标注 MIT，并指向同一个[上游源码提交](https://github.com/dotnet/dotnet/tree/70751fcf866e05a69b085a8d9e233b5da81aef80)。构建用 SDK 与运行时包分开管理。

| 运行时包 | 随附材料 |
| --- | --- |
| [Microsoft.NETCore.App.Runtime.win-x64 10.0.16](https://www.nuget.org/packages/Microsoft.NETCore.App.Runtime.win-x64/10.0.16) | 包内 [LICENSE.TXT](licenses/DotNet-Runtime-LICENSE.txt) 和 [THIRD-PARTY-NOTICES.TXT](licenses/DotNet-Runtime-THIRD-PARTY-NOTICES.txt) |
| [Microsoft.WindowsDesktop.App.Runtime.win-x64 10.0.16](https://www.nuget.org/packages/Microsoft.WindowsDesktop.App.Runtime.win-x64/10.0.16) | 包内 [LICENSE](licenses/DotNet-WindowsDesktop-LICENSE.txt)，以及该源码提交的 [WPF 第三方声明](licenses/DotNet-WPF-THIRD-PARTY-NOTICES.txt) 和 [Windows Forms 第三方声明](licenses/DotNet-WinForms-THIRD-PARTY-NOTICES.txt) |

Windows Desktop 包中没有单独列出第三方声明，补充文本取自 [WPF](https://github.com/dotnet/dotnet/blob/70751fcf866e05a69b085a8d9e233b5da81aef80/src/wpf/THIRD-PARTY-NOTICES.TXT) 和 [Windows Forms](https://github.com/dotnet/dotnet/blob/70751fcf866e05a69b085a8d9e233b5da81aef80/src/winforms/THIRD-PARTY-NOTICES.TXT) 的官方源码目录。
