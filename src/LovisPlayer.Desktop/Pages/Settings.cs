using System.Windows.Automation;
using LovisPlayer.Playback;

namespace LovisPlayer.Desktop;

public partial class MainWindow
{
    private SettingsCategory[] SettingsCatalog()
    {
        var player = Options.Player;
        var dm = Options.Danmaku;
        var speech = new SpeechSettingsControls(_app);
        string[] mappings = ["auto", "bt.2390", "bt.2446a", "spline", "reinhard", "mobius", "hable", "clip"];
        int[] luminance = [0, 400, 500, 600, 800, 1000, 1200, 1400, 1600, 2000, 4000];
        var buffers = VideoCachePolicy.LimitsMiB;

        SettingItem Toggle(string label, string help, bool initial, Action<bool> update) =>
            Setting(label, help, () => Switch(initial, value => { update(value); _app.Save(); }));

        SettingItem Select(string label, string help, string[] items, int selected, Action<int> update) =>
            Setting(label, help, () => Choices(items, Math.Max(0, selected), i => { update(i); _app.Save(); }, 200),
                string.Join(' ', items));

        SettingItem Numeric(string label, string help, double min, double max, double initial, double step,
            string unit, Action<double> update) => Setting(label, help, () =>
        {
            var value = Txt($"{initial:0.##} {unit}", 13, "Body");
            value.Width = 68;
            value.TextAlignment = TextAlignment.Right;
            var range = RangeControl(min, max, initial, step, x => { value.Text = $"{x:0.##} {unit}"; update(x); });
            AutomationProperties.SetName(range, label);
            AutomationProperties.SetHelpText(range, help);
            // An accessibility client can change a slider without acquiring focus or capture.
            range.ValueChanged += (_, _) =>
            {
                if (!range.IsMouseCaptureWithin && !range.IsKeyboardFocusWithin) _app.Save();
            };
            range.LostMouseCapture += (_, _) => _app.Save();
            range.LostKeyboardFocus += (_, _) => _app.Save();
            return Row(range, value);
        });

        return
        [
            new(0, "画面与 HDR", Glyph.Monitor,
                new SettingsGroup("当前显示器",
                    new SettingItem("Windows HDR10 测试片 SDR 显示状态 Win Alt B", DisplaySettings)),
                new SettingsGroup("显示输出",
                    Select("HDR 策略", "自动适配显示器。Windows HDR 关闭时，将 HDR 内容映射到 SDR。",
                        PlayerLabels.Hdr, (int)player.Hdr, i => player.Hdr = (HdrMode)i),
                    Select("色调映射", "将画面亮度适配到显示器的可用范围。建议从自动开始。",
                        ["自动", "BT.2390", "BT.2446A", "Spline", "Reinhard", "Mobius", "Hable", "Clip"],
                        Array.IndexOf(mappings, player.ToneMapping), i => player.ToneMapping = mappings[i]),
                    Select("目标峰值亮度", "仅在 Windows HDR 开启时应用于自动和 scRGB 模式。建议使用屏幕报告值。",
                        luminance.Select(n => n == 0 ? "自动" : $"{n} nit").ToArray(),
                        Array.IndexOf(luminance, player.PeakNits), i => player.PeakNits = luminance[i])),
                new SettingsGroup("视频解码",
                    Select("硬件解码", "优先使用 D3D11VA。遇到兼容性问题时，可尝试复制回传或软件解码。",
                        PlayerLabels.Decoder, (int)player.Decoder, i => player.Decoder = (DecoderMode)i))),

            new(1, "播放", Glyph.Play,
                new SettingsGroup("选片与续播",
                    Select("版本选择偏好", "适用于同一影片的多个 Emby 版本。手动选择优先，码率未知时使用服务器顺序。",
                        ["服务器顺序", "高码率优先", "低码率优先"], (int)Options.VersionPreference,
                        i => Options.VersionPreference = (MediaVersionPreference)i),
                    Toggle("记忆播放位置", "打开影片时从上次停止的位置继续。", player.Resume, v => player.Resume = v),
                    Toggle("自动连播", "当前视频结束后，播放队列中的下一项。", player.AutoNext, v => player.AutoNext = v),
                    Numeric("快进与快退", "按左右方向键时跳转的时长。", 1, 60, player.SeekSeconds, 1, "秒", n => player.SeekSeconds = (int)n)),
                new SettingsGroup("缓存与预载",
                    Select("读取缓存上限", "限制当前视频的预读量。播放高码率视频或网络不稳定时可适当调大。",
                        buffers.Select(n => $"{n} MiB").ToArray(), buffers.IndexOf(VideoCachePolicy.NormalizeMiB(player.BufferMb)),
                        i => player.BufferMb = buffers[i]),
                    Toggle("优先使用磁盘缓存", "将网络视频的预读数据暂存到磁盘，减少内存占用。下次播放时生效。",
                        player.DiskCache, v => player.DiskCache = v),
                    Toggle("预载下一集", "Emby 剧集播放至 80% 后，按读取缓存上限预载下一集，另占流量和临时磁盘空间。",
                        player.PreloadNextEpisode, v => player.PreloadNextEpisode = v)),
                new SettingsGroup("播放窗口",
                    Toggle("开始时全屏", "打开播放器后进入全屏模式。", player.FullScreen, v => player.FullScreen = v))),

            new(7, "片头片尾", Glyph.Next,
                new SettingsGroup("跳过方式",
                    Select("跳过片头片尾", "延迟跳过会倒计时 3 秒，期间可提前跳过或取消。自动跳过会立即执行。",
                        PlayerLabels.Skip, Array.IndexOf(PlayerLabels.SkipModes, player.Skip), i => player.Skip = PlayerLabels.SkipModes[i])),
                new SettingsGroup("没有标记时的默认时长",
                    Numeric("默认片头", "从开头跳过的时长。设为 0 秒可关闭。", 0, 300, player.IntroSeconds, 5, "秒", n => player.IntroSeconds = (int)n),
                    Numeric("默认片尾", "在结束前多久提示或跳过。设为 0 秒可关闭。", 0, 600, player.CreditsSeconds, 5, "秒", n => player.CreditsSeconds = (int)n))),

            new(2, "音轨与字幕", Glyph.Subtitle,
                new SettingsGroup("音频与语言",
                    Setting("语言偏好", "按优先顺序匹配音轨与字幕的语言代码。留空时使用媒体默认选择。",
                        () => Btn("编辑语言", LanguageSettings), "编辑语言"),
                    Toggle("音频直通", "仅用于支持 AC-3、DTS 或 TrueHD 的外接解码设备。", player.Passthrough, v => player.Passthrough = v)),
                new SettingsGroup("AI 字幕翻译",
                    Setting("翻译接口与目标语言", "文字字幕和实时识别共用此服务。播放时在「字幕」或「实时字幕」中单独开启翻译。",
                        () => Btn("配置翻译", () =>
                        {
                            if (SubtitleTranslationDialog.Create(this, _app).ShowDialog() == true) InvalidatePages();
                        }),
                        "配置翻译 大模型 API 密钥 OpenAI 双语字幕 实时字幕 语音识别")),
                new SettingsGroup("语音识别",
                    Setting("语音模型", "在本机生成实时字幕。播放时需手动开启。", () => speech.ModelPicker(width: 268),
                        "Whisper Tiny Base Small Large v3 Turbo"),
                    Setting("本地模型", "下载、导入、校验或移除语音模型。", () => Btn("管理模型", () =>
                    {
                        SpeechModelDialog.Create(this, _app).ShowDialog();
                        speech.RefreshModels();
                    }), "管理模型 Hugging Face GGML"),
                    Setting("识别语言", "选择音轨中的语言，不确定时可自动检测。", () => speech.LanguagePicker(200)),
                    Setting("仅使用 CPU", "显卡不兼容或播放卡顿时可尝试开启。", speech.CpuOnly),
                    Setting("缓存识别结果", "加密保存在本机，适用于本地视频和部分 Emby 原文件。直接识别播放声音时不缓存。", speech.CacheResults),
                    Setting("直接识别播放声音", "仅保存偏好。播放时手动开启实时字幕后，Windows 11 会读取本播放器及其子进程的声音。",
                        () => speech.PlaybackAudio(), "音频采集")),
                new SettingsGroup("字幕显示",
                    Toggle("显示字幕", "自动查找内封、外挂和同名字幕。", player.Subtitles, v => player.Subtitles = v),
                    Numeric("字幕大小", "按原始字号缩放。", .5, 2.5, player.SubtitleScale, .1, "×", x => player.SubtitleScale = x)),
                new SettingsGroup("字幕位置",
                    Numeric("主字幕位置", "数值越小越靠上，默认 96%。固定位置的 ASS 可在播放时启用主字幕纯文本模式。",
                        0, 100, player.SubtitlePosition, 1, "%", x => player.SubtitlePosition = (int)Math.Round(x)),
                    Numeric("第二字幕位置", "选择第二条字幕后生效，默认在画面上方。",
                        0, 100, player.SecondarySubtitlePosition, 1, "%", x => player.SecondarySubtitlePosition = (int)Math.Round(x)))),

            new(6, "弹幕", Glyph.Chat,
                new SettingsGroup("服务与匹配",
                    Toggle("显示弹幕", "播放时可按 D 临时切换。", dm.Enabled, v => dm.Enabled = v),
                    Setting("danmu_api 与屏蔽词", "可添加多个来源，合并弹幕并去重。默认不发送本地和网盘文件名。",
                        () => Btn("配置服务", DanmakuSettings), "配置服务 弹幕接口 多源 聚合 添加服务"),
                    Toggle("自动匹配", "向所有已配置的弹幕服务发送片名与年份，或剧名与季集号。", dm.AutoLoad, v => dm.AutoLoad = v)),
                new SettingsGroup("位置与密度",
                    Numeric("垂直位置", "0% 靠上，50% 居中，100% 靠下。", 0, 100, Math.Round(dm.Position * 100), 1, "%", x => dm.Position = x / 100),
                    Numeric("显示区域", "弹幕占用的最大画面高度。", 10, 85, Math.Round(dm.Area * 100), 5, "%", x => dm.Area = x / 100),
                    Numeric("行数限制", "实际行数随画面高度和字体大小调整。", 1, 40, dm.MaxRows, 1, "行", x => dm.MaxRows = (int)x)),
                new SettingsGroup("样式与速度",
                    Numeric("字号", "随 Windows 显示缩放调整。", 12, 58, dm.Size, 1, "px", x => dm.Size = x),
                    Numeric("不透明度", "降低以减少对画面的遮挡。", 10, 100, Math.Round(dm.Opacity * 100), 1, "%", x => dm.Opacity = x / 100),
                    Numeric("滚动时长", "单条弹幕穿过屏幕所需时间。", 3, 20, dm.Duration, .5, "秒", x => dm.Duration = x))),

            new(3, "媒体库", Glyph.Library,
                new SettingsGroup("账号与服务器",
                    new SettingItem("Emby 切换服务器 连接 账户 本地用户", AccountSettings)),
                new SettingsGroup("界面与海报",
                    Select("界面材质", "自动模式根据显卡能力调整玻璃折射。高对比度模式保持不透明。",
                        ["液态玻璃（自动）", "轻量透光", "不透明"], (int)Options.Appearance,
                        i => { Options.Appearance = (GlassAppearance)i; LiquidGlass.SetAppearance(this, Options.Appearance); }),
                    Toggle("首页隐藏已看影片", "最新电影和剧集只显示未看完的内容。", Options.HideWatched, v => Options.HideWatched = v)),
                new SettingsGroup("记录与存储",
                    Toggle("保存本机历史", "最多保存最近 200 项。关闭后不再新增，已有记录可在播放历史中清除。",
                        Options.KeepHistory, v => Options.KeepHistory = v),
                    Toggle("同步 Emby 播放进度", "向正在使用的服务器发送播放、暂停、进度与停止事件。",
                        Options.ReportProgress, v => Options.ReportProgress = v),
                    Setting("海报缓存", "磁盘缓存上限约 480 MiB。清理后再次浏览会重新获取图片。",
                        () => Btn("清理缓存", () => _ = GuardAsync(async () =>
                        {
                            await _app.Art.ClearAsync();
                            InvalidatePages();
                            Toast("已清理海报缓存");
                        })), "清理缓存"))),

            new(4, "快捷键", Glyph.Keyboard,
                new SettingsGroup("导航与播放", PlayerLabels.Shortcuts.Select(pair =>
                    Setting(pair.Action, "", () => Txt(pair.Keys, 14, "Body", true), pair.Keys)).ToArray())),

            new(5, "关于", Glyph.Info,
                new SettingsGroup("应用信息",
                    new SettingItem("LovisPlayer 版本 Windows x64 libmpv FFmpeg libplacebo D3D11 第三方 许可 版权 GPL 源代码", AboutSettings)),
                new SettingsGroup("软件更新",
                    new SettingItem("检查更新 版本 发布页 GitHub Releases ByLovis LovisPlayer", UpdateSettings),
                    Toggle("启动时检查更新", "启动后向 GitHub 查询正式版，每 24 小时最多自动检查一次。仅提示，不自动下载。",
                        Options.AutoCheckUpdates, SetAutoCheckUpdates)),
                new SettingsGroup("诊断日志",
                    Toggle("记录诊断日志", "仅在本机记录运行状态和错误，最多保留 4 MiB。不会记录片名、地址、密钥或字幕内容。",
                        Options.DiagnosticLoggingEnabled, enabled =>
                        {
                            Options.DiagnosticLoggingEnabled = _app.Log.Enabled = enabled;
                            if (enabled) _app.Log.Write(DiagnosticEvent.LoggingEnabled);
                        }),
                    Setting("管理日志", "可导出 ZIP 用于反馈。日志不会自动上传。", LogActions,
                        "打开日志文件夹 导出日志 清除日志 清理 排查 故障 诊断 日志 log")))
        ];
    }

    private FrameworkElement DisplaySettings()
    {
        var title = Txt("正在检测显示器…", 17, "Text", true);
        var desc = Txt("正在读取 Windows 显示状态", 13, "Body", wrap: true);
        _display.Bind(monitor =>
        {
            title.Text = monitor.Detected ? monitor.Name : "无法检测显示器状态";
            desc.Text = monitor.Detected ? Format.Join(monitor.HdrEnabled ? "Windows HDR 已开启" :
                monitor.HdrSupported ? "Windows HDR 已关闭" : "当前输出 SDR",
                monitor.BitsPerColor > 0 ? $"{monitor.BitsPerColor} bit" : "",
                monitor.PeakNits > 0 ? $"报告峰值 {monitor.PeakNits:0} nit" : "") : "由播放内核自动判断输出色彩空间";
        });
        var display = Column(title, desc.Space(top: 4));
        var test = Btn("播放 HDR10 测试片", PlayTest, "Frost", Glyph.PlaySolid);
        test.VerticalAlignment = VerticalAlignment.Center;
        var hint = Txt("在支持的系统中可按 Win + Alt + B 切换 HDR。播放器不会修改 Windows 显示设置。", 12.5, "Muted", wrap: true);
        return Column(Sides(display.Space(right: 16), test), hint.Space(top: 8)).Space(top: 16, bottom: 16);
    }

    private FrameworkElement AccountSettings()
    {
        var account = Emby?.Server;
        bool hasServers = Options.Sources.Any(s => s.Kind == SourceKind.Emby);
        var change = hasServers
            ? Btn("切换服务器", SwitchAccount, "Frost")
            : Btn("连接 Emby", () => AddEmby(), "Frost", Glyph.Add);
        change.VerticalAlignment = VerticalAlignment.Center;
        string server = account?.Name ?? "本地用户";
        string user = account?.UserName ?? (hasServers ? "当前只显示本机播放记录和文件来源" : "连接 Emby 后可在这里切换服务器和用户");
        var identity = Column(Txt(server, 15, "Text", true), Txt(user, 13, "Body", wrap: true).Space(top: 4));
        identity.VerticalAlignment = VerticalAlignment.Center;
        var badge = Card(Icon(account != null ? Glyph.User : Glyph.Internet, 18, "Body"), GlassKind.Inset, Corners.Control);
        badge.Width = badge.Height = 40;
        var profile = new DockPanel();
        profile.Children.Add(badge.Space(right: 12));
        profile.Children.Add(identity);
        return Sides(profile.Space(right: 16), change).Space(top: 16, bottom: 16);
    }

    private FrameworkElement AboutSettings()
    {
        var logo = new Image { Source = (ImageSource)FindResource("BrandLarge"), Width = 52, Height = 52 };
        var identity = Column(Txt("LovisPlayer", 25, "Text", true), Txt($"{Endpoints.ClientVersion}  ·  Windows x64", 13, "Muted"));
        var project = Btn("查看源代码", () => OpenGitHub(latestRelease: false), "SoftAction");
        return Column(Sides(Row(logo.Space(right: 16), identity), project).Space(bottom: 20),
            Txt("Windows 影音播放器。基于 WPF、libmpv、FFmpeg 和 libplacebo 构建，支持 D3D11 渲染与硬件解码。", 14, "Body", wrap: true),
            Txt("© 2026 ByLovis  ·  GPL-3.0-or-later", 13, "Muted", wrap: true).Space(top: 8),
            Txt("可按 GNU GPL 第 3 版或更高版本修改和分发。本软件不提供担保。许可与第三方声明见程序目录下的 LICENSE 和 THIRD-PARTY-NOTICES.md。", 13, "Muted", wrap: true).Space(top: 4)
        ).Space(top: 20, bottom: 20);
    }

    private void LanguageSettings()
    {
        var dialog = new Sheet(this, "语言偏好");
        var sub = Field(Options.Player.SubtitleLanguages, "字幕语言");
        var audio = Field(Options.Player.AudioLanguages, "音轨语言");
        dialog.Hint("按优先级填写语言代码，用逗号分隔。例如 chi,zho,zh,eng,en。");
        dialog.Body.Children.Add(Labeled("字幕", sub));
        dialog.Body.Children.Add(Labeled("音轨", audio));
        dialog.Submit("保存", _ =>
        {
            Options.Player.SubtitleLanguages = sub.Text.Trim();
            Options.Player.AudioLanguages = audio.Text.Trim();
            _app.Save();
            return Task.CompletedTask;
        });
        dialog.ShowDialog();
    }

    private void DanmakuSettings() => DanmuSettingsDialog.Create(this, Options.Danmaku, _app.Save).ShowDialog();
}
