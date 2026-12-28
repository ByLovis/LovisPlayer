# 实时字幕开发与验证

播放器在「字幕 → 实时字幕」按影片开启本地原声转写。首次使用和缓存目录见[使用指南](Guide.md#实时字幕)。

## 偏好与启用范围

「设置 → 音轨与字幕 → 语音识别」和播放页的「字幕 → 实时字幕」都使用 `SpeechSettingsControls`。两处修改的偏好即时保存到 `PlayerSettings.SpeechRecognition`，随当前 Windows 用户的 `profile.bin` 加密存储。切换影片或重启后继续使用这些偏好。

| 选项 | 默认值与作用 |
| --- | --- |
| 语音模型 | 保存模型 ID。未指定时优先选已安装的模型，没有已安装模型时选 Base。设置页的「管理模型」支持下载、导入、校验和移除。 |
| 识别语言 | 默认自动检测，手动选择后保存原声语言代码。翻译目标语言由翻译设置决定。 |
| 仅使用 CPU | 默认关闭。开启后识别工作进程使用 CPU。 |
| 缓存识别结果 | 默认关闭。开启后可为符合条件的本地文件和 Emby 直连原片保存原文及译文。 |

在设置页修改偏好、下载或导入模型都不会启动识别。播放页的「下载模型并开启」会在校验完成后启动本片识别。换片时 `ResetSpeech` 停止识别并清除本片翻译授权，保留上述偏好。切换到可预读的内置音轨后，可以继续本机识别。在线翻译需重新开启。

## 识别流程

`AudioReadRestriction` 检查所选音轨和媒体时间轴。外置音轨、服务器转码、光盘镜像、无法定位或对齐时间轴的媒体，以及没有共享音频缓存的网络流均不支持预读。此时面板显示原因，禁用识别启动按钮。

识别器先处理播放位置所在的 12 秒段。可定位的本地文件由独立解码器直接读取。支持共享缓存的 HTTP(S) 点播原文件复用主播放连接。分离器不持有源站地址，不会为识别再次下载视频。

- `MediaRelay` 只接收长度及范围可验证、未经内容编码的 HTTP 200 或 206 响应。`PlaybackBytes` 按文件偏移提供已写入磁盘缓存或已交付内核的数据。预载的下一集在切换播放后才参与分离。HLS 清单与分片、外挂字幕和辅助提取请求不共享该缓存。
- 默认优先复用[磁盘预读](Playback.md#网络预读)的环形文件，文件首尾和索引探测等原始页的内存预算为 12 MiB。`DiskBufferClock` 从已写入的音轨读取时间戳，与内核确认的缓冲终点取较晚者。没有内封音轨或无法确认磁盘时间时沿用内核读数，不按平均码率推算。
- 关闭磁盘缓存后，共享原始页与索引的内存预算最多 128 MiB。分离进度落后时，`ExtractionBacklog` 暂存即将被淘汰的完整页，写入队列最多 8 MiB，已处理片段按 16 MiB 一组回收。慢盘、空间不足或队列饱和时优先保证播放。
- `BufferedAudio` 在识别模型之外解码当前音轨，按时间索引保留 16 kHz 单声道 16 位 PCM，约 110 MiB/小时。单轨最多 1 GiB，按需轮换。切轨、结束播放会清理旧音频。临时音频与暂存的原始片段均未加密，以独占方式打开，句柄关闭即删除。
- `BufferedSubtitles` 每次最多前进 90 秒，记录实际读到的时间和对白，独立于模型返回速度。翻译时合并已分离的字幕与播放器主轨已解码的文字。跳转取消未完成的读取，仍可复用已提取的同轨区间。
- 同一 MKV 文件可包含多套章节。内核确认当前文件是可定位的原生 MKV 后，预读音频、内封文字字幕和探测磁盘时间都跟随所选章节版本，并核对版本编号和时长。切换章节版本后独立读取，识别缓存与译文按版本隔离。
- `CaptionAudio` 启用独立的无界面 libmpv 实例。网络点播通过 `mpv_stream_cb_add_ro` 注册只读缓存，按所选音轨 ID 和可用的 FFmpeg 流索引复核选轨。解码后的 16 kHz 单声道浮点采样通过当前用户的命名管道传递。每段前后各保留最多 2 秒语境，再按媒体时间裁切。
- `CaptionWorker` 通过同目录的 LovisPlayer.exe --caption-worker 进入无界面子进程，绕开用户配置、单实例转发和媒体库。按会话加载一次模型，使用 Whisper.net 1.9.6、whisper.cpp、Silero VAD 和原声时间戳。通过重定向的标准输入输出传递 PCM 和文本。优先尝试 Vulkan，允许运行时或重启工作进程后回退 CPU。
- `CaptionSession` 隔离单次识别。字幕按播放时间、音频延迟和字幕延迟同步。音轨改变、跳转、重缓冲、换片和关闭时会取消过时的工作。语音检测、实际分段和发音会影响字幕的起止时间与断句。
- `LiveCaptions.cs` 管理识别与翻译的生命周期。`SpeechTranslationView.cs` 在独立的 WPF 图层绘制字幕，不改变 mpv 的主副字幕轨。字幕位置随画面尺寸调整，控制栏显隐时保持稳定。开启翻译前，识别结果只在本机处理。

## 预读与缓存缺失

点播按 12 秒分段，优先处理当前对白。共享播放缓存时，语音识别及翻译以当前播放位置向前连续缓冲到的时间为界。播放和暂停期间都按这个范围处理，缓冲继续增长时可以继续预读。实际完成进度还取决于容器索引、缓存中可用的字节、推理速度和翻译服务响应时间。

本地文件和其他未使用共享缓存的点播仍按固定段数预读。播放时最多处理当前段及后续 9 段，暂停时最多处理当前段及后续 2 段。远程播放余量不足时最多再处理 1 段。跳转时取消过时任务，缓冲期间暂停新预读。

缺少音频数据或索引时，识别器等待主播放填充缓存。跳转到一段中间时可从当前播放位置重试，读不全的分段不会作为完整结果保存。当前段持续无法定位时，识别停止，面板提示等待缓冲后重试。其他短暂的音轨读取失败最多重试 2 次。诊断日志中，`SpeechBufferWait` 表示正在等待缓存，`SpeechBufferRead` 表示已从缓存解码音频。`SpeechPrepared` 记录预分离进度，`SpeechPrepareWait` 表示预分离遇到缺页、解码或临时存储问题。

## 翻译识别结果

- `CaptionTranslation` 只在用户按片开启后运行，使用现有的翻译接口、模型与目标语言。发送内容限于识别文字、时长、目标语言和可选的本次会话相关译名。请求和缓存读写异步执行，画面始终根据当前原文和时间轴查找对应译文。双语显示时译文在上，原文在下。等待译文时只显示原文。
- `TranslationSession` 负责[已有文字字幕](Playback.md#ai-字幕翻译)与识别字幕的翻译请求、按进度分批发布和术语复用。共享「字幕翻译并发数」设置。识别按时间窗调度，不带影片资料，不复用其他影片的术语。两路字幕都通过 `BilingualSubtitleLayout` 计算字号、颜色和位置。
- 内封文字字幕优先使用当前轨道已解出的时间轴，也可从共享播放缓存提取后续对白。缺少数据时等待主播放缓冲，不会为填补缺口额外下载视频。跟随播放翻译时，原字幕始终选在主通道，只隐藏画面，双语字幕由第二通道显示。对白间歇保留译轨，已过期的字幕自然消失。语言和字幕内容都未变化时跳过换轨。语音识别和内封字幕翻译都能在暂停时继续处理已缓冲范围，已开启的翻译功能可能因此继续发出计费请求。
- 点播翻译优先处理当前段，跳转时取消过时请求，跳过没有对白的片段。共享缓存中已识别的后续对白可合并提交，每批最多 6 个识别窗口，合并时最多 24 句。缓存和翻译覆盖仍按各个窗口分别记录。在用户允许缓存时，原文与译文共用 `speech-cache` 的 DPAPI 保护和容量上限。译文还按服务、模型、目标语言、上下文选项及完整识别分段隔离。
- 每次 HTTP 请求最长等待 2 分钟，短句和合并批次共用这一规则。服务返回的译文截断、缺行或编号重复时，只拆分出错的那批重试，最多拆分三层。翻译失败时，关闭翻译开关，保留本机识别，等待用户主动重试。

## 离线测试

首次构建需要联网还原 NuGet 依赖，之后可离线运行以下命令。

~~~powershell
.\tools\Build.ps1 -Offline -Test
$deps = & .\tools\Bootstrap.ps1 -Offline
$env:DOTNET_ROOT = $deps.DotnetRoot
$ui = "tests\LovisPlayer.UiTests\bin\Release\net10.0-windows\LovisPlayer.UiTests.dll"
& $deps.Dotnet $ui --caption-checks
& $deps.Dotnet $ui --speech-settings
~~~

`-Test` 使用真实 libmpv 检查立体声混合、重采样、选轨保护、时间范围、本地 HTTP 中转和取消。以下两项界面检查需要交互式 Windows 桌面，使用隔离配置和离屏窗口。

- `--caption-checks` 验证模型安装、异常响应、缓存隔离、长片滚动、原有字幕位置、音轨预读条件和跳转时的翻译取消，不下载模型。
- `--speech-settings` 验证出厂默认值、模型管理窗口、设置页和播放器抽屉之间的双向保存，以及重建应用服务后的偏好恢复。检查过程不载入媒体、不下载模型，不启动识别或翻译。

## 用真实模型验证

准备已校验的多语言 ggml-tiny.bin 和开头几秒带有清晰英文对白、结尾为静音、无字幕轨的可跳转测试文件。以下示例使用 Windows 英语语音和带 libx264 的 FFmpeg 生成全新的合成材料。使用空的测试目录。所需关键词应位于第一条内置音轨的前 12 秒内。

~~~powershell
$test = New-Item -ItemType Directory -Path ".artifacts\speech-$([guid]::NewGuid().ToString('N'))"
$voice = New-Object -ComObject SAPI.SpVoice
$voice.Voice = $voice.GetVoices("Language=409").Item(0)
$file = New-Object -ComObject SAPI.SpFileStream
$file.Open("$test\voice.wav", 3)
try {
    $voice.AudioOutputStream = $file
    [void]$voice.Speak("Welcome to the science museum. Today we will learn about the history of space exploration.")
} finally { $file.Close() }
ffmpeg -loglevel error -f lavfi -i color=c=midnightblue:s=640x360:r=24:d=20 -i "$test\voice.wav" -af adelay=1000:all=1,apad -ar 48000 -ac 2 -t 20 -c:v libx264 -pix_fmt yuv420p -c:a aac "$test\speech.mp4"
$model = "$env:LOCALAPPDATA\LovisPlayer\speech-models\ggml-tiny.bin"
& $deps.Dotnet $ui --live-captions $model "$test\speech.mp4" museum
~~~

测试使用独立配置、静音播放和真实字幕控件，检查暂停预读、翻译授权、请求取消、错误恢复、双语与仅译文切换、窄窗口布局、跳转和关闭。测试还会直接读取样片的第一段音频，验证仅使用 CPU 时也能识别关键词。翻译服务使用本机模拟响应。命令追加 `--capture <目录>` 可保存离屏字幕界面。
