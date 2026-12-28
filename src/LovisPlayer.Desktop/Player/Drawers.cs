using System.Windows.Automation;
using LovisPlayer.Playback;
using Microsoft.Win32;

namespace LovisPlayer.Desktop;

internal sealed partial class PlayerWindow
{
    private readonly Dictionary<string, TextBlock> _stats = [];
    private static readonly string[] AspectRatios = ["-1", "1.77777778", "1.33333333", "2.35"];
    private int _aspect;
    private bool _subChosen;
    private TextBlock? _hdrHint;
    private CheckBox? _subtitleToggle, _commentToggle;
    private Slider? _primaryPlacement, _secondaryPlacement;

    private void ClearDrawer()
    {
        _ui.DrawerItems.Children.Clear();
        _stats.Clear();
        _hdrHint = null;
        _subtitleToggle = _commentToggle = null;
        _primaryPlacement = _secondaryPlacement = null;
        _translationStatus = null;
        _speechStatus = _speechTranslationStatus = null;
        _translationRing = null;
        _refreshWindow = null;
        _subtitleDrawerTracks = null;
    }

    // A shortcut can open a drawer in the middle of a gesture. Cancel the
    // pending seek before another input or frame arrives.
    private void CancelTransportGesture()
    {
        CancelSurfacePress();
        bool wasScrubbing = _ui.Timeline.IsScrubbing;
        _ui.Timeline.CancelGesture();
        _ui.Volume.CancelGesture();
        if (wasScrubbing) RefreshTransport();
    }

    private void ClosePanel()
    {
        bool wasOpen = _panel != null;
        if (wasOpen) CancelTransportGesture();
        _ui.Drawer.Visibility = Visibility.Collapsed;
        _ui.ResetDrawerMotion();
        _panel = null;
        ClearDrawer();
        Reveal();
        if (wasOpen && !_loading && !_closing && !_error && State is { Loaded: true } state && state.LoadId == _loadId)
            UpdateSkipPrompt(state);
    }

    private void PanelFor(string name)
    {
        if (_pinned) return;
        if (_panel == name) { ClosePanel(); return; }
        CancelTransportGesture();
        _ui.Skip.Visibility = Visibility.Collapsed;
        _countFrom = double.NaN;
        _panel = name;
        Reveal();
        _ui.Drawer.Visibility = Visibility.Visible;
        _ui.DrawerScroll.ScrollToTop();
        ClearDrawer();
        _ui.DrawerTitle.Text = name switch
        {
            "info" => "播放信息",
            "audio" => "音轨",
            "speech" => "实时字幕",
            "sub" => "字幕",
            "comments" => "弹幕",
            "queue" => "播放队列",
            "speed" => "播放速度",
            "chapter" => "章节与跳过",
            _ => "播放设置"
        };
        switch (name)
        {
            case "info": UpdateDiagnostics(); break;
            case "speed":
                foreach (var rate in Speeds)
                    Option($"{rate:0.##}×" + (rate == 1 ? "   正常" : ""), Math.Abs(State.Speed - rate) < .01,
                        () => { SetSpeed(rate); ClosePanel(); });
                break;
            case "audio": TrackOptions(false); break;
            case "speech": SpeechOptions(); break;
            case "sub": TrackOptions(true); break;
            case "comments": CommentOptions(); break;
            case "chapter": ChapterOptions(); break;
            case "queue": QueueOptions(); break;
            default: PlaybackOptions(); break;
        }
        _ui.SlideDrawerIn();
    }

    private void Add(UIElement item) => _ui.DrawerItems.Children.Add(item);
    private void Caption(string title) => Add(Txt(title, 13, "Text", true)
        .Space(top: _ui.DrawerItems.Children.Count == 0 ? 0 : 16, bottom: 8));
    private void Hint(string note) => Add(Txt(note, 12.5, "Muted", wrap: true).Space(top: 8, bottom: 8));

    private Button Option(string title, bool selected, Action choose, string? icon = null)
    {
        var button = Btn(title, choose, "Quiet");
        button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        button.Padding = new(12, 8, 12, 8);
        var dock = new DockPanel();
        if (selected || icon != null)
            dock.Children.Add(Icon(selected ? Glyph.Check : icon!, 14, selected ? "BrandAccent" : "Muted").Space(right: 12));
        var label = Txt(title, 13.5, selected ? "Accent" : "Body", selected, wrap: true);
        label.LineStackingStrategy = LineStackingStrategy.BlockLineHeight;
        label.LineHeight = 20;
        label.MaxHeight = 40;
        dock.Children.Add(label);
        button.Content = dock;
        Add(button.Space(bottom: 4));
        return button;
    }

    private CheckBox ToggleSetting(string title, bool initial, Action<bool> action)
    {
        var check = Switch(initial, action);
        AutomationProperties.SetName(check, title);
        Add(Sides(Txt(title, 14, "Body"), check).Space(top: 8, bottom: 8));
        return check;
    }

    private Slider Adjust(string label, double from, double to, double value, double step, string unit, Action<double> change)
    {
        var reading = Txt($"{value:0.##} {unit}", 13, "Body");
        var slider = RangeControl(from, to, value, step, n =>
        {
            reading.Text = $"{n:0.##} {unit}";
            change(n);
        }, double.NaN);
        AutomationProperties.SetName(slider, label);
        Add(Sides(Txt(label, 13, "Body"), reading).Space(top: 12));
        Add(slider.Space(top: 4));
        return slider;
    }

    private void SubtitlePlacement(IReadOnlyList<PlaybackTrack> tracks)
    {
        if (BilingualMode)
        {
            _primaryPlacement = Adjust("双语字幕位置", 40, 100, _pairPosition, 1, "%",
                n => SetSubtitlePosition(false, (int)Math.Round(n)));
            return;
        }
        // Keep placement above the variable-length track list, even on discs with many subtitles.
        _primaryPlacement = Adjust("主字幕位置", 0, 100, Settings.SubtitlePosition, 1, "%",
            n => SetSubtitlePosition(false, (int)Math.Round(n)));
        if (tracks.Count > 1)
            _secondaryPlacement = Adjust("第二字幕位置", 0, 100, Settings.SecondarySubtitlePosition, 1, "%",
                n => SetSubtitlePosition(true, (int)Math.Round(n)));

        var reset = Btn("恢复默认", () =>
        {
            SetSubtitlePosition(false, Core.PlaybackOptions.DefaultSubtitlePosition);
            if (_secondaryPlacement != null)
                SetSubtitlePosition(true, Core.PlaybackOptions.DefaultSecondarySubtitlePosition);
        }, "Quiet");
        reset.Padding = new(12, 6, 12, 6);
        AutomationProperties.SetName(reset, "恢复字幕位置");
        Add(Sides(Txt("0% 靠上，100% 靠下", 12.5, "Muted"), reset).Space(top: 4, bottom: 8));

        if (Settings.PlainTextAss || tracks.Any(t => t.Codec.Equals("ass", StringComparison.OrdinalIgnoreCase) ||
            t.Codec.Equals("ssa", StringComparison.OrdinalIgnoreCase)))
        {
            ToggleSetting("主字幕纯文本模式", Settings.PlainTextAss, enabled =>
            {
                Settings.PlainTextAss = enabled;
                Run(() => Engine.SetAsync("sub-ass-override", enabled ? "strip" : "scale"));
            });
            Hint("可移动固定的 ASS 字幕，会移除原排版和特效。");
        }
    }

    private void TrackOptions(bool subtitles)
    {
        if (subtitles) Option("实时字幕", _speechOperation != null, () => PanelFor("speech"), Glyph.Subtitle);
        string type = subtitles ? "sub" : "audio";
        var tracks = State.Tracks.Where(t => t.Type == type && !t.Translated).ToList();
        if (subtitles)
        {
            _subtitleToggle = ToggleSetting("显示字幕", SubtitlesEnabled, value => { if (value != SubtitlesEnabled) ToggleSubtitles(); });
            TranslationControls();
            SubtitlePlacement(tracks);
            Option("载入外挂字幕", false, PickSubtitle, Glyph.Open);
        }
        Caption(subtitles ? "字幕轨道" : "音频轨道");
        if (tracks.Count == 0) Hint(subtitles ? "暂无字幕轨，可拖入 SRT、ASS、VTT 等文件。" : "此文件没有可用音轨。");
        bool bilingual = subtitles && BilingualMode;
        int? original = bilingual ? TranslationSource(State)?.Id : null;
        if (bilingual)
        {
            var options = _app.Settings.SubtitleTranslation;
            string target = options.Target(SubtitleTranslationDialog.UiLanguage(this));
            Option($"主字幕 · {SubtitleTranslationDialog.LanguageName(target)}（AI 翻译）", SubtitlesEnabled, () =>
            {
                Run(() => ShowSubtitlesAsync(true));
                ClosePanel();
            });
        }
        foreach (var track in tracks.OrderByDescending(t => t.Id == original))
        {
            string label = track.Id == original ? "原文 · " + track.Label : track.Label;
            Option(label, !bilingual && track.Selected && !track.Secondary && (!subtitles || SubtitlesEnabled), () =>
            {
                Run(async () =>
                {
                    var session = _session;
                    if (subtitles)
                    {
                        await LeaveTranslationAsync();
                        if (session != _session) return;
                        if (State.Tracks.Any(t => t.Secondary && t.Id == track.Id))
                            await Engine.SetAsync("secondary-sid", "no");
                        if (session != _session) return;
                        await ShowSubtitlesAsync(true);
                    }
                    else if (session != null) session.AudioChosen = true;
                    if (session != _session) return;
                    await Engine.SetAsync(subtitles ? "sid" : "aid", track.Id.ToString());
                    Message(track.Label);
                });
                ClosePanel();
            });
        }
        if (subtitles && tracks.Count > 1 && !bilingual)
        {
            Caption("第二字幕");
            var choices = tracks.Where(t => !t.Selected || t.Secondary).ToList();
            var combo = Choices(new[] { "关闭" }.Concat(choices.Select(t => t.Label)), choices.FindIndex(t => t.Secondary) + 1,
                i => Run(async () =>
                {
                    var session = _session;
                    if (_translation != null) await LeaveTranslationAsync();
                    if (session != _session) return;
                    if (i != 0) await ShowSubtitlesAsync(true);
                    if (session == _session) await Engine.SetAsync("secondary-sid", i == 0 ? "no" : choices[i - 1].Id.ToString());
                }));
            AutomationProperties.SetName(combo, "第二字幕");
            Add(combo);
        }
        Caption("同步调整");
        Adjust(subtitles ? "字幕延迟" : "音频延迟", -10, 10, subtitles ? _subtitleDelay : _audioDelay, .1, "秒", n =>
        {
            if (subtitles) _subtitleDelay = n; else _audioDelay = n;
            Run(() => Engine.SetAsync(subtitles ? "sub-delay" : "audio-delay", Number(n)));
            if (subtitles && TranslationActive) Run(() => Engine.SetAsync("file-local-options/secondary-sub-delay", Number(n)));
        });
        if (subtitles)
        {
            Adjust("字幕缩放", .5, 2.5, Settings.SubtitleScale, .1, "×", n =>
            {
                Settings.SubtitleScale = n;
                Run(() => Engine.SetAsync("sub-scale", Number(n)));
                if (TranslationActive) Run(() => Engine.SetAsync("file-local-options/secondary-sub-scale", Number(n)));
            });
        }
    }

    private void PickSubtitle()
    {
        var picker = new OpenFileDialog { Filter = "字幕文件|*.srt;*.ass;*.ssa;*.vtt;*.sub;*.idx;*.sup;*.smi;*.ttml;*.lrc" };
        if (Prompt(() => picker.ShowDialog(_ui)) == true) AddSubtitle(picker.FileName);
    }

    private void AddSubtitle(string file)
    {
        Run(async () =>
        {
            var session = _session;
            await LeaveTranslationAsync();
            if (session != _session) return;
            bool remote = FileLibrary.IsStream(file);
            if (remote) await Engine.CommandAsync("sub-add", file, "select", SubtitleFile.NetworkTitle);
            else await Engine.CommandAsync("sub-add", file, "select");
            if (session != _session) return;
            await ShowSubtitlesAsync(true);
            Message(remote ? "已载入网络字幕" : "已载入字幕  " + Path.GetFileName(file));
            ClosePanel();
        });
    }

    private void ChapterOptions()
    {
        var mode = Choices(PlayerLabels.Skip, Array.IndexOf(PlayerLabels.SkipModes, Settings.Skip),
            n => { Settings.Skip = PlayerLabels.SkipModes[n]; DrawMarks(); });
        AutomationProperties.SetName(mode, "跳过片头片尾");
        AutomationProperties.SetHelpText(mode, "延迟跳过会显示 3 秒倒计时，可提前跳过或取消。");
        Add(mode);
        RefreshChapterList(State);
    }

    private void RefreshChapterList(PlaybackSnapshot snapshot)
    {
        // Keep the mode picker mounted while mpv and the server finish loading.
        var items = _ui.DrawerItems.Children;
        if (items.Count > 1) items.RemoveRange(1, items.Count - 1);
        if (_loading || _skips == null || !snapshot.Loaded || snapshot.LoadId != _loadId)
        {
            Hint(_error ? "无法读取章节。" : "正在读取章节…");
            return;
        }
        if (!Entry.IsTest)
        {
            var existing = _app.Settings.SkipRules.GetValueOrDefault(Entry.RuleKey);
            string target = Entry.Media?.SeriesId != null ? "本剧" :
                Entry.Source?.Kind == SourceKind.Emby || FileLibrary.IsStream(Entry.Path) ? "本片" : "本目录";
            Option($"设置{target}片头片尾", false, () => EditRule(existing, target), Glyph.Edit);
            if (_skips is { Intro: null, Credits: null })
                Hint($"未找到可用的片头或片尾标记。可以为{target}设置时长。");
            if (_skips?.Intro is { } opening) Hint($"片头    {Format.Time(opening.Start)}  –  {Format.Time(opening.Target)}");
            if (_skips?.Credits is { } closing) Hint($"片尾    {Format.Time(closing.Start)}  –  {Format.Time(closing.Target)}");
        }
        if (snapshot.Editions.Count > 1)
        {
            Caption("光盘标题 / 版本");
            foreach (var edition in snapshot.Editions)
                Option(edition.Name, edition.Selected, () =>
                {
                    if (!edition.Selected)
                    {
                        CancelTranslation();
                        Run(() => Engine.SelectEditionAsync(edition.Id));
                    }
                    ClosePanel();
                });
        }
        var chapters = _chapters.Chapters;
        Caption($"章节  ·  {chapters.Count}");
        if (chapters.Count == 0) Hint("该视频没有章节信息。");
        var current = chapters.LastOrDefault(c => c.Seconds <= snapshot.Position);
        foreach (var chapter in chapters)
            Option($"{Format.Time(chapter.Seconds)}    {chapter.Name}", current == chapter, () =>
            {
                Seek(chapter.Seconds);
                ClosePanel();
            });
    }

    private void EditRule(SkipRule? previous, string target)
    {
        var dialog = new Sheet(_ui, $"设置{target}片头片尾");
        var intro = Field((previous?.IntroSeconds ?? 0).ToString(), "片头秒数");
        var outro = Field((previous?.CreditsSeconds ?? 0).ToString(), "片尾秒数");
        dialog.Body.Children.Add(Labeled("片头时长（秒）", intro));
        dialog.Body.Children.Add(Labeled("片尾时长（秒）", outro));
        dialog.Hint("自定义时长优先于服务器标记。两项都填 0 将恢复默认识别。");
        var key = Entry.RuleKey;
        dialog.Submit("保存", _ =>
        {
            if (!int.TryParse(intro.Text, out int a) || !int.TryParse(outro.Text, out int b) ||
                a is < 0 or > 7200 || b is < 0 or > 7200 || _duration > 0 && a + b >= _duration)
                throw new ArgumentException("请填写合理的非负整数，片头片尾之和应小于片长。");
            if (a == 0 && b == 0) _app.Settings.SkipRules.Remove(key);
            else _app.Settings.SkipRules[key] = new(a, b);
            _app.Save();
            return Task.CompletedTask;
        });
        if (Prompt(dialog.ShowDialog) == true)
        {
            RebuildTimeline(State, rulesChanged: true);
            _cue = null;
            ClosePanel();
        }
    }

    private void QueueOptions()
    {
        ToggleSetting("自动播放下一项", Settings.AutoNext, v => Settings.AutoNext = v);
        if (Entry is { Source.Kind: SourceKind.Emby, Media.IsEpisode: true })
            ToggleSetting("预载下一集", Settings.PreloadNextEpisode, SetPreload);
        Add(Row(Btn("添加文件", () => OpenFiles(true), "ButtonBase", Glyph.Folder),
                Btn("添加链接", () => OpenStream(true), "ButtonBase", Glyph.Link).Space(left: 8)).Space(top: 10));
        Caption($"第 {_index + 1} 项  ·  共 {_items.Count} 项");
        int headerCount = _ui.DrawerItems.Children.Count;
        void Fill(int start)
        {
            while (_ui.DrawerItems.Children.Count > headerCount) _ui.DrawerItems.Children.RemoveAt(headerCount);
            if (start > 0) Option("上一组", false, () => Fill(start - 80), Glyph.Up);
            for (int i = start; i < Math.Min(start + 80, _items.Count); i++)
            {
                int index = i;
                var button = Option($"{i + 1}    {_items[i].Title}", i == _index, () =>
                {
                    if (index == _index && !_error) ClosePanel();
                    else Change(index);
                });
                if (i == _index) button.Loaded += (_, _) => button.BringIntoView();
            }
            if (start + 80 < _items.Count) Option("下一组", false, () => Fill(start + 80), Glyph.Down);
            _ui.DrawerScroll.ScrollToTop();
        }
        Fill(_index / 80 * 80);
    }

    private void PlaybackOptions()
    {
        void Apply() => Run(() => Engine.ApplyOptionsAsync(Settings));
        Caption("HDR 输出");
        Add(Choices(PlayerLabels.Hdr, (int)Settings.Hdr, i => { Settings.Hdr = (HdrMode)i; Apply(); }));
        _hdrHint = Txt(State.Diagnostics.HdrStatus, 12.5, "Muted", wrap: true).Space(top: 9, bottom: 7);
        Add(_hdrHint);
        Caption("视频解码");
        Add(Choices(PlayerLabels.Decoder, (int)Settings.Decoder, i => { Settings.Decoder = (DecoderMode)i; Apply(); }));
        Caption("画面比例");
        var aspect = Choices(["原始比例", "16 : 9", "4 : 3", "2.35 : 1"], _aspect,
            i => Run(async () =>
            {
                await Engine.SetAsync("video-aspect-override", AspectRatios[i]);
                _aspect = i;
            }));
        AutomationProperties.SetName(aspect, "画面比例");
        Add(aspect);
        ToggleSetting("自动连播", Settings.AutoNext, v => Settings.AutoNext = v);
        if (Entry is { Source.Kind: SourceKind.Emby, Media.IsEpisode: true })
            ToggleSetting("预载下一集", Settings.PreloadNextEpisode, SetPreload);
        Caption("更多");
        foreach (var (name, label, icon) in new[]
        {
            ("info", "播放信息", Glyph.Info), ("chapter", "章节与跳过", Glyph.Chapters), ("queue", "播放队列", Glyph.Queue),
            ("sub", "字幕", Glyph.Subtitle), ("audio", "音轨", Glyph.Headphones), ("comments", "弹幕", Glyph.Chat),
            ("speed", "播放速度", Glyph.Speed)
        }) Option(label, false, () => PanelFor(name), icon);
    }

    private void UpdateDiagnostics()
    {
        var state = State;
        var d = state.Diagnostics;
        var display = d.Display;
        void Line(string key, string? value)
        {
            if (!_stats.TryGetValue(key, out var text))
            {
                text = Txt("", 13.5, "Text", true, true);
                _stats[key] = text;
                Add(Column(Txt(key, 12, "Muted").Space(bottom: 3), text).Space(3, 6, 3, 8));
            }
            text.Text = string.IsNullOrWhiteSpace(value) ? "—" : value;
        }
        Line("来源", Format.Join(Entry.Source?.TypeName ?? (_session?.IsRemote == true ? "网络" : "本地"),
            _session?.Ticket == null ? null : _session.Ticket.Transcoding ? "服务器转码" : "原始码流"));
        if (_session?.IsRemote == true)
        {
            Line("缓冲进度", BufferDescription(state));
            Line("网速", _networkLabel);
            if (_session is { PlaybackThreads: > 1 } media)
            {
                string? reason = media.ParallelReason switch
                {
                    "RangeUnsupported" => "不支持分段",
                    "NoValidator" => "无法确认文件版本",
                    "RangeMismatch" => "分段响应不一致",
                    "Timeout" => "分段读取超时",
                    "ReadFailed" => "分段读取失败",
                    { } http when http.StartsWith("HTTP", StringComparison.Ordinal) => $"HTTP {http[4..]}",
                    _ => null
                };
                Line("播放线程", media.ParallelFallback ? Format.Join("已回退到单线程", reason) :
                    media.ParallelCompleted > 0 ? $"上限 {media.PlaybackThreads} · 并发峰值 {media.ParallelPeak}" :
                    $"上限 {media.PlaybackThreads} · 正在读取首段");
            }
            var disk = _session?.Buffer?.Disk;
            bool onDisk = disk?.Available == true;
            var storage = onDisk ? "磁盘" : disk?.Failed == true ? "磁盘不可用 · 内存" : "内存";
            long budget = onDisk ? disk!.CapacityBytes / 1048576 : Settings.DiskCache ? VideoCachePolicy.DecoderQueueMiB : Settings.CacheLimitMiB;
            Line("预读数据", Format.Join(storage, $"{state.Cache.Seconds:0.0} 秒",
                $"{state.Cache.Bytes / 1048576d:0.#} / {budget} MiB"));
            if (Settings.PreloadNextEpisode && Entry is { Source.Kind: SourceKind.Emby, Media.IsEpisode: true })
                Line("下一集预载", _preload?.Description ?? (_index + 1 >= _items.Count ? "暂无下一集" : "播放至 80% 后开始"));
        }
        var formats = PlaybackFormats.Identify(state, _session?.Ticket);
        if (formats != default || _stats.ContainsKey("片源格式")) Line("片源格式", Format.Join(formats.Video, formats.Audio));
        Line("视频", Format.Join(d.Resolution, d.Codec, d.Fps > 0 ? $"{d.Fps:0.###} fps" : null));
        Line("解码器 / 渲染器", Format.Join(d.Decoder, d.Renderer));
        Line("片源色彩", d.InputColor);
        Line("输出色彩", d.OutputColor);
        Line("HDR 策略", d.HdrStatus);
        if (d.MasteringPeak > 0 || d.MaxCll > 0 || _stats.ContainsKey("HDR 元数据"))
            Line("HDR 元数据", Format.Join(d.MasteringPeak > 0 ? $"母版峰值 {d.MasteringPeak:0} nit" : null,
                d.MaxCll > 0 ? $"MaxCLL {d.MaxCll:0}" : null, d.MaxFall > 0 ? $"MaxFALL {d.MaxFall:0}" : null));
        Line("Windows 显示器", display.Detected ?
            Format.Join(display.Name, display.HdrEnabled ? "HDR 开启" : "SDR", $"{display.BitsPerColor} bit",
                display.PeakNits > 0 ? $"峰值 {display.PeakNits:0} nit" : null) : "无法检测");
        if (d.AudioCodec.Length > 0 || _stats.ContainsKey("音轨编码")) Line("音轨编码", d.AudioCodec);
        Line("音频输出", d.AudioOutput);
        Line("丢帧", $"{d.DroppedFrames} 帧");
        if (_session?.Received is long received && received > 0) Line("接收数据", Format.Size(received));
        Line("内核", d.Version);
    }
}
