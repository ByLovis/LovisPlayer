# 实时字幕开发与验证

播放器在「字幕 → 实时字幕」按影片开启本地原声转写。首次使用和缓存目录见[使用指南](Guide.md#实时字幕)。

## 识别流程

- `CaptionAudio` 启用独立的无界面 libmpv 实例，使用所选音轨 ID 及可用的 FFmpeg 流索引复核选轨。通过当前用户的命名管道传递 16 kHz 单声道浮点采样，不写临时音频。点播每段 12 秒，前后各保留最多 2 秒语境，按媒体时间裁切。最多提前处理两个后续分段，暂停时也可预读。每次独立读取远程文件都会有额外流量和连接开销。
- `CaptionLoopback` 用 Windows 11 的 WASAPI 进程回环接收当前播放器及其子进程输出。不能预读的来源在开启前说明此模式。4 秒音频保留半秒重叠，推理忙时只排队最新一段。该方式会有延迟，低性能设备可能漏字。点播音轨变化不会自动开启声音捕获。
- `CaptionWorker` 通过同目录的 LovisPlayer.exe --caption-worker 进入无界面子进程，绕开用户配置、单实例转发和媒体库。按会话加载一次模型，使用 Whisper.net 1.9.6、whisper.cpp、Silero VAD 和原声时间戳。通过重定向的标准输入输出传递 PCM 和文本。优先尝试 Vulkan，允许运行时或重启工作进程后回退 CPU。
- `CaptionSession` 隔离单次识别。点播字幕按播放时间、音频延迟和字幕延迟同步。音轨改变、跳转、暂停、重缓冲、换片和关闭按当前模式取消过时的工作。语音检测、实际分段和发音会影响字幕的起止时间与断句。
- `LiveCaptions.cs` 独立绘制 WPF 字幕。识别结果直接进入时间轴，不选择 mpv 字幕轨，不调用在线翻译。后续需要翻译时，可在识别完成后消费带有起止时间和原文的 SpeechLine。缓存按音轨、媒体版本、模型和识别语言隔离。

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

测试使用独立配置、静音播放和真实字幕控件，检查暂停预读、对白显示、跳至静音处、回退和关闭。另将合成采样送入直播分段流程，验证 CPU 识别和静音清理。此项不录制系统声音，不能替代真实设备上的直播验收。
