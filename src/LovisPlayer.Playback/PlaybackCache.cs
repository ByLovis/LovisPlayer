namespace LovisPlayer.Playback;

/// <summary>A single demuxer sample. The front of the read queue can be ahead of the displayed frame.</summary>
public readonly record struct PlaybackCache(double Seconds, double? End, long Bytes, long? BytesPerSecond, bool Eof)
{
    internal (double Start, double End)[]? SeekableRanges { get; init; }

    internal static PlaybackCache Read(MpvNative.Node node)
    {
        if (node.Kind != MpvNative.Format.Map) return default;
        var fields = node.Fields();
        var end = fields.GetValueOrDefault("cache-end");
        var speed = fields.GetValueOrDefault("raw-input-rate");
        bool eof = fields.GetValueOrDefault("eof").Flag;
        bool idle = fields.GetValueOrDefault("idle").Flag;
        var cache = new PlaybackCache(Math.Max(0, fields.GetValueOrDefault("cache-duration").Number),
            end.Kind == MpvNative.Format.Double && end.Number > 0 ? end.Number : null,
            Math.Max(0, fields.GetValueOrDefault("fw-bytes").Int64),
            idle || eof ? 0 : speed.Kind == MpvNative.Format.Int64 && speed.Int64 >= 0 ? speed.Int64 : null, eof);
        // Some demuxers only report ranges while rebuilding the read queue.
        // Avoid copying the range list for normal high-frequency samples.
        if (cache.End.HasValue || cache.Seconds > 0 ||
            !fields.TryGetValue("seekable-ranges", out var ranges)) return cache;
        return cache with
        {
            SeekableRanges = ranges.ConvertArray(static (range, _) =>
            {
                var start = range["start"];
                var stop = range["end"];
                return start.Kind == MpvNative.Format.Double && stop.Kind == MpvNative.Format.Double
                    ? (start.Number, stop.Number) : default;
            })
        };
    }

    /// <summary>Time reached by the current prefetch, never extrapolated from total bytes downloaded.</summary>
    public double? BufferedUntil(double position, double duration)
    {
        if (!double.IsFinite(position) || !double.IsFinite(duration) || duration <= 0) return null;
        position = Math.Clamp(position, 0, duration);
        // Some live / segmented sources return transport timestamps outside the playback time base.
        double end = End is { } time && time <= duration + 1
            ? time : Seconds > 0 ? position + Seconds : 0;
        if (end == 0 && SeekableRanges != null)
        {
            // Do not bridge a gap to a retained range from an earlier seek.
            foreach (var range in SeekableRanges)
                if (range.Start <= position && position < range.End && range.End <= duration + 1)
                    end = Math.Max(end, range.End);
        }
        if (!double.IsFinite(end) || end <= 0) return null;
        // Account for codec reordering near the last frame, without treating a truncated response as complete.
        if (Eof && Math.Abs(duration - end) <= .5) return duration;
        // A seek can publish its new playback position before the demuxer replaces the old queue.
        return end < position ? null : Math.Min(end, duration);
    }
}
