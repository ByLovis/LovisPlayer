using System.Buffers;
using System.Globalization;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using LovisPlayer.Core;
using Native = LovisPlayer.Playback.MpvNative;

namespace LovisPlayer.Playback;

public sealed class PlaybackBufferMissException(long offset, Exception? inner = null)
    : IOException("当前播放缓存暂未覆盖这段音频。", inner)
{
    public long Offset { get; } = offset;
}

/// <summary>Read a bounded window of the selected audio, independently of the audible player and its clock.</summary>
public static class CaptionAudio
{
    public const int SampleRate = 16_000;

    public static Task<float[]> ReadAsync(string address, int audioId, int? ffmpegIndex, double startSeconds,
        double durationSeconds, CancellationToken ct, double mediaDuration = 0, PlaybackBytes? buffered = null,
        int? edition = null)
    {
        if (audioId <= 0) throw new ArgumentOutOfRangeException(nameof(audioId));
        if (!double.IsFinite(startSeconds) || startSeconds < 0) throw new ArgumentOutOfRangeException(nameof(startSeconds));
        if (!double.IsFinite(durationSeconds) || durationSeconds is < (1.0 / SampleRate) or > 120)
            throw new ArgumentOutOfRangeException(nameof(durationSeconds));
        if (!double.IsFinite(mediaDuration) || mediaDuration < 0) throw new ArgumentOutOfRangeException(nameof(mediaDuration));
        if (edition is < 0) throw new ArgumentOutOfRangeException(nameof(edition));
        if (edition != null && mediaDuration == 0) throw new ArgumentOutOfRangeException(nameof(mediaDuration));
        return Task.Run(() => ReadWindowAsync(address, audioId, ffmpegIndex, startSeconds, durationSeconds,
            mediaDuration, ct, buffered, edition), ct);
    }

    private static async Task<float[]> ReadWindowAsync(string address, int aid, int? index, double start, double length,
        double duration, CancellationToken ct, PlaybackBytes? buffered, int? edition)
    {
        ct.ThrowIfCancellationRequested();
        if (buffered is { Length: <= 0 }) throw new PlaybackBufferMissException(0);
        var input = buffered == null ? null : new Native.ReadOnlyStream(buffered, ct);

        // mpv's PCM output runs unpaced and writes raw float samples. Drain even after the requested
        // length (packet rounding) so a blocked writer cannot pin teardown on a seek or cancellation.
        string name = $"LovisPlayer-pcm-{Guid.NewGuid():N}";
        using var pipe = new NamedPipeServerStream(name, PipeDirection.In, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        using var stop = new CancellationTokenSource();
        int byteCount = (int)Math.Round(length * SampleRate) * sizeof(float);
        var rented = ArrayPool<byte>.Shared.Rent(byteCount);
        var data = rented.AsMemory(0, byteCount);
        var received = ReceiveAsync(pipe, data, stop.Token);
        try
        {
            var (first, audioEnd) = Decode(address, name, aid, index, start, length, duration, ct, input, edition);
            ct.ThrowIfCancellationRequested();
            if (input is { MissingOffset: >= 0 } && (first == null || first >= start + length))
                throw new PlaybackBufferMissException(input.MissingOffset);
            if (first == null) return [];
            if (first >= start + length) return new float[data.Length / sizeof(float)];
            int bytes;
            try { bytes = await received.WaitAsync(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false); }
            catch (TimeoutException e) { throw new TimeoutException("等待音频采样超时，请稍后重试。", e); }
            catch (IOException e) { throw new IOException("音频采样传输中断，请重试。", e); }
            ct.ThrowIfCancellationRequested();
            if (bytes == 0 || bytes % sizeof(float) != 0) throw new IOException("音轨未返回有效的音频采样。");
            int count = bytes / sizeof(float);
            // An audio track may start later than the video. Preserve that gap in the media timeline.
            int offset = (int)Math.Round(Math.Clamp(first.Value - start, -length, length) * SampleRate);
            int skip = Math.Max(0, -offset), pad = Math.Max(0, offset);
            int limit = data.Length / sizeof(float);
            int size = Math.Clamp(count + offset, 0, limit);
            // A truncated network response can look like normal EOF to the demuxer.
            // Keep short final packets and allow audio to finish before the video.
            if (size == 0 || (start + length < audioEnd - .5 || input is { MissingOffset: >= 0 }) &&
                size < limit - SampleRate / 2)
                throw new IOException("音轨片段提前中断，未收到完整的音频采样。");
            // Avoid accumulating sub-millisecond packet rounding over sequential windows.
            float[] samples = new float[limit - size <= SampleRate / 1000 ? limit : size];
            var pcm = MemoryMarshal.Cast<byte, float>(data.Span);
            for (int i = pad; i < size; i++)
            {
                float sample = pcm[skip + i - pad];
                samples[i] = float.IsFinite(sample) ? Math.Clamp(sample, -1, 1) : 0;
            }
            return samples;
        }
        catch (Exception e) when (e is not PlaybackBufferMissException && input is { MissingOffset: >= 0 } && !ct.IsCancellationRequested &&
            e is IOException or MpvException or InvalidDataException)
        {
            throw new PlaybackBufferMissException(input.MissingOffset, e);
        }
        finally
        {
            try
            {
                stop.Cancel();
                await received.ConfigureAwait(false);
            }
            // The normal path already awaited the reader. A broken pipe during
            // teardown must not mask the native error code or a canceled seek.
            catch (Exception e) when (e is OperationCanceledException or IOException) { }
            // The pipe must have stopped writing before this block can be reused.
            finally { ArrayPool<byte>.Shared.Return(rented, clearArray: true); }
        }
    }

    private static async Task<int> ReceiveAsync(NamedPipeServerStream pipe, Memory<byte> data, CancellationToken ct)
    {
        await pipe.WaitForConnectionAsync(ct).ConfigureAwait(false);
        int bytes = await pipe.ReadAtLeastAsync(data, data.Length, throwOnEndOfStream: false, ct).ConfigureAwait(false);
        if (bytes == data.Length) await pipe.CopyToAsync(Stream.Null, ct).ConfigureAwait(false);
        return bytes;
    }

    private static (double? First, double AudioEnd) Decode(string path, string pipeName, int aid, int? index,
        double start, double length, double duration, CancellationToken ct, Native.ReadOnlyStream? stream, int? edition)
    {
        var options = PlaybackProfile.Startup(0);
        options["vid"] = options["sid"] = options["sub-auto"] = options["audio-file-auto"] = "no";
        options["ao"] = "pcm";
        options["ao-pcm-file"] = @"\\.\pipe\" + pipeName;
        options["audio-fallback-to-null"] = options["ao-pcm-waveheader"] = options["gapless-audio"] = "no";
        options["audio-format"] = "float";
        options["audio-channels"] = "mono";
        options["audio-samplerate"] = SampleRate.ToString(CultureInfo.InvariantCulture);
        options["cache"] = "no";
        options["demuxer-readahead-secs"] = "0";
        options["pause"] = options["hr-seek"] = "yes";
        options["aid"] = aid.ToString(CultureInfo.InvariantCulture);
        options["start"] = start.ToString("F6", CultureInfo.InvariantCulture);
        options["length"] = length.ToString("F6", CultureInfo.InvariantCulture);
        if (edition is int selectedEdition) options["edition"] = selectedEdition.ToString(CultureInfo.InvariantCulture);
        if (stream != null || edition != null) options["access-references"] = options["ordered-chapters"] = "no";
        if (stream != null)
        {
            options["demuxer-lavf-o"] = "protocol_whitelist=lovispreview";
            options["stream-buffer-size"] = "64KiB";
        }

        nint handle = Native.Create();
        if (handle == 0) throw new MpvException(-3);
        try
        {
            foreach (var (key, value) in options) Native.Check(Native.Option(handle, key, value));
            Native.Check(Native.Initialize(handle));
            ct.ThrowIfCancellationRequested();
            if (stream != null) stream.Open(handle);
            else
            {
                var input = PlaybackInput.Resolve(path);
                if (input.IsDisc) throw new InvalidDataException("光盘暂不支持实时字幕。");
                Native.Load(handle, input.Path, "");
            }
            long deadline = Environment.TickCount64 + 60_000;
            double? first = null;
            while (Environment.TickCount64 < deadline)
            {
                ct.ThrowIfCancellationRequested();
                var e = Native.Wait(handle, .05);
                ct.ThrowIfCancellationRequested();
                if (e.Id == Native.EventId.Shutdown) throw new IOException("音轨读取器意外关闭。");
                if (e.Id == Native.EventId.Overflow) throw new MpvException(-1, "音轨读取事件积压，请稍后重试。");
                // Once END_FILE arrives, duration may already have disappeared.
                if (e.Id == Native.EventId.FileLoaded && duration <= 0) duration = Native.Number(handle, "duration");
                if (e.Id == Native.EventId.EndFile)
                {
                    var end = Marshal.PtrToStructure<Native.EndFile>(e.Data);
                    // "Nothing to play" is only expected for a seek past a known end.
                    if (first == null && duration > 0 && start >= duration - .001 &&
                        (end.Reason == Native.EndReason.Eof || end is { Reason: Native.EndReason.Error, Error: -16 }))
                        return (null, duration);
                    if (end.Error < 0 || end.Reason != Native.EndReason.Eof) throw EndFailure(end);
                    if (first == null) throw new IOException("音轨在解码开始前已中断。");
                    return (first, duration);
                }
                if (e.Id != Native.EventId.PlaybackRestart || first != null) continue;

                // Verify the mapping while still paused. mpv silently picks another audio track if aid is unavailable.
                var (selected, trackDuration) = Native.Read(handle, "current-tracks/audio", track =>
                    (track["id"].Int64 == aid && (index == null ||
                     track["ff-index"].Kind == Native.Format.Int64 && track["ff-index"].Int64 == index),
                     track["demux-duration"].Number));
                if (Native.Number(handle, "track-list/count") == 0) continue;
                if (!Native.MatchesTimeline(handle, edition, duration))
                    throw new InvalidDataException("音轨的时间轴与当前播放版本不一致，请改用直接识别播放声音。");
                if (!selected) throw new InvalidDataException("当前音轨与识别所选音轨不一致，请重新选择内置音轨。");
                if (!Native.Flag(handle, "seekable"))
                    throw new InvalidDataException("此音轨不支持定位，请改用直接识别播放声音。");
                if (duration <= 0) duration = Native.Number(handle, "duration");
                if (duration > 0 && start >= duration - .001) return (null, duration);
                // Demux duration is a hint for tail validation. A late-starting
                // track can still have real audio beyond that relative duration.
                if (trackDuration > 0 && (duration <= 0 || trackDuration < duration)) duration = trackDuration;
                first = Timestamp(handle, "audio-pts") ?? Timestamp(handle, "time-pos");
                if (first == null) throw new IOException("无法确定音轨采样的时间位置。");
                if (first >= start + length) return (first, duration);
                Native.Check(Native.Set(handle, "pause", "no"));
            }
            throw new TimeoutException("读取音轨超时，请稍后重试。");
        }
        finally
        {
            Native.Destroy(handle);
            GC.KeepAlive(stream);
        }
    }

    private static double? Timestamp(nint handle, string property) =>
        Native.Read<double?>(handle, property, pts => pts.Kind == Native.Format.Double ? pts.Number : null);

    private static Exception EndFailure(Native.EndFile end)
    {
        if (end.Error < 0)
            return new MpvException(end.Error, end.Error switch
            {
                -13 => "无法打开识别音轨，请检查网络或媒体访问权限。",
                -14 => "无法启动识别用的音频输出，请重试。",
                -16 => "当前片段没有可解码的音频，请检查所选音轨。",
                -17 => "无法识别音轨数据格式，请检查播放源。",
                _ => null
            });
        return end.Reason == Native.EndReason.Redirect
            ? new InvalidDataException("音轨地址返回了播放列表，请改用直接识别播放声音。")
            : new IOException("音轨读取意外中断，请重试。");
    }
}
