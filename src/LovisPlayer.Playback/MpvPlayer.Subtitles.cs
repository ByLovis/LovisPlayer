using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using LovisPlayer.Core;
using Layout = LovisPlayer.Playback.BilingualSubtitleLayout;
using Native = LovisPlayer.Playback.MpvNative;

namespace LovisPlayer.Playback;

public sealed partial class MpvPlayer
{
    private sealed record SubtitlePair(int Id, int SourceId, Dictionary<string, string> Original,
        string Language, byte[] Digest);
    private bool? _hasSubtitleLines;

    public Task<SubtitleCue[]> ReadDecodedSubtitlesAsync(long loadId, int sourceId, CancellationToken ct) => Invoke(() =>
    {
        ct.ThrowIfCancellationRequested();
        RequireSubtitle(loadId, sourceId);
        var cues = SubtitleReader.Lines(_handle, allowEmpty: true);
        if (cues.Length != 0)
        {
            _hasSubtitleLines = true;
            return cues;
        }

        // An empty array is normal before the first dialogue or after a seek.
        // Check capabilities only on an empty read, not on every snapshot.
        _hasSubtitleLines ??= Native.Read(_handle, "property-list", node =>
            node.ConvertArray((item, _) => item.Text).Contains("sub-lines"));
        if (_hasSubtitleLines == false || !Native.Flag(_handle, "seeking") &&
            !string.IsNullOrWhiteSpace(Native.Get(_handle, "sub-text")))
            throw new NotSupportedException("播放内核无法提供当前字幕的时间轴。");
        return cues;
    });

    public Task<SubtitleCue[]> ReadExternalSubtitlesAsync(long loadId, int sourceId, CancellationToken ct) => Invoke(() =>
    {
        ct.ThrowIfCancellationRequested();
        RequireSubtitle(loadId, sourceId);
        if (!_state.Tracks.Any(t => t.Type == "sub" && t.Id == sourceId && t.External))
            throw new InvalidDataException("无法读取这条外挂字幕。");
        // External text demuxers preload the entire track.
        return SubtitleReader.Lines(_handle);
    });

    private LoadRequest RequireSubtitle(long loadId, int sourceId)
    {
        if (!_state.Loaded || _state.LoadId != loadId || _current is not { } load ||
            !int.TryParse(Native.Get(_handle, "sid"), out int sid) ||
            sid != sourceId || load.Translation is { } pair &&
            (pair.SourceId != sourceId || Native.Number(_handle, "secondary-sid") != pair.Id))
            throw new OperationCanceledException();
        return load;
    }

    // Make the change in one worker turn. Only the new, already validated in-memory track is
    // added synchronously. The source, network service and disk never block the playback worker.
    public async Task ApplyTranslationAsync(long loadId, int sourceId, IReadOnlyList<SubtitleCue> cues,
        string[] translations, string language, CancellationToken ct, bool partial = false)
    {
        var (file, digest) = await Task.Run(() =>
        {
            string ass = TranslationAss(cues, translations, partial);
            ct.ThrowIfCancellationRequested();
            return (ass, SHA256.HashData(MemoryMarshal.AsBytes(ass.AsSpan())));
        }, ct).ConfigureAwait(false);
        await Invoke(() =>
        {
            ct.ThrowIfCancellationRequested();
            var load = RequireSubtitle(loadId, sourceId);
            var prior = load.Translation;
            if (prior != null && prior.Language == language && prior.Digest.AsSpan().SequenceEqual(digest)) return;
            var original = prior?.Original ?? new Dictionary<string, string>();
            if (prior == null)
            {
                foreach (string option in new[] { "secondary-sid", "secondary-sub-ass-override", "secondary-sub-visibility", "sub-visibility",
                             "sub-ass-force-margins", "sub-ass-scale-with-window",
                             "sub-margin-y", "secondary-sub-pos", "secondary-sub-scale", "secondary-sub-delay" })
                    original[option] = Native.Get(_handle, option) ?? throw new MpvException(-10);
            }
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
            bool changing = false;
            try
            {
                ct.ThrowIfCancellationRequested();
                changing = true;
                if (prior == null)
                {
                    // Never deselect and reselect the embedded subtitle. That
                    // can make mpv refresh-seek and discard the entire video queue.
                    // Only the in-memory ASS changes. Keep reading sub-lines on sid.
                    Local("secondary-sub-ass-override", "scale");
                    Local("sub-visibility", "no");
                    Local("secondary-sub-visibility", original["sub-visibility"]);
                    Local("sub-ass-force-margins", "no");
                    Local("sub-ass-scale-with-window", "no");
                    Local("sub-margin-y", "0");
                    int placement = (int)Math.Round(Native.Number(_handle, "sub-pos"));
                    string position = Math.Clamp(Layout.Position(placement), 40, 100)
                        .ToString(CultureInfo.InvariantCulture);
                    Local("secondary-sub-pos", position);
                    Local("secondary-sub-scale", Native.Get(_handle, "sub-scale") ?? "1");
                    Local("secondary-sub-delay", Native.Get(_handle, "sub-delay") ?? "0");
                }
                Local("secondary-sid", id.ToString(CultureInfo.InvariantCulture));
                ct.ThrowIfCancellationRequested();
                load.Translation = new(id, sourceId, original, language, digest);
            }
            catch
            {
                try
                {
                    if (changing && prior == null) RestoreSubtitles(original);
                    else if (changing && prior != null) Local("secondary-sid", prior.Id.ToString(CultureInfo.InvariantCulture));
                }
                finally { RemoveTranslation(id); }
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
        // The visibility shortcut controls only the combined track during translation.
        pair.Original["sub-visibility"] = Native.Get(_handle, "secondary-sub-visibility") ?? "yes";
        if (pair.Original["sub-visibility"] == "no") pair.Original["secondary-sub-visibility"] = "no";
        RestoreSubtitles(pair.Original);
        _current.Translation = null;
        RemoveTranslation(pair.Id);
        _tracksDirty = _notifyImmediately = true;
        FlushState();
    });

    private void Local(string name, string value) => Native.Check(Native.Set(_handle, "file-local-options/" + name, value));

    private void RestoreSubtitles(Dictionary<string, string> previous)
    {
        foreach (var (name, value) in previous) Local(name, value);
    }

    private void RemoveTranslation(int id) =>
        Native.Execute(_handle, "sub-remove", id.ToString(CultureInfo.InvariantCulture));

    private static string TranslationStyle(string name, int size, string rgb, double outline)
    {
        // ASS stores opaque colors as &H00BBGGRR. Keep decimals independent of the Windows locale.
        string bgr = string.Concat(rgb.AsSpan(5, 2), rgb.AsSpan(3, 2), rgb.AsSpan(1, 2));
        return FormattableString.Invariant($"Style: {name},{Layout.Font},{size},&H00{bgr},&H00FFFFFF,&H30000000,&HFF000000,{(Layout.Bold ? -1 : 0)},0,0,0,100,100,0,0,1,{outline},0,2,{Layout.SideMargin},{Layout.SideMargin},0,1");
    }

    internal static string TranslationAss(IReadOnlyList<SubtitleCue> cues, string[] translations, bool partial = false)
    {
        SubtitleCue.Validate(cues);
        if (translations.Length != cues.Count || translations.Any(t => string.IsNullOrEmpty(t) ? !partial :
            t.Length > SubtitleCue.MaxLength || string.IsNullOrWhiteSpace(t) || t.Contains('\0')))
            throw new InvalidDataException("翻译字幕不完整。");
        var file = new StringBuilder($"""
            [Script Info]
            ScriptType: v4.00+
            PlayResX: {Layout.CanvasWidth}
            PlayResY: {Layout.CanvasHeight}
            WrapStyle: 0
            ScaledBorderAndShadow: yes

            [V4+ Styles]
            Format: Name,Fontname,Fontsize,PrimaryColour,SecondaryColour,OutlineColour,BackColour,Bold,Italic,Underline,StrikeOut,ScaleX,ScaleY,Spacing,Angle,BorderStyle,Outline,Shadow,Alignment,MarginL,MarginR,MarginV,Encoding
            {TranslationStyle("Default", Layout.TargetHeight, Layout.TargetColor, 1.4)}
            {TranslationStyle("Source", Layout.SourceHeight, Layout.SourceColor, 1.15)}

            [Events]
            Format: Layer,Start,End,Style,Name,MarginL,MarginR,MarginV,Effect,Text

            """);
        static string Time(int cs) => FormattableString.Invariant($"{cs / 360000}:{cs / 6000 % 60:00}:{cs / 100 % 60:00}.{cs % 100:00}");
        // Split overlapping cues at centisecond boundaries. A single event groups all
        // translations above all originals, even for simultaneous speakers or signs.
        static int Cs(int ms) => ms / 10 + (ms % 10 >= 5 ? 1 : 0);
        var changes = new List<(int Time, int Cue, bool Start)>(cues.Count * 2);
        for (int i = 0; i < cues.Count; i++)
        {
            int start = Cs(cues[i].StartMs);
            changes.Add((start, i, true));
            changes.Add((Math.Max(start + 1, Cs(cues[i].EndMs)), i, false));
        }
        var active = new SortedSet<int>();
        // Only collapse duplicate renditions of the same *currently active* dialogue.
        // Distinct speakers may translate to the same phrase, and a later repeat is a new cue.
        var rows = new OrderedDictionary<string, (string Source, string? Target)>(StringComparer.Ordinal);
        int previous = 0;
        foreach (var (time, index, start) in changes.OrderBy(x => x.Time))
        {
            if (time > previous && active.Count > 0)
            {
                if (active.Count > 64 || file.Length > 16_000_000)
                    throw new InvalidDataException("重叠字幕或排版数据过多，请换一条文字字幕。");
                rows.Clear();
                foreach (int i in active)
                {
                    string key = SubtitleCue.NormalizeText(cues[i].Text);
                    if (rows.TryGetValue(key, out var existing) && existing.Target != null) continue;
                    string target = translations[i];
                    if (!string.IsNullOrEmpty(target) && SubtitleCue.NormalizeText(target) != key)
                        rows[key] = (cues[i].Text, target);
                    else
                        rows.TryAdd(key, (cues[i].Text, null));
                }
                file.Append("Dialogue: 0,").Append(Time(previous)).Append(',').Append(Time(time)).Append(",Default,,0,0,0,,");
                bool translated = false;
                foreach (var row in rows.Values)
                {
                    if (row.Target == null) continue;
                    if (translated) file.Append(@"\N");
                    file.Append(Plain(row.Target));
                    translated = true;
                }
                // Pending cues show the original alone, without a blank translation row.
                if (translated) file.Append(@"\N{\rSource}");
                file.AppendJoin(@"\N", rows.Values.Select(row => Plain(row.Source))).AppendLine();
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
        string text = value.Trim().Replace('\\', '＼').Replace('{', '｛').Replace('}', '｝').ReplaceLineEndings("\n");
        if (text.Contains('\n'))
            text = string.Join(@"\N", text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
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
