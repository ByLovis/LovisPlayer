using System.Globalization;
using System.Text;
using LovisPlayer.Core;
using Native = LovisPlayer.Playback.MpvNative;

namespace LovisPlayer.Playback;

public sealed partial class MpvPlayer
{
    private sealed record SubtitlePair(int Id, int SourceId, Dictionary<string, string> Original);

    public Task<SubtitleCue[]> ReadExternalSubtitlesAsync(long loadId, int sourceId, CancellationToken ct) => Invoke(() =>
    {
        ct.ThrowIfCancellationRequested();
        var load = RequireSubtitle(loadId, sourceId);
        if (!_state.Tracks.Any(t => t.Type == "sub" && t.Id == sourceId && t.External))
            throw new InvalidDataException("无法读取这条外挂字幕。");
        // External text demuxers preload the entire track. During refresh the original is secondary.
        return SubtitleReader.Lines(_handle, load.Translation != null);
    });

    private LoadRequest RequireSubtitle(long loadId, int sourceId)
    {
        if (!_state.Loaded || _state.LoadId != loadId || _current is not { } load ||
            !int.TryParse(Native.Get(_handle, "sid"), out int sid) ||
            (load.Translation is { } pair ? pair.Id != sid || pair.SourceId != sourceId ||
                Native.Number(_handle, "secondary-sid") != sourceId : sid != sourceId))
            throw new OperationCanceledException();
        return load;
    }

    // Make the change in one worker turn. Only the new, already validated in-memory track is
    // added synchronously. The source, network service and disk never block the playback worker.
    public async Task ApplyTranslationAsync(long loadId, int sourceId, IReadOnlyList<SubtitleCue> cues,
        string[] translations, string language, CancellationToken ct)
    {
        string file = await Task.Run(() => TranslationAss(cues, translations), ct).ConfigureAwait(false);
        await Invoke(() =>
        {
            ct.ThrowIfCancellationRequested();
            var load = RequireSubtitle(loadId, sourceId);
            var prior = load.Translation;
            var previous = new Dictionary<string, string>();
            foreach (string option in new[] { "sid", "secondary-sid", "sub-ass-override", "secondary-sub-ass-override",
                         "sub-ass-force-margins", "sub-ass-scale-with-window",
                         "sub-color", "sub-margin-y", "sub-pos", "secondary-sub-pos", "secondary-sub-scale", "secondary-sub-delay" })
                previous[option] = Native.Get(_handle, option) ?? throw new MpvException(-10);
            string title = $"AI 翻译 · {language}";
            int count = (int)Native.Number(_handle, "track-list/count");
            Native.Execute(_handle, "sub-add", "memory://" + file, "auto", title, language);
            // An asynchronous sidecar may have arrived between the count and sub-add.
            int id = 0;
            for (int i = (int)Native.Number(_handle, "track-list/count") - 1; i >= count; i--)
            {
                if (Native.Get(_handle, $"track-list/{i}/type") != "sub" ||
                    Native.Get(_handle, $"track-list/{i}/title") != title) continue;
                id = (int)Native.Number(_handle, $"track-list/{i}/id");
                break;
            }
            if (id <= 0) throw new MpvException(-12, "无法载入翻译字幕。");
            try
            {
                ct.ThrowIfCancellationRequested();
                if (prior == null)
                {
                    Local("sub-ass-override", "scale");
                    Local("secondary-sub-ass-override", "strip");
                    // Both lanes must agree on the height and baseline, even with letterboxing.
                    Local("sub-ass-force-margins", "yes");
                    Local("sub-ass-scale-with-window", "yes");
                    Local("sub-color", "#FFED34");
                    Local("sub-margin-y", "0");
                    string position = Math.Clamp(Native.Number(_handle, "sub-pos"), 40, 100)
                        .ToString(CultureInfo.InvariantCulture);
                    Local("sub-pos", position);
                    Local("secondary-sub-pos", position);
                    Local("secondary-sub-scale", Native.Get(_handle, "sub-scale") ?? "1");
                    Local("secondary-sub-delay", Native.Get(_handle, "sub-delay") ?? "0");
                }
                Local("sid", id.ToString(CultureInfo.InvariantCulture));
                if (prior == null) Local("secondary-sid", sourceId.ToString(CultureInfo.InvariantCulture));
                load.Translation = new(id, sourceId, prior?.Original ?? previous);
            }
            catch
            {
                RestoreSubtitles(previous);
                RemoveTranslation(id);
                throw;
            }
            if (prior != null) RemoveTranslation(prior.Id);
            _tracksDirty = _notifyImmediately = true;
            FlushState();
        }).ConfigureAwait(false);
    }

    public Task ClearTranslationAsync(long loadId) => Invoke(() =>
    {
        if (_state.LoadId != loadId || !_state.Loaded || _current?.Translation is not { } pair) return;
        RestoreSubtitles(pair.Original);
        _current.Translation = null;
        RemoveTranslation(pair.Id);
        _tracksDirty = _notifyImmediately = true;
        FlushState();
    });

    private void Local(string name, string value) => Native.Check(Native.Set(_handle, "file-local-options/" + name, value));

    private void RestoreSubtitles(Dictionary<string, string> previous)
    {
        // A track cannot be selected into both lanes. Free the original before moving it back.
        Local("secondary-sid", "no");
        foreach (var (name, value) in previous) Local(name, value);
    }

    private void RemoveTranslation(int id) =>
        Native.Execute(_handle, "sub-remove", id.ToString(CultureInfo.InvariantCulture));

    internal static string TranslationAss(IReadOnlyList<SubtitleCue> cues, string[] translations)
    {
        SubtitleCue.Validate(cues);
        if (translations.Length != cues.Count || translations.Any(t => string.IsNullOrWhiteSpace(t) ||
            t.Length > SubtitleCue.MaxLength || t.Contains('\0'))) throw new InvalidDataException("翻译字幕不完整。");
        var file = new StringBuilder("""
            [Script Info]
            ScriptType: v4.00+
            PlayResX: 1280
            PlayResY: 720
            WrapStyle: 0
            ScaledBorderAndShadow: yes

            [V4+ Styles]
            Format: Name,Fontname,Fontsize,PrimaryColour,SecondaryColour,OutlineColour,BackColour,Bold,Italic,Underline,StrikeOut,ScaleX,ScaleY,Spacing,Angle,BorderStyle,Outline,Shadow,Alignment,MarginL,MarginR,MarginV,Encoding
            Style: Default,Microsoft YaHei UI,52,&H00F9F8F6,&H00FFFFFF,&H20000000,&H80000000,0,0,0,0,100,100,0,0,1,2,1.5,2,19,19,0,1
            Style: Space,Microsoft YaHei UI,38,&HFFFFFFFF,&HFFFFFFFF,&HFF000000,&HFF000000,0,0,0,0,100,100,0,0,1,0,0,2,19,19,0,1

            [Events]
            Format: Layer,Start,End,Style,Name,MarginL,MarginR,MarginV,Effect,Text

            """);
        static string Time(int cs) => FormattableString.Invariant($"{cs / 360000}:{cs / 6000 % 60:00}:{cs / 100 % 60:00}.{cs % 100:00}");
        // ASS has centisecond precision. Split overlapping cues at each boundary so a second
        // speaker or sign cannot collide with the original dialogue on the other track.
        static int Cs(int ms) => ms / 10 + (ms % 10 >= 5 ? 1 : 0);
        var changes = new List<(int Time, int Cue, bool Start)>(cues.Count * 2);
        for (int i = 0; i < cues.Count; i++)
        {
            int start = Cs(cues[i].StartMs);
            changes.Add((start, i, true));
            changes.Add((Math.Max(start + 1, Cs(cues[i].EndMs)), i, false));
        }
        var active = new SortedSet<int>();
        int previous = 0;
        foreach (var (time, index, start) in changes.OrderBy(x => x.Time))
        {
            if (time > previous && active.Count > 0)
            {
                if (active.Count > 64 || file.Length > 16_000_000)
                    throw new InvalidDataException("重叠字幕或排版数据过多，请换一条文字字幕。");
                file.Append("Dialogue: 0,").Append(Time(previous)).Append(',').Append(Time(time)).Append(",Default,,0,0,0,,");
                file.AppendJoin(@"\N", active.Select(i => Plain(translations[i])));
                // The real second track paints the original. Reserve its wrapped height in the
                // same font so long lines and zoom do not cover the translation.
                file.Append(@"\N{\rSpace\alpha&HFF&}").AppendJoin(@"\N", active.Select(i => Plain(cues[i].Text))).AppendLine();
            }
            if (start) active.Add(index);
            else active.Remove(index);
            previous = time;
        }
        return file.ToString();
    }

    private static string Plain(string value)
    {
        // Escape before introducing our own ASS tags. An arbitrary dialogue line cannot set
        // the position, inject another event or change the style of subsequent lines.
        string text = value.Replace('\\', '＼').Replace('{', '｛').Replace('}', '｝').ReplaceLineEndings(@"\N");
        if (text.Length <= 8) return text;
        // Native ASS wraps only at spaces. A nearly zero-width space provides a soft break
        // for unspaced CJK dialogue without forcing a fixed line length at normal zoom.
        static bool Cjk(char c) => c is >= '\u3040' and <= '\u30ff' or >= '\u3400' and <= '\u9fff'
            or >= '\uac00' and <= '\ud7af' or >= '\uf900' and <= '\ufaff';
        StringBuilder? wrapped = null;
        int offset = 0, run = 0;
        for (int i = 1; i < text.Length; i++)
        {
            run = Cjk(text[i - 1]) ? run + 1 : 0;
            if (!Cjk(text[i]) || run < 2 && !"，。！？、：；…）】》」』".Contains(text[i - 1])) continue;
            wrapped ??= new(text.Length);
            wrapped.Append(text, offset, i - offset).Append(@"{\fscx1} {\fscx100}");
            offset = i;
            run = 0;
        }
        return wrapped?.Append(text, offset, text.Length - offset).ToString() ?? text;
    }
}
