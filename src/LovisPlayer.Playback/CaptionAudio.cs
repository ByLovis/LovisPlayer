using System.Globalization;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using Native = LovisPlayer.Playback.MpvNative;

namespace LovisPlayer.Playback;

/// <summary>Read a bounded window of the selected audio, independently of the audible player and its clock.</summary>
public static class CaptionAudio
{
    public const int SampleRate = 16_000;

    public static Task<float[]> ReadAsync(string address, int audioId, int? ffmpegIndex, double startSeconds,
        double durationSeconds, CancellationToken ct)
    {
        if (audioId <= 0) throw new ArgumentOutOfRangeException(nameof(audioId));
        if (!double.IsFinite(startSeconds) || startSeconds < 0) throw new ArgumentOutOfRangeException(nameof(startSeconds));
        if (!double.IsFinite(durationSeconds) || durationSeconds is < (1.0 / SampleRate) or > 120)
            throw new ArgumentOutOfRangeException(nameof(durationSeconds));
        return Task.Run(() => ReadWindowAsync(address, audioId, ffmpegIndex, startSeconds, durationSeconds, ct), ct);
    }

    private static async Task<float[]> ReadWindowAsync(string address, int aid, int? index, double start, double length, CancellationToken ct)
    {
        var input = PlaybackInput.Resolve(address);
        if (input.IsDisc) throw new InvalidDataException("光盘暂不支持实时字幕。");
        ct.ThrowIfCancellationRequested();

        // mpv's PCM output runs unpaced and writes raw float samples. Drain even after the requested
        // length (packet rounding) so a blocked writer cannot pin teardown on a seek or cancellation.
        string name = $"LovisPlayer-pcm-{Guid.NewGuid():N}";
        using var pipe = new NamedPipeServerStream(name, PipeDirection.In, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        byte[] data = new byte[(int)Math.Round(length * SampleRate) * sizeof(float)];
        using var stop = new CancellationTokenSource();
        var received = ReceiveAsync(pipe, data, stop.Token);
        try
        {
            double? first = Decode(input.Path, name, aid, index, start, length, ct);
            if (first == null) return [];
            if (first >= start + length) return new float[data.Length / sizeof(float)];
            int count = await received.WaitAsync(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false) / sizeof(float);
            if (count == 0) return [];
            // An audio track may start later than the video. Preserve that gap in the media timeline.
            int offset = (int)Math.Round(Math.Clamp(first.Value - start, -length, length) * SampleRate);
            int skip = Math.Max(0, -offset), pad = Math.Max(0, offset);
            int limit = data.Length / sizeof(float);
            int size = Math.Clamp(count + offset, 0, limit);
            // Avoid accumulating sub-millisecond packet rounding over sequential windows.
            float[] samples = new float[limit - size <= SampleRate / 1000 ? limit : size];
            var pcm = MemoryMarshal.Cast<byte, float>(data);
            for (int i = pad; i < size; i++)
            {
                float sample = pcm[skip + i - pad];
                samples[i] = float.IsFinite(sample) ? Math.Clamp(sample, -1, 1) : 0;
            }
            return samples;
        }
        finally
        {
            stop.Cancel();
            try { await received.ConfigureAwait(false); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        }
    }

    private static async Task<int> ReceiveAsync(NamedPipeServerStream pipe, byte[] data, CancellationToken ct)
    {
        await pipe.WaitForConnectionAsync(ct).ConfigureAwait(false);
        int bytes = await pipe.ReadAtLeastAsync(data, data.Length, throwOnEndOfStream: false, ct).ConfigureAwait(false);
        if (bytes == data.Length) await pipe.CopyToAsync(Stream.Null, ct).ConfigureAwait(false);
        return bytes;
    }

    private static double? Decode(string path, string pipeName, int aid, int? index, double start, double length, CancellationToken ct)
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

        nint handle = Native.Create();
        if (handle == 0) throw new MpvException(-3);
        try
        {
            foreach (var (key, value) in options) Native.Check(Native.Option(handle, key, value));
            Native.Check(Native.Initialize(handle));
            Native.Load(handle, path, "");
            long deadline = Environment.TickCount64 + 60_000;
            double? first = null;
            while (Environment.TickCount64 < deadline)
            {
                ct.ThrowIfCancellationRequested();
                var e = Native.Wait(handle, .05);
                if (e.Id is Native.EventId.Shutdown or Native.EventId.Overflow) throw new MpvException(-18);
                if (e.Id == Native.EventId.EndFile)
                {
                    var end = Marshal.PtrToStructure<Native.EndFile>(e.Data);
                    // libmpv can report "nothing to play" when starting beyond the final packet.
                    if (end.Reason == Native.EndReason.Error && end.Error == -16 && start > 0 && first == null) return null;
                    if (end.Reason != Native.EndReason.Eof) throw new MpvException(end.Error < 0 ? end.Error : -13);
                    return first;
                }
                if (e.Id != Native.EventId.PlaybackRestart || first != null) continue;

                // Verify the mapping while still paused. mpv silently picks another audio track if aid is unavailable.
                bool selected = Native.Read(handle, "current-tracks/audio", track =>
                    track["id"].Int64 == aid && (index == null ||
                    track["ff-index"].Kind == Native.Format.Int64 && track["ff-index"].Int64 == index));
                if (Native.Number(handle, "track-list/count") == 0) continue;
                if (!selected || !Native.Flag(handle, "seekable"))
                    throw new InvalidDataException("无法定位当前音轨，请选择可跳转的媒体和内置音轨。");
                first = Native.Read<double?>(handle, "audio-pts", pts => pts.Kind == Native.Format.Double ? pts.Number : null);
                // A window entirely before the first audio packet is silence. At EOF there is no next window.
                if (first == null) return Native.Number(handle, "duration") > start ? start + length : null;
                Native.Check(Native.Set(handle, "pause", "no"));
            }
            throw new TimeoutException("读取音轨超时，请稍后重试。");
        }
        finally { Native.Destroy(handle); }
    }
}
