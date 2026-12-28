# Windows 播放与 HDR

LovisPlayer 面向 Windows x64。播放器把随程序分发的 `libmpv-2.dll` 嵌入原生子窗口，优先使用 `gpu-next` 和 Direct3D 11。可以在播放信息中分别查看片源、实际解码器、渲染目标和 Windows 显示器状态。

播放控制层（HUD）使用独立的透明 WPF 窗口，向播放内核传递可见玻璃的坐标。自动材质在 gpu-next 的输出阶段折射对应位置的画面，保持解码、色彩管理和显示设备选择不变。WPF 不取回视频帧。连续掉帧时，自动材质会暂时停用视频折射。正常播放连续 10 秒没有新增掉帧后再恢复。隐藏控件、选择轻量或不透明材质时撤下视频着色器。实现和兼容条件见[玻璃界面](Glass.md)。

点击图钉进入置顶时，读取解码后的显示比例和旋转角度，临时停用手动拉伸。缺少比例时按内核报告的有效画面计算。首次置顶时，画面按比例适配原普通窗口。拖动四角时固定对角，拖动单边时保留对边并沿另一轴向两侧缩放。松开鼠标后，播放器在本次置顶期间以手调后的窗口为准。换成其他比例时优先在这个范围内适配。若短边不足 48 DIP，临时等比放大以容纳图钉。切回原比例时恢复手调尺寸。置顶时隐藏 HUD 和弹幕，主字幕及第二字幕仍由内核绘制。单击画面立即切换播放状态，移动达到 6 DIP 转为拖动。解除时恢复原有画幅和窗口状态。

## 窗口、全屏和时间显示

主界面和播放器最大化时使用当前显示器的工作区，保留系统任务栏。全屏只覆盖播放器所在的显示器。由最大化进入全屏时，退出后仍是最大化，再按「还原」回到普通窗口。全屏期间移除原来的显示器后，若原位置已完全离开桌面，退出时会把窗口放回可用工作区。

一次切换只提交一个目标矩形，同时处理位置和宽高。先同步原生视频宿主，再重排透明控制层，避免这次重排把旧尺寸写回视频窗口。全屏保持直角，系统恢复窗口和重建窗框时也会核对裁切区域。实现参考 [Windows 的最大化尺寸与位置](https://learn.microsoft.com/en-us/windows/win32/api/winuser/ns-winuser-minmaxinfo)、[WPF 窗框裁切](https://github.com/dotnet/wpf/blob/main/src/Microsoft.DotNet.Wpf/src/PresentationFramework/System/Windows/Shell/WindowChromeWorker.cs#L671-L707) 和 [HwndHost 位置更新](https://github.com/dotnet/wpf/blob/main/src/Microsoft.DotNet.Wpf/src/PresentationFramework/System/Windows/Interop/HwndHost.cs#L505-L544)。

底部时间轴显示当前时间和总时长，悬停或拖动时保留时间预览。快进、快退和续播时左上角不再重复报时。

HUD 与原生视频宿主按物理像素覆盖相同的客户区。窗口边缘保留缩放命中区，不再从四边缩进整个覆盖层。右侧面板悬在进度条上方，时间轴与播放按钮只按窗口尺寸排列。面板内容过长时可在内部滚动。拖动时间轴时打开面板会取消预览并立即显示真实位置。

从其他窗口切回时，首次单击画面恢复焦点。操作按钮和拖动仍然可用。按下和松开都在画面中间且没有移动窗口时，才判断单击播放或暂停。双击全屏采用 Windows 的双击间隔。播放键与空格键立即响应。键盘用户可用 Tab 移动到按钮，再按空格或 Enter 操作。

## 选择版本、音轨和字幕

「设置 → 播放 → 版本选择偏好」提供服务器顺序、高码率优先、低码率优先。默认使用服务器的可用顺序。切换集数时重新获取该集媒体源。详情页主动指定的版本只绑定对应条目。

1. 优先读取 Emby 版本总码率。缺失时按文件字节数乘 8 再除以时长秒数估算，优先使用各版本自身时长。仍缺少依据时参考内封视频轨码率。估值标有「约」。窄窗下可显示为「≈」，Dolby Vision 可缩写为 DV。只有多个可用版本时才显示选择框。
2. 只在可比较的候选版本中排序，相同码率保留原顺序。忽略不能直接使用且没有转码流的版本和无法直接播放的远程 ISO。无可比较码率时回到服务器顺序。偏好不会人为修改带宽上限或要求服务器转码。
3. 若自动匹配的版本已消失或无法协商播放流，播放器可重新请求一次完整的可选列表。若用户手动指定了该版本，会保留选择并提示错误。遇到权限或网络错误时不会为切换版本自动重复请求。

电影、单集和剧集详情支持在播放前选择音频和字幕。剧集顶部显示当前待播集的选项。手选内封轨道会绑定对应的 Emby 媒体版本。播放前指定的轨道、自动模式和「关闭」只影响当前条目，下一集重新读取该集的媒体源和全局偏好。播放中修改轨道后向 Emby 上报实际选择。

选项依赖服务器提供的媒体流信息。外挂音频需要服务器返回可用的交付地址。外挂字幕支持 SRT、ASS、SSA 和 VTT。转码时轨道如何交付由服务器决定，烧录字幕无法在客户端关闭。

在「字幕」面板可独立调整主字幕和第二字幕的位置并恢复默认值。Ctrl + ↑ / ↓ 调主字幕，Ctrl + Shift + ↑ / ↓ 调第二字幕，每步 1%。位置百分比从上向下增加。固定排版的 ASS 主字幕可能不随位置移动，打开「主字幕纯文本模式」会同时移除排版与特效，关闭后恢复。烧录在画面里的文字无法独立移动。

### AI 字幕翻译

从 0.5.9 开发版起，可以通过用户配置的服务翻译文字轨道或实时识别的对白。两项翻译功能分别开启。下面介绍文字轨道的处理方式。

翻译选择绑定当前条目、媒体版本和原始字幕编号。播放前只记录用户的选择，开始播放并确认原轨后才会请求服务。若该轨不可用，不会拿自动选中的其他轨道代替。Emby 播放进度始终使用服务器的原始字幕编号。

外挂字幕读取播放内核已经解析的文字和起止时间。Emby 内封字幕通过媒体库单独取回。普通文件的内封字幕由独立的 libmpv 实例只读取对应字幕流，避免改变正在播放的解码位置。原始时间轴保留在本机。播放时译文使用内存中的 ASS 主轨，原轨作为第二字幕。两条轨道使用相同的窗口边界、缩放和延迟，同时出现的多句台词按时间交集排版。退出翻译时还原先前的主轨、第二字幕和样式。

模型请求按时间顺序分批发送，每批最多 60 句，通常控制在 4,000 个源文本字符内。每批还带最多 16 句前文及其译文、8 句后文和当前台词用到的译名。可选的同剧译名按媒体库、剧集、目标语言和翻译服务隔离。只有确实在同一组原文和译文中出现过的对应词才会保存。服务需要支持 [Chat Completions](https://platform.openai.com/docs/api-reference/chat/create)。使用官方接口及默认模型时，播放器会通过[结构化输出](https://developers.openai.com/api/docs/guides/structured-outputs)约束译文和译名的格式。自定义接口只需在消息正文中返回约定的 JSON。播放器检查编号是否完整、唯一，再按原始次序组装结果。出现不完整响应时会缩小批次重试一次。

本机译文缓存独立于模型名和密钥。外部字幕使用文本和时间轴识别，内封字幕按条目、媒体版本、所选轨道及可用的文件信息区分。完整译文经播放内核接受后才会替换缓存。取消、切集或改变轨道时，过期任务无法给新的播放条目换字幕。

开发验证可分别运行 `LovisPlayer.Tests --translation` 和 `LovisPlayer.UiTests --translation`。后者追加 `--capture <目录>` 可用 FFmpeg 和项目的原创全景图验证双语字幕在不同窗口和缩放下的实际像素位置。两项测试均使用模拟服务。可选的 `LovisPlayer.Tests --translation-live` 只在检测到 `OPENAI_API_KEY` 时向官方接口发送两句示例台词，可能产生费用。

### 实时字幕识别

在播放页选择「字幕 → 实时字幕」。播放器把本机识别的文本绘制在视频上，不占用主字幕或第二字幕轨道。若打开了原字幕，实时字幕会移到画面上方。切换音轨或媒体版本后，请核对所选音轨和面板中的识别状态。

需要翻译时，在该面板开启「AI 翻译识别字幕」。译文跟随原文的时间轴，可选双语或仅译文。翻译服务只接收文字相关数据，未返回时先显示原文。关闭翻译后，本机识别仍可继续。详见[识别与翻译流程](LiveCaptions.md#翻译识别结果)。

- **点播预读**　对支持定位且有内置音轨的影片，独立读取当前音轨，按媒体时间识别。静音时可继续，暂停时能提前处理后续片段。启用识别缓存后，只有本地文件和具备稳定版本信息的 Emby 直连媒体会保存结果。
- **直接识别播放声音**　直播、外挂音轨、转码和多标题媒体等不适合预读的场景，使用 Windows 11 的进程音频回环。请保持有声播放并关闭音频直通。处理范围为本播放器及其子进程，识别结果不写入缓存。

### PikPak 播放与字幕

在「媒体源」完成 PikPak 授权后，从网盘目录选择视频。播放器按需获取临时链接，通过本机环回连接读取媒体，同目录中匹配的外挂字幕可在「字幕」面板选择。签名链接过期时会尝试续接原来的文件版本，无法确认版本一致时需要重新打开。

浏览目录时的自动取帧有单独的流量上限。正常播放、提取整条内封字幕和预读音轨都会额外读盘或产生网络流量。计划翻译时，优先选择同名外挂文字字幕。更多授权和连接说明见[媒体源](Sources.md#pikpak)。

## 预载下一集

「设置 → 播放 → 预载下一集」默认关闭，播放 Emby 剧集时也能按 Q 在队列中调整。预载只针对同一来源、同一剧集的紧邻下一项。自动连播和手动下一集复用相同的缓存。播放至 80% 时按该集的版本偏好协商原始视频，最多预读「读取缓存上限」指定的字节数。短文件完整缓存后，启动无需再次下载视频内容。大文件要求服务器支持 Range，HLS 或转码流沿用原加载流程。

预载优先让当前视频读取数据，不开启第二个解码器，也不产生下一集的播放进度或观看历史。预载期间使用独立的临时文件，保留已完成写入的范围。缓存属于单个播放会话，关闭会话时删除。预载产生的读数与当前集的播放网速分开，按 I 可查看「下一集预载」。若回退到 78% 之前、关闭开关、跳到其他条目或退出，会放弃待用的预载。超过 30 分钟仍未切集时释放预载，以免使用过期链接。

切集时沿用已协商的播放源，继续使用正常的解码、HDR、字幕和进度上报流程。客户端按原始文件偏移读取，衔接处校验字节范围、文件总长和可用的版本标记。服务器限制每次返回大小时，会继续请求缺失的范围。预载失败时仍可按普通方式加载。续播、容器索引或定位需要的字节可能超出缓存范围，起播仍受网络和解码耗时影响。

## 先看三处信息

- **片源**。`PQ (HDR) · BT.2020 · p010` 表示传递函数、原色和解码表面格式。母版峰值、MaxCLL 和 MaxFALL 由 libmpv 提供，单位为 nit。缺失字段可能为零，某些格式的峰值可由内核估算。
- **渲染目标**。`GAMMA2.2 · BT.709 · rgb10a2` 表示画面已映射到 SDR，使用了 10 位 RGB 交换链。仅凭交换链的位深不能判断屏幕是否在 HDR 模式。`d3d11va` 表示实际使用 D3D11 硬解，`d3d11va-copy` 会把解码帧复制回系统内存。
- **显示器**。`DisplayInfo` 指播放窗口所在的显示器。支持 HDR 和已启用 HDR 是两个独立状态。峰值亮度来自 Windows 图形接口，实测亮度仍需仪器验证。可配合[内置 HDR10 测试片](HDR10.md)观察近黑、亮部和颜色。

### 片源角标和网络缓冲

影片开始播放后，右上角的「片源」「音轨」角标显示约 3 秒。它们只标注本次实际选中的源轨格式。暂停、拖动和恢复播放不会重复触发。按 `I` 可随时在「播放信息」查看当前格式、渲染目标和音频输出。

- **视频**优先识别 Dolby Vision 配置或色彩矩阵，其余 PQ 和 HLG 片源分别显示 HDR 和 HDR · HLG。Dolby Vision 文件即使只解出 HDR 基础层，仍会标注「片源 Dolby Vision」。应结合「片源色彩」的解码信号、「输出色彩」的渲染目标及 Windows 显示器状态判断播放路径。若输出已映射到 BT.709 SDR，角标也会保留。确认电视是否进入 Dolby Vision 模式需查看设备的输入信号信息。
- **音频**按所选音轨识别 Dolby Digital、Dolby Digital Plus、Dolby TrueHD 和 DTS 等格式。只有明确的配置标记才会显示 Dolby Atmos 或 DTS:X。播放 Emby 原始码流时，播放器也会参考当前版本中索引、类型和编码都匹配的轨道元数据。服务器转码后只采用实际播放流。角标不代表功放已收到直通信号，也不保证设备已启用对象音频渲染。识别依据见 [mpv 轨道属性](https://github.com/mpv-player/mpv/blob/97f1d50712d2f1256a6a99a5031a91ba9804e65b/player/command.c#L2053-L2088)与 [FFmpeg 音频配置](https://github.com/FFmpeg/FFmpeg/blob/master/libavcodec/profiles.c#L36-L55)。
- **实际音频输出**可在「音频输出」一栏查看。PCM 表示内核已解码音频。只有内核向有效音频设备送出 `spdif-*` 格式，才显示「码流直通」及对应编码。即使已打开直通设置，当前输出也可能是 PCM。确认 Atmos 或 DTS:X 最终由功放接收、解码，需核对功放的信号信息。参阅 [mpv 输出格式](https://github.com/mpv-player/mpv/blob/master/audio/format.c#L116-L136)。
- **网速**显示在左上角返回键下方，72 × 22 DIP 的标签只显示数值和单位，播放信息面板中保留「网速」字段名。单击可穿透标签。标签随控制栏一起隐藏，弹幕可以重新经过该区域。隐藏期间继续采样，唤起控制栏时立即显示最新读数。Emby 及经程序中转的网络文件统计上游实际收到的媒体字节，约每半秒采样一次，以最近两个区间的总字节数除以实际经过时间。重写的播放列表、外挂字幕和单独的 HLS 字幕分片不计入。直连地址和网络共享采用内核报告的读取速度。参见 [mpv 缓冲读取属性](https://mpv.io/manual/stable/)。
- 读数表示当前影片的读取速度。缓存填满后可能回落到 0 B/s，待下次补充数据时再上升。暂时没有读数时显示「—」。切换影片会清空上一部的计数。
- **网络播放**时，进度条上的浅色细线表示预读终点。控制栏不常驻显示缓冲文字。按 `I` 打开「播放信息」，在「缓冲进度」查看预读终点及其占总时长的百分比，在「预读数据」查看已预读的秒数和队列大小。预读终点依据解复用器时间戳估算，定位完成后更新。直播等没有总时长的媒体只提供可用的预读数据。
- **网络卡顿**时，画面中央的「缓冲中」百分比表示恢复播放所需的数据已备好多少。若内核暂未提供该值，会显示等待圆环。恢复播放后提示自动消失。本地影片隐藏预读细线、缓冲提示和相关诊断字段。具体字段见 [mpv 缓冲属性](https://github.com/mpv-player/mpv/blob/97f1d50712d2f1256a6a99a5031a91ba9804e65b/DOCS/man/input.rst#L2378-L2489)。

### 选择输出模式

| 模式 | Windows 已启用 HDR | Windows 已关闭 HDR |
| --- | --- | --- |
| 自动 | 由 `gpu-next` 根据当前目标协商输出，推荐先选此项 | 色调映射至 SDR |
| 源色彩空间 | 提示渲染器按片源色彩空间和元数据输出 | 回退到 SDR |
| scRGB | 请求线性浮点 scRGB 输出 | 回退到 SDR |
| SDR | 强制 SDR 目标 | 强制 SDR 目标 |

自动和 scRGB 模式允许指定目标峰值。默认 `0` 由内核处理，非零值限制在 100 至 10000 nit。源色彩空间模式沿用片源信息。若 Windows 未能报告显示状态，源色彩空间和 scRGB 暂用自动协商。使用 `gpu` 兼容渲染时，请额外核对输出信息。输出选择最终取决于驱动、设备和系统合成器，参见 [mpv 色彩空间提示](https://mpv.io/manual/master/#options-target-colorspace-hint)、[D3D11 输出参数](https://mpv.io/manual/master/#options-d3d11-output-format)和[微软的高级颜色说明](https://learn.microsoft.com/en-us/windows/win32/direct3darticles/high-dynamic-range)。

播放器不会改变 Windows HDR 开关或系统音量。`WindowsDisplay` 用 `MonitorFromWindow` 定位目标，按活动显示路径查询 [DisplayConfig](https://learn.microsoft.com/en-us/windows/win32/api/winuser/nf-winuser-displayconfiggetdeviceinfo)，优先区分 HDR 与广色域模式，旧系统再结合 `IDXGIOutput6` 的输出信息判断。跨屏、切换 HDR 或更换显示器后，宿主应调用 `RefreshDisplayAsync()`。刷新只更新色彩目标，保留进度、倍速、字幕和音量。

### 常见问题

| 现象 | 检查方法 |
| --- | --- |
| HDR 片源的渲染目标显示 BT.709 | 核实 Windows 设置中当前显示器的 HDR 开关，再确认播放模式。SDR 桌面会主动映射。 |
| 画面过亮或高光发灰 | 恢复自动模式和自动目标峰值，再用内置测试片对比亮部层次。 |
| 花屏、卡顿或黑屏 | 先观察实际解码器和丢帧数，再对比 D3D11 复制模式与软件解码。软件解码仍需显卡完成 D3D11 渲染。 |
| 无声 | 检查静音、所选音轨和实际音频输出。若使用普通扬声器可先关闭音频直通。 |
| 拖动进度无效 | 检查实际流是否可定位、服务端是否支持 HTTP Range，以及转码或直播流的可用时间窗。 |

## 打开光盘

可使用本机文件、挂载盘、映射盘或 Windows 可访问的共享路径。支持结构完整、未加密的蓝光与 DVD-Video，播放正片、切换标题和跳转章节。交互式光盘菜单及受保护的光盘未提供支持。光盘协议见 [mpv 的协议说明](https://mpv.io/manual/master/#protocols)。

| 打开位置 | 播放行为 |
| --- | --- |
| `film.iso` | 先按蓝光最长标题打开。识别失败后，自动再按 DVD 尝试一次。 |
| 蓝光根目录、`BDMV`、`BDMV\index.bdmv` 或 `BDMV\MovieObject.bdmv` | 选择最长标题。在标题列表中可切换正片与花絮。 |
| `BDMV\PLAYLIST\00001.mpls` | 打开指定蓝光播放列表。 |
| DVD 根目录、`VIDEO_TS` 或 `VIDEO_TS\VIDEO_TS.IFO` | 交给 DVD 导航库读取。 |

光盘库需要可随机读取的文件系统路径。通过 HTTP(S) 得到的 ISO 链接应先保存到本机，或通过 Windows 共享访问。普通远程媒体和 HLS 可直接走播放代理。多频道 M3U/M3U8 应作为[播放列表媒体源](Sources.md)导入，由应用管理队列。

部分 DVD 在最后一帧要求停留并等待操作，内核可能已经报告到达末尾，却不发出通常的结束事件。LovisPlayer 会先等 800 毫秒，再核对标题、末章位置、解码空闲和非菜单状态。此时如果确已到达末尾，会执行连播或返回，片尾的无限停留不会保留。暂停、缓冲、定位和换片时不执行这项判断。可查阅当前内核的 [DVD 停帧处理](https://github.com/mpv-player/mpv/blob/97f1d50712d2f1256a6a99a5031a91ba9804e65b/stream/stream_dvdnav.c)与[主播放循环](https://github.com/mpv-player/mpv/blob/97f1d50712d2f1256a6a99a5031a91ba9804e65b/player/playloop.c#L1205-L1208)。

## 开发与生命周期

- `new MpvPlayer(hwnd, options)` 在专用线程初始化内核。桌面宿主应提供已创建的子窗口句柄。传 `0` 会禁用音视频输出，供离线测试使用。
- `LoadAsync(path, startSeconds, cancellationToken)` 在 `FILE_LOADED` 后完成。该时刻还可能没有首帧。收到当前文件首次 `PLAYBACK_RESTART` 后，`Snapshot.Started` 才变为真，角标会等到定位和缓冲完成再显示。读取 `Snapshot` 不会进入原生代码。`Changed` 和 `Ended` 来自工作线程，UI 通过异步调度处理。按 `LoadId` 丢弃上一部影片的迟到事件。
- 替换影片、停止或取消正在载入的影片会取消旧的载入任务。自然结束或载入完成后的播放错误才触发 `Ended`。载入失败通过 `MpvException` 返回，不回显媒体地址、访问令牌或原生日志。
- `CommandAsync` 用独立的 UTF-8 参数传递命令。`SetAsync` 和 `GetAsync` 读写属性。`ApplyOptionsAsync` 切换画面、解码、音频与字幕参数。`SelectEditionAsync` 仅为当前媒体重新载入所选标题，保留本次播放标识。
- 先 `await player.DisposeAsync()`，再销毁视频宿主。等待期间继续处理窗口消息。UI 线程上禁止用 `.Wait()` 或 `.Result` 阻塞等待。重复释放会等待同一任务完成。

## 回归检查

从仓库根目录运行默认测试。它用临时生成的 Y4M、PCM 和中文字幕检查真实 libmpv，包括命令、跳转、轨道、播放列表、媒体代理的 HTTP Range、取消无响应的连接、连续切换与并发释放。只使用回环网络，无须账号、显示器或外部 FFmpeg 工具。

~~~powershell
dotnet run --project tests\LovisPlayer.Tests -c Release
~~~

[图形测试脚本](../tools/Test-Playback.ps1) 需要可用的 Windows 桌面和 D3D11、带 libx264 与 10 位 libx265 的 `ffmpeg.exe` 以及 `ffprobe.exe`。脚本生成合成图案、静音音轨及内封字幕，检查 PQ、HLG、硬解与软件解码切换、输出参数、音轨、字幕及经本机代理转发的 HLS。默认 PQ 和 HLG 为 720p30，`-Uhd` 将 PQ 提升到 2160p60。测试通过隐藏窗口进行，无需修改系统设置。

~~~powershell
.\tools\Test-Playback.ps1
.\tools\Test-Playback.ps1 -Uhd
~~~

要观察持续播放，可另行运行 90 秒负载探针。脚本把 4K60 合成视频无损重复成 100 秒静音片段。探针使用隐藏的 3840 × 2160 Windows 窗口，检查 D3D11、片源、实际进度和输出尺寸，每 15 秒记录硬解状态、丢帧、进程内存、CPU 与句柄，并在退出时核对 Windows 显示状态。运行前请先完成 Release 构建。

~~~powershell
.\tools\Test-Playback.ps1 -Endurance
~~~

若还要检查光盘，将 [tsMuxeR](https://github.com/justdan96/tsMuxer/releases/tag/2.7.0)、[dvdauthor](https://dvdauthor.sourceforge.net/) 和 mkisofs 放在 PATH 上，或提供各自的路径。脚本会显示缺少工具而跳过的项目。支持单独生成素材与复用既有目录。

~~~powershell
.\tools\Test-Playback.ps1 -Uhd -TsMuxer C:\Tools\tsMuxeR.exe -DvdAuthor C:\Tools\dvdauthor.exe -Mkisofs C:\Tools\mkisofs.exe
.\tools\Test-Playback.ps1 -FixturesOnly
dotnet run --project tests\LovisPlayer.Tests -c Release -- --playback-probe .artifacts\playback-替换为本次目录
~~~

测试对每种片源依次应用自动、源色彩空间、scRGB、SDR、自动五步。切换后自然播放 0.25 秒及 0.4 秒，分别读取渲染目标的传递函数、原色与像素格式，检查输出是否稳定及其与界面诊断是否一致。检测到 HDR 桌面时，自动和源模式应输出 PQ / BT.2020 / 10 位 RGB 或线性 FP16，scRGB 应使用线性 FP16。SDR 桌面的所有模式都应落到 BT.709。脚本会比对启动前与播放器释放后的桌面状态，整个流程仅读取 Windows 的显示设置。

短测日志分别报告开始 0.6 秒和 0.6 至 2 秒之间的丢帧。此短采样适合排查启动与模式切换问题。开发设备上的 90 秒采样数据见[验证记录](Verification.md)。HDR 显示效果和跨屏切换需在目标设备上另行验证。实机复测时，分别在 SDR 和 HDR 桌面执行，随后用内置测试片检查切换显示器前后画面、诊断字段和音量是否符合预期。

### 验证播放控制层与主屏输出

先构建 Release。下列 PowerShell 命令在同一目录生成普通图形测试素材和 100 秒 4K60 PQ 样片。第二次生成会校验并复用已有的 4K60 短片。两个 WPF 测试均静音，保持 Windows 显示设置不变。

~~~powershell
$deps = & .\tools\Bootstrap.ps1 -Offline
$env:DOTNET_ROOT_X64 = $deps.DotnetRoot
$ui = '.\tests\LovisPlayer.UiTests\bin\Release\net10.0-windows\LovisPlayer.UiTests.exe'
.\tools\Test-Playback.ps1 -Uhd -FixturesOnly
$fixtures = Read-Host '粘贴上一条命令输出的 Fixtures 目录路径'
.\tools\Test-Playback.ps1 -Endurance -FixtureDirectory $fixtures -FixturesOnly
& $ui --measure-hud $fixtures
& $ui --measure-player $fixtures
~~~

- `--measure-hud` 在主屏坐标创建真实播放窗口和控制窗。桌面窗口管理器（DWM）在窗口显示前将其隐藏。测试核对窗口所在的显示器、Windows HDR 状态、D3D11 渲染目标和解码器。若不能隐藏窗口或确认主屏状态，测试会失败。
- `--measure-player` 在屏幕范围外持续采样，适合比较各场景的资源开销。需要分开对照有无弹幕时的高光与时间预览，可运行 `--measure-controls`。这些测试都会核对 HUD 的实际绘制内容、隐藏后的动效释放和播放链路稳定性。采样范围与指标解释见[后台界面测试](BackgroundTesting.md#4k60-播放与-hud)。

### 临时启用主屏 HDR

[Windows HDR 测试脚本](../tools/Test-WindowsHDR.py) 需要 Windows 11 24H2 或更高版本和 64 位 Python 3.10 以上版本。默认命令只查询主屏。若主屏已经处于所需模式，直接运行上面的图形测试或 HUD 测试即可。

~~~powershell
python .\tools\Test-WindowsHDR.py
~~~

**切换系统 HDR 前必须取得设备使用者的明确授权，测试结束后必须恢复原状态。** 切换可能短暂黑屏或改变整个桌面的颜色。仅在已获授权时，沿用上节的 PowerShell 会话和素材目录执行下列命令。脚本会调用 `dotnet`，因此要确保当前会话能找到构建使用的运行时。

~~~powershell
$env:Path = $deps.DotnetRoot + [IO.Path]::PathSeparator + $env:Path
python .\tools\Test-WindowsHDR.py --temporary-hdr --fixtures $fixtures --hud-fixtures $fixtures
~~~

`--fixtures` 指向含 PQ、HLG 和其他图形测试素材的目录。`--hud-fixtures` 可省略，提供时会在图形测试通过后调用 `--measure-hud`。单独用 `-Endurance -FixturesOnly` 生成的目录缺少 HLG，不能单独用作 `--fixtures`。

脚本记录原始显示路径和色彩状态，在退出清理阶段对原显示器执行恢复、复查并输出 `Restored`。测试期间请保持显示器连接，避免强制结束脚本。若脚本被中断、恢复报错或结果与初始状态不一致，请立即在 Windows「设置 → 系统 → 显示」中选中原显示器并恢复 HDR 开关，再运行默认查询核对。

### 开发设备实测记录

P275MV PLUS、D3D11、gpu-next 和 D3D11VA 环境，使用 3840 × 2160 / 60 fps HEVC Main 10 PQ 片源和 1280 × 720 / 30 fps HEVC Main 10 HLG 片源。两者在每种模式下的稳定输出一致。

| Windows 桌面 | 播放模式 | 渲染目标的传递函数、原色与格式 |
| --- | --- | --- |
| HDR | 自动、源色彩空间 | pq / bt.2020 / rgb10a2 |
| HDR | scRGB | scrgb / bt.709 / rgba16hf |
| HDR | SDR | srgb / bt.709 / rgb10a2 |
| SDR | 全部模式 | gamma2.2 / bt.709 / rgb10a2 |

这组数据来自播放器渲染器。显示器的最终亮度、精度及硬件色调映射仍由系统和屏幕决定。更改模式后，驱动可能仍在异步创建交换链，刚收到设置成功时读取的值会滞后一段时间。播放器持续订阅输出变化，并在更改后约 350 毫秒额外核对一次，无需强制跳转或恢复播放。
