using System.Globalization;
using System.Runtime.InteropServices;
using LovisPlayer.Core;
using Native = LovisPlayer.Playback.MpvNative;

namespace LovisPlayer.Playback;

public readonly record struct BufferedSubtitleWindow(SubtitleCue[] Cues, double ThroughSeconds, long MissingOffset);

/// <summary>Read a text track independently of the live player's playback clock and demuxer.</summary>
public static class SubtitleReader
{
    // Interleaved subtitles in sub-lines only cover the packets seen so far. A separate demuxer
    // selects just this stream. A tiny generated frame gives libmpv a clock without decoding AV.
    public static Task<SubtitleCue[]> ReadFileAsync(string path, int subtitleId, CancellationToken ct, int? edition = null) =>
        Task.Run(() => ReadFile(path, subtitleId, ct, edition, null), ct);

    /// <summary>Return cues intersecting [start, start + duration), in seconds, preserving media timestamps.</summary>
    public static Task<SubtitleCue[]> ReadWindowAsync(string path, int subtitleId, CancellationToken ct,
        int? edition, double start, double duration, int? ffmpegIndex = null)
    {
        var window = CheckedWindow(start, duration, ffmpegIndex);
        return Task.Run(() => ReadFile(path, subtitleId, ct, edition, window), ct);
    }

    /// <summary>Decode only bytes already held by the playing resource. A returned window can be partial.</summary>
    public static async Task<SubtitleCue[]> ReadBufferedAsync(PlaybackBytes buffered, int sid, double start, double seconds,
        CancellationToken ct, int? ffmpegIndex = null, int? edition = null, double mediaDuration = 0) =>
        (await ReadBufferedWindowAsync(buffered, sid, start, seconds, ct, ffmpegIndex, edition, mediaDuration)
            .ConfigureAwait(false)).Cues;

    // A sparse subtitle can have minutes of silence. Track the unpaced decoder's actual
    // progress separately from the last line and from harmless missing index probes.
    public static Task<BufferedSubtitleWindow> ReadBufferedWindowAsync(PlaybackBytes buffered, int sid, double start, double seconds,
        CancellationToken ct, int? ffmpegIndex = null, int? edition = null, double mediaDuration = 0)
    {
        ArgumentNullException.ThrowIfNull(buffered);
        var window = CheckedWindow(start, seconds, ffmpegIndex);
        return Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            long length = buffered.Length;
            if (length <= 0 || buffered.Copy(0, stackalloc byte[1]) == 0) throw new PlaybackBufferMissException(0);
            var stream = new Native.ReadOnlyStream(buffered, ct);
            try
            {
                double through = start;
                var cues = ReadFile(null, sid, ct, edition, window, stream, position => through = position, mediaDuration);
                ct.ThrowIfCancellationRequested();
                if (buffered.Length != length) throw new PlaybackBufferMissException(0);
                return new BufferedSubtitleWindow(cues, Math.Clamp(through, start, window.End), stream.MissingOffset);
            }
            catch (Exception e) when (e is MpvException or InvalidDataException or ServiceException)
            {
                ct.ThrowIfCancellationRequested();
                if (stream.MissingOffset >= 0) throw new PlaybackBufferMissException(stream.MissingOffset, e);
                if (e is InvalidDataException) throw;
                throw new InvalidDataException("无法从播放缓存读取所选字幕。", e);
            }
        }, ct);
    }

    private static Window CheckedWindow(double start, double duration, int? ffmpegIndex)
    {
        if (!double.IsFinite(start) || start < 0) throw new ArgumentOutOfRangeException(nameof(start));
        if (!double.IsFinite(duration) || duration is < .001 or > 600 || start + duration > int.MaxValue / 1000d)
            throw new ArgumentOutOfRangeException(nameof(duration));
        return new(start, duration, ffmpegIndex);
    }

    private readonly record struct Window(double Start, double Duration, int? FfmpegIndex)
    {
        public double End => Start + Duration;
    }

    private static SubtitleCue[] ReadFile(string? path, int subtitleId, CancellationToken ct, int? edition, Window? window,
        Native.ReadOnlyStream? stream = null, Action<double>? report = null, double mediaDuration = 0)
    {
        ct.ThrowIfCancellationRequested();
        var file = stream == null ? PlaybackInput.Resolve(path!) : null;
        if (file?.IsDisc == true || subtitleId <= 0) throw new InvalidDataException("请载入独立的文字字幕后翻译。");
        string id = subtitleId.ToString(CultureInfo.InvariantCulture);
        var options = PlaybackProfile.Startup(0);
        options["vid"] = options["aid"] = options["sub-auto"] = options["audio-file-auto"] = "no";
        options["pause"] = "yes";
        options["cache"] = "no";
        options["sid"] = id;
        if (edition.HasValue) options["edition"] = edition.Value.ToString(CultureInfo.InvariantCulture);
        if (window is { } segment)
        {
            // Sparse subtitle packets cannot bound a read: the next line might be minutes away.
            // Drive a silent, unpaced audio clock to the requested end even across dialogue gaps.
            options["aid"] = "auto";
            options["ao"] = "null";
            options["ao-null-untimed"] = options["untimed"] = options["hr-seek"] = "yes";
            options["start"] = segment.Start.ToString("F6", CultureInfo.InvariantCulture);
            options["length"] = segment.Duration.ToString("F6", CultureInfo.InvariantCulture);
            options["keep-open"] = "always";
            options["demuxer-mkv-subtitle-preroll"] = "yes";
            options["demuxer-mkv-subtitle-preroll-secs"] = "5";
            options["demuxer-readahead-secs"] = options["demuxer-max-back-bytes"] = "0";
            options["demuxer-max-bytes"] = "8MiB";
        }
        else
        {
            options["demuxer-readahead-secs"] = "100000";
            options["demuxer-max-bytes"] = "16MiB";
            options["lavfi-complex"] = "color=s=16x16:r=1:d=1[vo]";
        }
        if (stream != null)
        {
            // The active decoder already covers the playhead. Do not seek back
            // for an earlier Matroska cluster that may have been evicted.
            options["demuxer-mkv-subtitle-preroll"] = "no";
            options["access-references"] = options["ordered-chapters"] = options["cache-pause"] = "no";
            options["demuxer-lavf-o"] = "protocol_whitelist=lovispreview";
            options["stream-buffer-size"] = "64KiB";
        }
        nint handle = Native.Create();
        if (handle == 0) throw new MpvException(-3);
        try
        {
            foreach (var (name, value) in options) Native.Check(Native.Option(handle, name, value));
            Native.Check(Native.Initialize(handle));
            ct.ThrowIfCancellationRequested();
            if (stream != null) stream.Open(handle);
            else Native.Load(handle, file!.Path, "");
            bool started = false;
            long stalledSince = 0;
            double lastPosition = -1;
            double progress = 0;
            // time-pos may disappear at END_FILE. Preserve only observed,
            // post-restart decoder progress, even through a silent passage.
            bool Partial(Window part, out SubtitleCue[] lines)
            {
                lines = WindowLines(handle, part, buffered: true);
                if (progress <= part.Start && lines.Length == 0) return false;
                report?.Invoke(progress);
                return true;
            }
            long deadline = Environment.TickCount64 + (stream != null ? 5_000 : window == null ? 240_000 : 90_000);
            while (Environment.TickCount64 < deadline)
            {
                ct.ThrowIfCancellationRequested();
                var evt = Native.Wait(handle, .05);
                ct.ThrowIfCancellationRequested();
                if (started && stream != null) progress = Math.Max(progress, Native.Number(handle, "time-pos"));
                if (evt.Id == Native.EventId.EndFile)
                {
                    if (started && stream != null && window is { } tail && Partial(tail, out var partial)) return partial;
                    throw EndFailure(Marshal.PtrToStructure<Native.EndFile>(evt.Data));
                }
                if (evt.Id == Native.EventId.Shutdown)
                    throw new InvalidDataException("字幕读取器意外关闭，请重试。");
                if (evt.Id == Native.EventId.Overflow)
                    throw new MpvException(-1, "字幕读取事件积压，请稍后重试。");
                // A missing index probe can be harmless. If decoding actually
                // stalls at a hole, salvage complete lines without waiting for I/O.
                if (started && stream is { MissingOffset: >= 0 })
                {
                    if (stalledSince == 0 || progress != lastPosition)
                    {
                        lastPosition = progress;
                        stalledSince = Environment.TickCount64;
                    }
                    else if (Environment.TickCount64 - stalledSince >= 450) break;
                }
                if (window is { } range && evt.Id == Native.EventId.FileLoaded)
                {
                    if (!Native.Flag(handle, "seekable"))
                        throw new InvalidDataException("此媒体不支持定位，请改用外挂文字字幕。");
                    if (stream != null && !Native.MatchesTimeline(handle, edition, mediaDuration))
                        throw new InvalidDataException("字幕时间轴与当前播放版本不一致。");
                    // A second demuxer can assign the same player ID to a different stream.
                    if (!Native.Read(handle, "current-tracks/sub", track =>
                        track["id"].Int64 == subtitleId && SubtitleCue.IsText(track["codec"].Text) &&
                        (range.FfmpegIndex == null || track["ff-index"].Kind == Native.Format.Int64 &&
                            track["ff-index"].Int64 == range.FfmpegIndex)))
                        throw new InvalidDataException("找不到所选文字字幕轨道。");
                    if (Native.Number(handle, "duration") is > 0 and var length && range.Start >= length) return [];
                }
                if (!started && evt.Id == Native.EventId.PlaybackRestart)
                {
                    if (Native.Get(handle, "sid") != id) throw new InvalidDataException("找不到所选字幕轨道。");
                    started = true;
                    if (window != null) Native.Check(Native.Set(handle, "pause", "no"));
                }
                if (!started) continue;
                if (window is { } part)
                {
                    if (!Native.Flag(handle, "eof-reached")) continue;
                    // keep-open retains sub-lines. Discard any unrelated preroll/packet lookahead.
                    double length = Native.Number(handle, "duration");
                    double expected = length > 0 ? Math.Min(part.End, length) : part.End;
                    double position = stream == null ? Native.Number(handle, "time-pos") : progress;
                    if (stream != null && position + .1 < expected)
                    {
                        if (Partial(part, out var available)) return available;
                        throw new InvalidDataException("字幕分段读取中断，请检查网络后重试。");
                    }
                    if (position + 1 < expected)
                        throw new InvalidDataException("字幕分段读取中断，请检查网络后重试。");
                    var cues = WindowLines(handle, part, stream != null);
                    report?.Invoke(part.End);
                    return cues;
                }
                if (Native.Read(handle, "demuxer-cache-state", static state =>
                    state["eof"].Flag && state["fw-bytes"].Int64 == 0))
                    return Lines(handle);
            }
            if (started && stream != null && window is { } remaining && Partial(remaining, out var bufferedLines))
                return bufferedLines;
            throw new ServiceException("读取字幕超时，请改用外挂文字字幕。");
        }
        finally
        {
            Native.Destroy(handle);
            GC.KeepAlive(stream);
        }
    }

    private static SubtitleCue[] WindowLines(nint handle, Window window, bool buffered) =>
        Lines(handle, allowEmpty: true, completeOnly: buffered)
            .Where(cue => cue.EndMs > window.Start * 1000 && cue.StartMs < window.End * 1000).ToArray();

    private static Exception EndFailure(Native.EndFile end)
    {
        if (end.Error < 0)
            return new MpvException(end.Error, end.Error switch
            {
                -13 => "无法打开字幕流，请检查网络或字幕访问权限。",
                -16 => "字幕流中没有可读取的字幕轨道。",
                -17 => "无法识别字幕流格式，请检查字幕内容。",
                _ => null
            });
        return new InvalidDataException(end.Reason switch
        {
            Native.EndReason.Eof => "字幕流提前结束，未能读完所选字幕。",
            Native.EndReason.Redirect => "字幕地址返回了播放列表，请改用独立的文字字幕。",
            Native.EndReason.Stop or Native.EndReason.Quit => "字幕读取已中断，请重试。",
            _ => "字幕读取失败，请检查所选轨道或改用外挂文字字幕。"
        });
    }

    internal static SubtitleCue[] Lines(nint handle, bool secondary = false, bool allowEmpty = false, bool completeOnly = false)
    {
        var lines = Native.Read(handle, secondary ? "secondary-sub-lines" : "sub-lines", static node => node.ConvertArray((item, _) =>
        {
            int start = (int)Math.Round(item["start"].Number * 1000);
            int end = (int)Math.Round(item["end"].Number * 1000);
            return new SubtitleCue(Math.Max(0, start), end, item["text"].Text.ReplaceLineEndings("\n").Trim());
        })).Where(cue => cue.Text.Length != 0).OrderBy(cue => cue.StartMs).ToArray();
        for (int i = 0; i < lines.Length; i++)
        {
            var cue = lines[i];
            if (cue.EndMs > cue.StartMs) continue;
            // Some formats only specify the next start time.
            bool hasNext = i + 1 < lines.Length && lines[i + 1].StartMs > cue.StartMs;
            if (completeOnly && !hasNext) continue;
            int end = cue.StartMs + 4000;
            if (hasNext) end = Math.Min(end, lines[i + 1].StartMs);
            lines[i] = cue with { EndMs = end };
        }
        if (completeOnly) lines = lines.Where(cue => cue.EndMs > cue.StartMs).ToArray();
        if (!allowEmpty || lines.Length != 0) SubtitleCue.Validate(lines);
        return lines;
    }
}
