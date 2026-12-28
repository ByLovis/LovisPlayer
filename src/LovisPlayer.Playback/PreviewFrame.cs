using LovisPlayer.Core;
using Native = LovisPlayer.Playback.MpvNative;

namespace LovisPlayer.Playback;

/// <summary>A silent, paused decoder for one image from a bounded, read-only stream.</summary>
public sealed record PreviewFrame(int Width, int Height, byte[] Bgr32)
{
    public static Task<PreviewFrame> ReadAsync(PreviewInput input, int edge, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(edge, 64);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(edge, 4096);
        return Task.Run(() => Read(input, edge, ct), ct);
    }

    private static PreviewFrame Read(PreviewInput input, int edge, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var timer = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timer.CancelAfter(TimeSpan.FromSeconds(8));
        var stream = new Native.ReadOnlyStream(input, timer.Token);
        var handle = Native.Create();
        if (handle == 0) throw new MpvException(-3);
        try
        {
            var options = PlaybackProfile.Startup(0);
            options["pause"] = "yes";
            options["aid"] = options["sid"] = options["audio-file-auto"] = options["sub-auto"] = "no";
            options["access-references"] = options["ordered-chapters"] = "no";
            options["demuxer"] = "lavf";
            options["demuxer-lavf-o"] = "protocol_whitelist=lovispreview";
            options["cache"] = options["cache-pause"] = "no";
            options["stream-buffer-size"] = "64KiB";
            options["demuxer-readahead-secs"] = "0";
            options["demuxer-max-bytes"] = "256KiB";
            options["demuxer-max-back-bytes"] = "0";
            options["network-timeout"] = "4";
            options["vd-lavc-threads"] = "2";
            options["hwdec"] = "no";
            options["vf"] = $"lavfi=[scale='min({edge},iw)':'min({edge},ih)':force_original_aspect_ratio=decrease]";
            foreach (var (name, value) in options)
            {
                var result = Native.Option(handle, name, value);
                if (result < 0) throw new MpvException(result, $"预览设置不可用：{name}");
            }
            Native.Check(Native.Initialize(handle));
            stream.Open(handle);
            PreviewFrame? first = null;
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                if (timer.IsCancellationRequested && first != null) return first;
                timer.Token.ThrowIfCancellationRequested();
                var e = Native.Wait(handle, .05);
                if (e.Id == Native.EventId.PlaybackRestart)
                {
                    var frame = Native.Capture(handle);
                    if (first != null || !frame.IsBlack() || Native.Number(handle, "duration") < 2) return frame;
                    // Some videos begin with a fade from black. Try one later keyframe using
                    // the very same stream, including its already charged blocks and remaining cap.
                    first = frame;
                    Native.Send(handle, 1, "seek", "10", "absolute-percent+keyframes");
                }
                if (e.Id is Native.EventId.EndFile or Native.EventId.Shutdown ||
                    e.Id == Native.EventId.CommandReply && e.Error < 0) return first ?? throw new MpvException(-17);
            }
        }
        finally
        {
            timer.Cancel();
            Native.Destroy(handle);
            GC.KeepAlive(stream); // libmpv may still call the delegates during teardown.
        }
    }

    private bool IsBlack()
    {
        int bright = 0;
        for (int i = 0; i < Bgr32.Length; i += 4)
            if ((Bgr32[i] > 24 || Bgr32[i + 1] > 24 || Bgr32[i + 2] > 24) && ++bright > Width * Height / 100)
                return false;
        return true;
    }
}
