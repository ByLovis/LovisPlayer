# 实时字幕开发与验证

播放器在「字幕 → 实时字幕」按影片开启本地原声转写。首次使用和缓存目录见[使用指南](Guide.md#实时字幕)。

## 识别流程

识别器先处理播放位置所在的 12 秒段。可定位的本地文件由独立解码器直接读取。对于支持定位的 HTTP(S) 原文件，解码器只读取主播放连接已经交付的媒体数据，不持有源站地址，也不会为识别再向媒体服务器请求数据。

- `MediaRelay` 在向播放器成功写入主文件数据后，按原文件偏移复制到当前播放会话的 `PlaybackBytes`。只接收长度及范围可验证、未经内容编码的 HTTP 200 或 206 响应。下一集预载的内容在实际交给播放器时才进入该缓存。HLS 清单与分片、外挂字幕和辅助提取请求不共享该缓存。
- `PlaybackBytes` 按需分配内存，初始容量上限取「读取缓存上限」加 16 MiB，并限制在 32–96 MiB 之间。随后按播放内核实际前向缓冲的字节数增长，最高 384 MiB。播放器保留用户的播放缓存设置，不提高 `cache-secs`。共享缓存保留一部分文件首尾和索引探测数据，其余随播放滚动淘汰。视频数据只存在内存中，会话结束时清理。可选的识别结果磁盘缓存单独管理。
- `CaptionAudio` 启用独立的无界面 libmpv 实例。网络点播通过 `mpv_stream_cb_add_ro` 注册只读缓存，按所选音轨 ID 和可用的 FFmpeg 流索引复核选轨。解码后的 16 kHz 单声道浮点采样通过当前用户的命名管道传递，不写临时音频。每段前后各保留最多 2 秒语境，再按媒体时间裁切。
- `CaptionLoopback` 用 Windows 11 的 WASAPI 进程回环接收当前播放器及其子进程输出，不采集麦克风或全桌面混音。不能预读的来源在开启前说明此模式。每段 4 秒，保留半秒重叠，推理忙时只排队最新一段。该方式会有延迟，低性能设备可能漏字。预读失败或点播音轨变化不会自动开启声音捕获。
- `CaptionWorker` 通过同目录的 LovisPlayer.exe --caption-worker 进入无界面子进程，绕开用户配置、单实例转发和媒体库。按会话加载一次模型，使用 Whisper.net 1.9.6、whisper.cpp、Silero VAD 和原声时间戳。通过重定向的标准输入输出传递 PCM 和文本。优先尝试 Vulkan，允许运行时或重启工作进程后回退 CPU。
- `CaptionSession` 隔离单次识别。点播字幕按播放时间、音频延迟和字幕延迟同步。音轨改变、跳转、暂停、重缓冲、换片和关闭按当前模式取消过时的工作。语音检测、实际分段和发音会影响字幕的起止时间与断句。
- `LiveCaptions.cs` 管理识别与翻译的生命周期。`SpeechTranslationView.cs` 在独立的 WPF 图层绘制字幕，不改变 mpv 的主副字幕轨。字幕位置随画面尺寸调整，控制栏显隐时保持稳定。开启翻译前，识别结果只在本机处理。

## 预读与缓存缺失

点播按 12 秒分段，优先处理当前对白。共享播放缓存时，语音识别及翻译以当前播放位置向前连续缓冲到的时间为界。播放和暂停期间都按这个范围处理，缓冲继续增长时可以继续预读。实际完成进度还取决于容器索引、缓存中可用的字节、推理速度和翻译服务响应时间。

本地文件和其他未使用共享缓存的点播仍按固定段数预读。播放时最多处理当前段及后续 9 段，暂停时最多处理当前段及后续 2 段。远程播放余量不足时最多再处理 1 段。跳转时取消过时任务，缓冲期间暂停新预读。

缺少音频数据或索引时，识别器等待主播放填充缓存。跳转到一段中间时可从当前播放位置重试，读不全的分段不会作为完整结果保存。当前段持续无法定位时，界面提示用户手动选择「直接识别播放声音」。其他短暂的音轨读取失败最多重试 2 次。诊断日志中，`SpeechBufferWait` 表示正在等待缓存，`SpeechBufferRead` 表示已从缓存解码音频。

## 翻译识别结果

- `CaptionTranslation` 只在用户按片开启后运行，使用现有的翻译接口、模型与目标语言。发送内容限于识别文字、时长、目标语言和可选的本次会话相关译名。请求和缓存读写异步执行，画面始终根据当前原文和时间轴查找对应译文。双语显示时译文在上，原文在下。等待译文时只显示原文。
- `TranslationSession` 负责[已有文字字幕](Playback.md#ai-字幕翻译)与识别字幕的翻译请求、按进度分批发布和术语复用。共享「字幕翻译并发数」设置。识别按时间窗调度，不带影片资料，不复用其他影片的术语。两路字幕都通过 `BilingualSubtitleLayout` 计算字号、颜色和位置。
- 内封文字字幕优先使用当前轨道已解出的时间轴，也可从共享播放缓存提取后续对白。缺少数据时等待主播放缓冲，不会为填补缺口额外下载视频。语音识别和内封字幕翻译都能在暂停时继续处理已缓冲范围。已开启的翻译功能可能因此继续发出计费请求。
- 点播翻译优先处理当前段，跳转时取消过时请求，跳过没有对白的片段。在用户允许缓存时，原文与译文共用 `speech-cache` 的 DPAPI 保护和容量上限。译文还按服务、模型、目标语言、上下文选项及完整识别分段隔离。
- 直播只保留当前一句，下一句到达或暂停、静音、跳转时取消旧请求。单次翻译等待上限为直播 4 秒、点播 12 秒。发生错误或直播连续三次被后续对白追上时，关闭翻译开关，保留本机识别，等待用户主动重试。

## 离线测试

首次构建需要联网还原 NuGet 依赖，之后可离线运行以下命令。

~~~powershell
.\tools\Build.ps1 -Offline -Test
$deps = & .\tools\Bootstrap.ps1 -Offline
$env:DOTNET_ROOT = $deps.DotnetRoot
$ui = "tests\LovisPlayer.UiTests\bin\Release\net10.0-windows\LovisPlayer.UiTests.dll"
& $deps.Dotnet $ui --caption-checks
~~~

第一组使用真实 libmpv 检查立体声混合、重采样、选轨保护、时间范围、本地 HTTP 中转和取消。第二组在交互式 Windows 桌面使用离屏窗口验证模型安装、异常响应、缓存隔离、长片滚动、原有字幕位置等，不下载模型。

## 用真实模型验证

准备已校验的多语言 ggml-tiny.bin 和开头几秒带有清晰英文对白、结尾为静音、无字幕轨的可跳转测试文件。以下示例使用 Windows 英语语音和带 libx264 的 FFmpeg 生成全新的合成材料。使用空的测试目录。所需关键词应位于前 3.5 秒内。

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

测试使用独立配置、静音播放和真实字幕控件，检查暂停预读、翻译授权、请求取消、错误恢复、双语与仅译文切换、窄窗口布局、跳转和关闭。命令追加 `--capture <目录>` 可保存离屏字幕界面。另将合成采样送入直播分段流程，验证 CPU 识别、译文同步和静音清理。翻译服务使用本机模拟响应。测试不录制系统声音，真实设备上的直播效果仍需单独验证。
