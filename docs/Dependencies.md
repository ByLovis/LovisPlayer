# 准备构建依赖

[引导脚本](../tools/Bootstrap.ps1) 面向 Windows x64，可用 Windows PowerShell 5.1 或 PowerShell 7。它会检查 .NET 10 SDK 、libmpv 和 Vulkan 加载器。缺少依赖时会优先读取缓存，必要时下载固定版本。无需管理员权限，不写注册表、不安装系统组件，也不更改 PATH。仅运行已发布的程序不需要执行本脚本。

在项目根目录执行以下命令检查环境并准备依赖。

~~~powershell
$deps = & .\tools\Bootstrap.ps1
$deps
& $deps.Dotnet --version
~~~

成功后返回一个对象。`Dotnet` 是选定的 `dotnet.exe` 绝对路径，`DotnetRoot` 是其所在目录，`SdkVersion` 是选定 SDK 版本，`Mpv` 和 `Vulkan` 是两个原生库的绝对路径。构建脚本可使用 `& $deps.Dotnet build .\LovisPlayer.slnx -c Release`。如需设置 `DOTNET_ROOT`，请在构建进程中使用 `$deps.DotnetRoot`。

## 选项

| 参数 | 用途 |
| --- | --- |
| `-Offline` | 禁止引导脚本联网。缺少缓存时报告预期路径和下载来源。此选项的范围只覆盖引导步骤，后续 NuGet 还原另行处理。 |
| `-PinnedSdk` | 要求 SDK 为 10.0.405，适合复现开发环境。 |
| `-CacheDirectory <路径>` | 指定下载缓存目录，默认位于仓库的 `.artifacts\download`。相对路径从命令调用时的目录计算。 |
| `-SevenZip <路径>` | 指定已有的 7-Zip 命令行程序，例如 `C:\Program Files\7-Zip\7z.exe`。 |

默认先找 `.artifacts\dotnet`，再检查 `DOTNET_ROOT_X64`、`DOTNET_ROOT`、PATH 中的 `dotnet.exe` 及系统 SDK 目录。选择规则与 [global.json](../global.json) 一致，优先使用每个目录中最新的稳定版 10.0 SDK，最低为 10.0.100。引导脚本会检查 x64 主程序、MSBuild、WPF 构建目标和引用程序集。使用已有 SDK 的前提是信任该安装来源。找不到合适 SDK 时才在 `.artifacts\dotnet` 解压固定版本。

libmpv 的目标为 `native\win-x64\libmpv-2.dll`。脚本优先尝试能读取 7z 的 Windows tar，然后查找 7-Zip。若系统工具不支持该格式，可提供已安装的 [7-Zip](https://www.7-zip.org/) 路径。指定 `-SevenZip` 时直接使用该工具。脚本另从 LunarG 的组件包中提取同目录的 `vulkan-1.dll`，无需安装 mpv 或 Vulkan SDK。

## 离线准备和校验

将以下三个文件放入同一目录。脚本识别表中的缓存名，也识别下载链接原本的文件名。下载与缓存读取均会校验完整哈希，解压后还会单独校验 DLL。已具备可用的 SDK 和正确的 DLL 时，无需保留压缩包。

| 缓存名 | 固定来源 | 校验算法 |
| --- | --- | --- |
| `sdk.zip` | [Microsoft .NET SDK 10.0.405 Windows x64](https://builds.dotnet.microsoft.com/dotnet/Sdk/10.0.405/dotnet-sdk-10.0.405-win-x64.zip) · [官方版本元数据](https://builds.dotnet.microsoft.com/dotnet/release-metadata/10.0/releases.json) | SHA-512 |
| `mpv-dev-20261204.7z` | [shinchiro 20261204 开发包的镜像](https://github.com/getmydia/media_kit_hdr/releases/download/libmpv-source-20261204/mpv-dev-x86_64-20261204-git-97f1d50712.7z) · [原始发布页](https://github.com/shinchiro/mpv-winbuild-cmake/releases/tag/20261204) | SHA-256 |
| `VulkanRT-1.4.370.0.zip` | [LunarG Vulkan Runtime x64](https://sdk.lunarg.com/sdk/download/1.4.370.0/windows/VulkanRT-X64-1.4.370.0-Components.zip) | SHA-256 |

~~~powershell
$deps = & .\tools\Bootstrap.ps1 -Offline -PinnedSdk -CacheDirectory 'D:\LovisCache'
Get-FileHash 'D:\LovisCache\sdk.zip' -Algorithm SHA512
Get-FileHash 'D:\LovisCache\mpv-dev-20261204.7z', 'D:\LovisCache\VulkanRT-1.4.370.0.zip', $deps.Mpv, $deps.Vulkan -Algorithm SHA256
~~~

| 文件 | 预期摘要 |
| --- | --- |
| `sdk.zip` | `0F6F74B00A3A610520F722AE54EF00FDD5039DF797EAE23F42ED705A0D7D156759CA4AEDBF888F5039D60D75E9A547E330E03E3F73A567A06C519FB09237C282` |
| `mpv-dev-20261204.7z` | `EAB23D8F7CCDC68E09C12372338A23FEE8E279E6F74DDCCC5B449CF2919AD201` |
| `libmpv-2.dll` | `C9DF787DF3DA482524D5156819B5DBD348FC7DAA9B93F2D35F5DAD234B1EB1EA` |
| `VulkanRT-1.4.370.0.zip` | `C6DA9E9A9CD77302E93FA4D1C5E1BBE7587ABAD80108D5DBEBEBE0D9EE9DD82F` |
| `vulkan-1.dll` | `9498883131FF5CF0519700BDCDA52713C917B2355CC277AF8FADE5FD2FE45969` |

## 制作安装包

仅在生成安装包时需要 [Inno Setup 7](https://jrsoftware.org/inno-setup/downloads)。[准备脚本](../tools/Get-InnoSetup.ps1)使用 [7.1.1 x64](https://github.com/jrsoftware/issrc/releases/tag/is-7_1_1)，下载文件的 SHA-256 为 `8a5a6711c3766a6e5fb74f280ba0e3551e719ce94538d901fdbd1f8f9920b3f0`。校验通过后以便携模式放在 `.artifacts\inno`。

## 发布 libmpv 源码

当前内核的[源码、依赖、补丁和构建脚本](https://github.com/ByLovis/LovisPlayer/releases/download/v0.5.10/libmpv-source-20261204.tar.xz)已随 `v0.5.10` 发布，来自[上游归档](https://github.com/getmydia/media_kit_hdr/releases/download/libmpv-source-20261204/libmpv-source-20261204.tar.xz)。SHA-256 为 `9822f7d95a0932607ec54bd05166b1d8519742c3e1699c7ef713cfd826f27ebc`。普通编译、播放和沿用该内核的常规发布都无需下载这份约 1 GiB 的归档。

仅升级应用时，保留 `tools/libmpv_source.py` 中的 `SOURCE_TAG` 和[第三方声明](../THIRD-PARTY-NOTICES.md)中的源码链接。更换内核时按以下步骤更新。

1. 更新 `tools/Bootstrap.ps1` 中的开发包来源、版本和哈希，以及解压后的 DLL 哈希。确认新归档与该 DLL 对应。
2. 在 `tools/libmpv_source.py` 中把 `SOURCE_TAG` 设为首次采用新内核的应用版本标签（含 `v` 前缀），并更新归档名 `ARCHIVE` 和摘要 `SHA256`。同步更新第三方声明、本页和相关发布资料中的来源、固定下载链接和哈希。
3. 联网运行 `.\tools\Release.ps1`。只有 `SOURCE_TAG` 与当前项目版本对应，且 GitHub 查询该标签的发布页返回 HTTP 404 时，脚本才会从 `.artifacts\download` 复用缓存或下载源码，校验 SHA-256 后将归档放入发布目录。已有发布页但附件缺失、状态异常或摘要不符时，先核查该发布页和归档。
4. 将源码归档和其余四个附件一起上传到 `SOURCE_TAG` 对应的发布页。发布后可用 `python .\tools\libmpv_source.py --check-remote` 核对远端附件。后续版本保留该发布页和归档，直接复用固定链接。

## 失败时如何恢复

- **摘要不符**。脚本停止并保留已有文件。核对报错中的文件路径和来源，先把异常文件移出缓存或目标目录，再从表中固定来源重新获取。
- **本地 SDK 目录已存在**。脚本不会覆盖既有目录。若解压中断，`.artifacts\dotnet\.lovis-setup.pending` 会保留，后续引导将跳过这个未完成的 SDK。确认没有其他构建正在使用后，先将该目录移到单独位置，再重新运行。
- **解压失败**。检查磁盘可用空间、路径长度和目录写权限。旧版 Windows 上可用 `-SevenZip` 指向本机 `7z.exe`。SDK ZIP 解压使用 .NET 自带的压缩库。
