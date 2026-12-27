namespace LovisPlayer.Desktop;

/// <summary>Throughput of this media session, sampled on the normal playback
/// tick. Combine two intervals to smooth bursts without retaining a stale peak.</summary>
internal sealed class MediaDownloadRate(double startedAt)
{
    private double _from = startedAt, _last = startedAt;
    private long _fromBytes, _lastBytes;
    private long? _speed;

    internal long? Sample(double now, long? received, long? inputRate)
    {
        // Direct URLs and shares bypass the HTTP relay. Use the reader's rate
        // there, never the playback bitrate or the difference between seek offsets.
        if (received is not long total) return inputRate;
        if (total < _lastBytes || now < _last)
        {
            _from = _last = now;
            _fromBytes = _lastBytes = total;
            _speed = null;
        }
        if (now - _last < .45) return _speed;
        _speed = (long)Math.Round((total - _fromBytes) / (now - _from));
        (_from, _fromBytes) = (_last, _lastBytes);
        (_last, _lastBytes) = (now, total);
        return _speed;
    }
}
