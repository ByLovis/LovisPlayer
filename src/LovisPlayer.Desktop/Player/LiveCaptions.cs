using System.Windows.Automation;
using LovisPlayer.Playback;
using Microsoft.Win32;

namespace LovisPlayer.Desktop;

internal sealed partial class PlayerWindow
{
    private static readonly (string Label, string Code)[] SpeechLanguages =
    [
        ("自动检测", ""), ("中文", "zh"), ("英语", "en"), ("日语", "ja"), ("韩语", "ko"),
        ("粤语", "yue"), ("法语", "fr"), ("德语", "de"), ("西班牙语", "es"), ("俄语", "ru"),
        ("意大利语", "it"), ("葡萄牙语", "pt"), ("泰语", "th"), ("越南语", "vi")
    ];

    private CaptionModels? _speechModels;
    private CaptionModels SpeechModels => _speechModels ??= new(Path.Combine(_app.Store.DirectoryPath, "speech-models"));
    private CancellationTokenSource? _speechOperation;
    private CaptionSession? _speechSession;
    private int _modelIndex = -1, _speechLanguage;
    private bool _storeSpeech, _useCpu, _listen, _repairModel, _offerLoopback;
    private string _speechNote = "";
    private TextBlock? _speechStatus;
    private SubtitleTranslationOptions? _speechTranslationOptions;
    private CaptionTranslation? _speechTranslation;
    private bool SpeechTranslationEnabled => _speechTranslationOptions != null;

    private static PlaybackTrack? CurrentAudio(PlaybackSnapshot state) =>
        state.Tracks.FirstOrDefault(t => t.Type == "audio" && t.Selected);

    private bool NeedsLoopback(PlaybackSnapshot state) =>
        !state.Seekable || state.Duration <= 0 || state.Editions.Count > 1 ||
        _session is { HasPlaybackBuffer: false } media && FileLibrary.IsStream(media.Address) ||
        CurrentAudio(state)?.External == true || _session?.Ticket?.Transcoding == true ||
        Path.GetExtension(_session?.Address)?.Equals(".iso", StringComparison.OrdinalIgnoreCase) == true;

    private void SpeechOptions()
    {
        var models = CaptionModels.All;
        if (_modelIndex < 0)
        {
            _modelIndex = Enumerable.Range(0, models.Count).FirstOrDefault(i => File.Exists(SpeechModels.PathFor(models[i])), 1);
        }
        var model = models[_modelIndex];
        bool installed = File.Exists(SpeechModels.PathFor(model));
        bool running = _speechOperation != null;
        bool required = NeedsLoopback(State);
        bool listen = _speechSession?.Listen ?? (required || _listen);
        bool available = !_loading && !_error && CurrentAudio(State) != null;
        _speechStatus = Txt(_speechNote.Length != 0 ? _speechNote : available ?
            "本机识别原声，仅在本片开启。" : "等待可用音轨。", 13, "Body", wrap: true);
        AutomationProperties.SetName(_speechStatus, "实时字幕状态");
        Add(_speechStatus.Space(bottom: 12));
        if (running)
        {
            Add(Btn(_speechSession != null ? "关闭实时字幕" : "取消", () =>
            {
                StopSpeech("已关闭");
                RefreshSpeechOptions();
            }, "SoftAction"));
        }
        else
        {
            string start = !installed ? "下载模型并开启" : _repairModel ? "重新下载并开启" : "开启实时字幕";
            var button = Btn(start, () => BeginSpeech(listen, !installed || _repairModel), "Primary");
            button.IsEnabled = available;
            Add(button);
            if (_offerLoopback && installed && !listen && available)
            {
                Hint("可改用 Windows 11 读取本播放器的输出声音。请保持有声播放并关闭音频直通。");
                Add(Btn("改用播放声音识别", () =>
                {
                    _listen = true;
                    BeginSpeech(true, false);
                }, "SoftAction"));
            }
        }
        SpeechTranslationControls();
        Caption("语音模型");
        var select = Choices(models.Select(m => $"{m.Label}  ·  {m.Bytes / 1048576d:0} MiB" +
            (File.Exists(SpeechModels.PathFor(m)) ? "  已安装" : "")), _modelIndex, i =>
            {
                _modelIndex = i;
                _repairModel = false;
                _speechNote = "";
                RefreshSpeechOptions();
            });
        AutomationProperties.SetName(select, "语音模型");
        select.IsEnabled = !running;
        Add(select);
        if (!running)
        {
            if (!installed || _repairModel) Hint("从 Hugging Face 下载校验后的模型。也可以导入同版本的 ggml-" + model.Id + ".bin。");
            Option("导入本地模型", false, () =>
            {
                var picker = new OpenFileDialog { Filter = $"GGML 模型|ggml-{model.Id}.bin|模型文件|*.bin" };
                if (Prompt(() => picker.ShowDialog(_ui)) == true) BeginSpeech(listen, false, picker.FileName);
            }, Glyph.Open);
        }
        Caption("识别语言");
        var language = Choices(SpeechLanguages.Select(l => l.Label), _speechLanguage, i => _speechLanguage = i);
        language.IsEnabled = !running;
        AutomationProperties.SetName(language, "识别语言");
        Add(language);
        ToggleSetting("仅使用 CPU", _useCpu, value => _useCpu = value).IsEnabled = !running;
        if (!required)
        {
            ToggleSetting("直接识别播放声音", listen, value =>
            {
                _listen = value;
                RefreshSpeechOptions();
            }).IsEnabled = !running;
        }
        if (listen)
        {
            Hint("通过 Windows 11 读取本播放器及其子进程的输出声音，字幕会延迟几秒。请保持有声播放，关闭音频直通。");
        }
        else
        {
            ToggleSetting("缓存识别结果", _storeSpeech, value => _storeSpeech = value).IsEnabled = !running;
            Hint(_session?.HasPlaybackStore == true
                ? "按视频实际缓冲范围识别。暂停时仍会处理已缓冲内容，开启翻译后可能产生接口费用。"
                : "最多预读约 2 分钟。暂停时最多处理当前及后两段。");
        }
        Hint("与影片字幕独立显示。可在字幕面板调整字号。");
        Option("返回字幕", false, () => PanelFor("sub"), Glyph.Back);
    }

    private void RefreshSpeechOptions()
    {
        if (_panel != "speech" || _closing) return;
        ClearDrawer();
        SpeechOptions();
    }

    private void SpeechStatus(string text)
    {
        _speechNote = text;
        if (_panel == "speech" && _speechStatus != null) _speechStatus.Text = text;
    }

    private void ResetSpeech()
    {
        StopSpeech("");
        _offerLoopback = false;
        _listen = false;
        _storeSpeech = false;
    }

    // Consent is scoped to this item and this exact service configuration.
    // A track change may restart recognition, but never restart online translation.
    private void SetSpeechTranslation(bool enabled)
    {
        if (_closing || _loading || _error || _itemLife == null) return;
        if (enabled && _app.Settings.SubtitleTranslation is { Configured: true } options)
        {
            SpeechTranslationStatus("");
            _speechTranslationOptions = options;
        }
        else
            ClearSpeechTranslation();
        if (_speechSession != null) SyncSpeech(State);
        RefreshSpeechOptions();
    }

    private void OnSpeechTranslationConfigured()
    {
        SetSpeechTranslation(false);
    }

    private void ReportSpeechTranslation(string text, bool failed)
    {
        if (failed) _app.Log.Write(DiagnosticEvent.SpeechTranslationError, _loadId, position: State.Position);
        if (failed)
        {
            // Leave recognition running. The switch now accurately reflects that
            // no further requests will be sent until the viewer chooses to retry.
            var source = _speechText?.Text;
            ClearSpeechTranslation();
            ShowSpeech(source);
            if (_panel != "speech") Message("实时字幕翻译已暂停，继续显示原文。");
        }
        SpeechTranslationStatus(text, failed);
        if (failed) RefreshSpeechOptions();
    }

    private void ClearSpeechTranslation()
    {
        _speechTranslationOptions = null;
        _speechTranslation?.Dispose();
        _speechTranslation = null;
        ResetSpeechView();
    }

    private void StopSpeech(string reason)
    {
        _speechOperation?.Cancel();
        _speechOperation = null;
        _speechSession = null;
        ClearSpeechTranslation();
        SpeechStatus(reason);
    }

    private void BeginSpeech(bool listen, bool download, string? import = null)
    {
        if (_speechOperation != null || _itemLife == null || _session == null || _closing || _loading || _error) return;
        if (CurrentAudio(State) is not { } audio) { SpeechStatus("没有选中的音轨。"); return; }
        if (import == null && !listen && NeedsLoopback(State))
        {
            SpeechStatus("当前音轨无法预读，请使用播放声音识别。");
            RefreshSpeechOptions();
            return;
        }
        var operation = _speechOperation = CancellationTokenSource.CreateLinkedTokenSource(_itemLife.Token);
        _offerLoopback = false;
        var model = CaptionModels.All[_modelIndex];
        string action = import != null ? "正在导入" : download ? "正在下载" : "正在校验";
        SpeechStatus($"{action} {model.Label}…");
        RefreshSpeechOptions();
        TrackCleanup(RecognizeAsync(operation, _session, audio, model, listen, action, download, import));
    }

    private async Task RecognizeAsync(CancellationTokenSource operation, MediaSession media, PlaybackTrack audio,
        CaptionModel model, bool listen, string action, bool download, string? import)
    {
        var ct = operation.Token;
        void Note(string message)
        {
            if (_speechOperation == operation && !ct.IsCancellationRequested) SpeechStatus(message);
        }
        var progress = new Progress<double>(n =>
        {
            if (_speechSession == null) Note($"{action} {model.Label}  ·  {n:P0}");
        });
        try
        {
            string path = import != null ? await SpeechModels.ImportAsync(model, import, progress, ct) :
                download ? await SpeechModels.EnsureAsync(model, progress, ct) :
                await SpeechModels.VerifyAsync(model, progress, ct);
            ct.ThrowIfCancellationRequested();
            _repairModel = false;
            if (import != null)
            {
                Note($"已导入 {model.Label}");
                return;
            }
            string language = SpeechLanguages[_speechLanguage].Code;
            var session = _speechSession = new CaptionSession(audio, listen, Note, _app.Log, _loadId);
            Note("正在准备识别…");
            RefreshSpeechOptions();
            SyncSpeech(State);
            ct.ThrowIfCancellationRequested();
            var cache = !listen && _storeSpeech ?
                await CaptionCache.CreateAsync(_app.Store.DirectoryPath, media, audio, model, language, ct) : null;
            using var recognizer = new CaptionRecognizer(model, path, language, !_useCpu);
            long load = _loadId;
            _app.Log.Write(DiagnosticEvent.SpeechStarted, load, position: State.Position);
            try { await session.RunAsync(media.Address, recognizer, cache, ct, media); }
            finally { _app.Log.Write(DiagnosticEvent.SpeechStopped, load); }
        }
        catch (Exception) when (ct.IsCancellationRequested) { }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            _app.Log.Write(DiagnosticEvent.SpeechError, _loadId, position: State.Position, error: error,
                code: (error as MpvException)?.ErrorCode);
            if (_speechSession == null && import == null && error is InvalidDataException) _repairModel = true;
            _offerLoopback = _speechSession?.Listen == false && error is InvalidDataException or MpvException or IOException or TimeoutException;
            string reason = error switch
            {
                InvalidDataException or NotSupportedException or TimeoutException => error.Message,
                HttpRequestException or OperationCanceledException => "下载模型超时或网络不可用，请重试或导入本地模型。",
                UnauthorizedAccessException => "无法访问模型目录，请检查权限。",
                MpvException mpv => $"{mpv.Message}（mpv {mpv.ErrorCode}）可尝试「直接识别播放声音」。",
                _ => "实时字幕启动失败，请检查模型文件和运行库，或尝试仅使用 CPU。"
            };
            Note(reason);
            if (_panel != "speech") Message(reason);
        }
        finally
        {
            if (_speechOperation == operation)
            {
                _speechOperation = null;
                _speechSession = null;
                // Import only installs a model. It doesn't start a recognition session.
                if (import == null) ClearSpeechTranslation();
                RefreshSpeechOptions();
            }
            operation.Dispose();
        }
    }

    private void SyncSpeech(PlaybackSnapshot state)
    {
        if (_speechSession is not { } session || _speechOperation is not { IsCancellationRequested: false } operation) return;
        int? edition = state.Editions.Count > 1 ? state.Editions.FirstOrDefault(e => e.Selected)?.Id : null;
        var audio = CurrentAudio(state);
        if (edition != _editionId || audio == null || !session.Matches(audio) || (!session.Listen && NeedsLoopback(state)))
        {
            const string note = "音轨已变化，请重新开启实时字幕。";
            StopSpeech(note);
            // Never escalate from file reading to output capture without a new user action.
            if (audio != null && edition == _editionId && (session.Listen || !NeedsLoopback(state)))
            {
                BeginSpeech(session.Listen, false);
                return;
            }
            Message(note);
            RefreshSpeechOptions();
            return;
        }
        if (_speechTranslationOptions is { } options)
        {
            if (!ReferenceEquals(options, _app.Settings.SubtitleTranslation))
            {
                ClearSpeechTranslation();
                RefreshSpeechOptions();
            }
            else
            {
                _speechTranslation ??= new CaptionTranslation(_app.Translator, options,
                    SubtitleTranslationDialog.UiLanguage(this), ReportSpeechTranslation, operation.Token, _app.Log, _loadId);
            }
        }
        bool seeking = state.Seeking || _pendingSeek != null || _dragging;
        var text = session.Update(state, seeking, _audioDelay + _subtitleDelay, _speechTranslation);
        DrawSpeech(text, session.Translated);
    }
}
