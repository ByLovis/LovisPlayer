using System.Windows.Automation;
using LovisPlayer.Playback;

namespace LovisPlayer.Desktop;

internal sealed partial class PlayerWindow
{
    private SpeechSettingsControls? _speechControls;
    private SpeechSettingsControls SpeechControls => _speechControls ??= new(_app);
    private CancellationTokenSource? _speechOperation;
    private CaptionSession? _speechSession;
    private bool _repairModel, _offerLoopback;
    private string _speechNote = "";
    private TextBlock? _speechStatus;
    private SubtitleTranslationOptions? _speechTranslationOptions;
    private CaptionTranslation? _speechTranslation;
    private bool SpeechTranslationEnabled => _speechTranslationOptions != null;

    private static PlaybackTrack? CurrentAudio(PlaybackSnapshot state) =>
        state.Tracks.FirstOrDefault(t => t.Type == "audio" && t.Selected);

    private string? _speechRestriction;
    private bool _speechAvailable;

    internal static string? AudioReadRestriction(PlaybackSnapshot state, MediaSession? media)
    {
        if (media?.Ticket?.Transcoding == true) return "当前使用服务器转码，无法预读原始音轨。";
        if (Path.GetExtension(media?.Address)?.Equals(".iso", StringComparison.OrdinalIgnoreCase) == true)
            return "光盘镜像无法预读音轨。";
        if (CurrentAudio(state)?.External == true) return "当前选择的是外置音轨，无法从视频缓存预读。";
        if (!state.CanReadTimeline) return "当前标题的时间轴无法与原始音轨对齐。";
        if (!state.Seekable || state.Duration <= 0) return "当前视频尚无可定位的时间轴。";
        if (media is { HasPlaybackBuffer: false } && FileLibrary.IsStream(media.Address))
            return "当前网络流尚无可共享的音频缓存。";
        return null;
    }

    private bool NeedsLoopback(PlaybackSnapshot state) => AudioReadRestriction(state, _session) != null;

    private void RefreshSpeechAvailability(PlaybackSnapshot state)
    {
        if (_panel != "speech" || _speechOperation != null || !state.Started || state.Seeking) return;
        if (_speechAvailable != (CurrentAudio(state) != null) ||
            _speechRestriction != AudioReadRestriction(state, _session)) RefreshSpeechOptions();
    }

    private void SpeechOptions()
    {
        var controls = SpeechControls;
        var model = controls.Model;
        bool installed = controls.Installed(model);
        bool running = _speechOperation != null;
        var state = State;
        _speechRestriction = AudioReadRestriction(state, _session);
        bool required = _speechRestriction != null;
        bool listen = _speechSession?.Listen ?? (required || controls.Preferences.PreferPlaybackAudio);
        bool available = _speechAvailable = !_loading && !_error && CurrentAudio(state) != null;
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
            if (listen)
                Hint("本次开启将读取本播放器及其子进程的输出声音。请保持有声播放并关闭音频直通。");
            var button = Btn(start, () =>
            {
                // A late buffer or track change must never silently opt the
                // user into loopback, or retain a stale forced selection.
                if (AudioReadRestriction(State, _session) != _speechRestriction)
                {
                    RefreshSpeechOptions();
                    return;
                }
                BeginSpeech(listen, !installed || _repairModel);
            }, "Primary");
            button.IsEnabled = available;
            Add(button);
            if (_offerLoopback && installed && !listen && available)
            {
                Hint("可改用 Windows 11 读取本播放器的输出声音。请保持有声播放并关闭音频直通。");
                Add(Btn("改用播放声音识别", () => BeginSpeech(true, false), "SoftAction"));
            }
        }
        SpeechTranslationControls();
        Caption("语音模型");
        var select = controls.ModelPicker(() =>
        {
            _repairModel = false;
            _speechNote = "";
            RefreshSpeechOptions();
        });
        select.IsEnabled = !running;
        Add(select);
        if (!running)
        {
            if (!installed || _repairModel) Hint("从 Hugging Face 下载校验后的模型。也可以导入同版本的 ggml-" + model.Id + ".bin。");
            Option("导入本地模型", false, () =>
            {
                var picker = SpeechSettingsControls.ImportPicker(model);
                if (Prompt(() => picker.ShowDialog(_ui)) == true) BeginSpeech(listen, false, picker.FileName);
            }, Glyph.Open);
        }
        Caption("识别语言");
        var language = controls.LanguagePicker();
        language.IsEnabled = !running;
        Add(language);

        void Preference(CheckBox toggle, bool available = true)
        {
            toggle.IsEnabled = !running && available;
            Add(Sides(Txt(AutomationProperties.GetName(toggle), 14, "Body"), toggle).Space(top: 8, bottom: 8));
        }
        Preference(controls.CpuOnly());
        Preference(controls.PlaybackAudio(RefreshSpeechOptions, required || running ? listen : null), !required);
        if (listen)
        {
            Hint(required ? _speechRestriction + "可在 Windows 11 使用播放声音识别，字幕会延迟几秒。"
                : "需要 Windows 11，字幕会延迟几秒。播放声音识别不缓存结果。");
        }
        else
        {
            Preference(controls.CacheResults());
            Hint(_session?.HasPlaybackStore == true
                ? "按视频缓冲范围识别，暂停时也会继续处理已缓冲的音频。"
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
        if (import == null && !listen && AudioReadRestriction(State, _session) is { } restriction)
        {
            SpeechStatus(restriction);
            RefreshSpeechOptions();
            return;
        }
        var operation = _speechOperation = CancellationTokenSource.CreateLinkedTokenSource(_itemLife.Token);
        _offerLoopback = false;
        var model = SpeechControls.Model;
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
            var models = SpeechControls.Models;
            string path = import != null ? await models.ImportAsync(model, import, progress, ct) :
                download ? await models.EnsureAsync(model, progress, ct) :
                await models.VerifyAsync(model, progress, ct);
            ct.ThrowIfCancellationRequested();
            _repairModel = false;
            if (import != null)
            {
                Note($"已导入 {model.Label}");
                return;
            }
            string language = SpeechControls.Language;
            int? edition = State.TimelineEdition;
            var session = _speechSession = new CaptionSession(audio, listen, Note, _app.Log, _loadId, edition);
            Note("正在准备识别…");
            RefreshSpeechOptions();
            SyncSpeech(State);
            ct.ThrowIfCancellationRequested();
            var cache = !listen && SpeechControls.Preferences.CacheResults ?
                await CaptionCache.CreateAsync(_app.Store.DirectoryPath, media, audio, model, language, ct, edition) : null;
            using var recognizer = new CaptionRecognizer(model, path, language, !SpeechControls.Preferences.CpuOnly);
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
        int? edition = state.TimelineEdition;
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
