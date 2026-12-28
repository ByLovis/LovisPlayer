using System.Globalization;
using LovisPlayer.Core;
using Native = LovisPlayer.Playback.MpvNative;

namespace LovisPlayer.Playback;

/// <summary>Read an entire text track, without seeking, pausing or draining the live player's demuxer.</summary>
public static class SubtitleReader
{
    // Interleaved subtitles in sub-lines only cover the packets seen so far. A separate demuxer
    // selects just this stream. A tiny generated frame gives libmpv a clock without decoding AV.
    public static Task<SubtitleCue[]> ReadFileAsync(string path, int subtitleId, CancellationToken ct, int? edition = null) =>
        Task.Run(() => ReadFile(path, subtitleId, ct, edition), ct);

    private static SubtitleCue[] ReadFile(string path, int subtitleId, CancellationToken ct, int? edition)
    {
        var file = PlaybackInput.Resolve(path);
        ct.ThrowIfCancellationRequested();
        if (file.IsDisc || subtitleId <= 0) throw new InvalidDataException("请载入独立的文字字幕后翻译。");
        string id = subtitleId.ToString(CultureInfo.InvariantCulture);
        var options = PlaybackProfile.Startup(0);
        options["vid"] = options["aid"] = options["sub-auto"] = options["audio-file-auto"] = "no";
        options["pause"] = "yes";
        options["cache"] = "no";
        options["sid"] = id;
        if (edition.HasValue) options["edition"] = edition.Value.ToString(CultureInfo.InvariantCulture);
        options["demuxer-readahead-secs"] = "100000";
        options["demuxer-max-bytes"] = "16MiB";
        options["lavfi-complex"] = "color=s=16x16:r=1:d=1[vo]";
        nint handle = Native.Create();
        if (handle == 0) throw new MpvException(-3);
        try
        {
            foreach (var (name, value) in options) Native.Check(Native.Option(handle, name, value));
            Native.Check(Native.Initialize(handle));
            ct.ThrowIfCancellationRequested();
            Native.Load(handle, file.Path, "");
            bool started = false;
            long deadline = Environment.TickCount64 + 240_000;
            while (Environment.TickCount64 < deadline)
            {
                ct.ThrowIfCancellationRequested();
                var evt = Native.Wait(handle, .05);
                if (evt.Id is Native.EventId.EndFile or Native.EventId.Shutdown or Native.EventId.Overflow)
                    throw new InvalidDataException("无法提取完整字幕。请检查字幕轨道或改用外挂文字字幕。");
                if (evt.Id == Native.EventId.PlaybackRestart)
                {
                    if (Native.Get(handle, "sid") != id) throw new InvalidDataException("找不到所选字幕轨道。");
                    started = true;
                }
                if (started && Native.Read(handle, "demuxer-cache-state", static state =>
                    state["eof"].Flag && state["fw-bytes"].Int64 == 0))
                    return Lines(handle);
            }
            throw new ServiceException("读取字幕超时，请改用外挂文字字幕。");
        }
        finally { Native.Destroy(handle); }
    }

    internal static SubtitleCue[] Lines(nint handle, bool secondary = false)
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
            int end = cue.StartMs + 4000;
            if (i + 1 < lines.Length && lines[i + 1].StartMs > cue.StartMs) end = Math.Min(end, lines[i + 1].StartMs);
            lines[i] = cue with { EndMs = end };
        }
        SubtitleCue.Validate(lines);
        return lines;
    }
}
