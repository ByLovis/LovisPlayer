using System.Globalization;
using LovisPlayer.Core;

namespace LovisPlayer.Playback;

/// <summary>Take a bounded copy of the mutable UI settings before crossing threads.</summary>
internal sealed record PlaybackProfile
{
    private readonly Dictionary<string, string> _settings = new(StringComparer.Ordinal);
    private readonly HdrMode _hdr;
    private readonly int _peakNits;

    public PlaybackProfile(PlaybackOptions options, bool headless)
    {
        _hdr = options.Hdr;
        _peakNits = options.PeakNits == 0 ? 0 : Math.Clamp(options.PeakNits, 100, 10000);
        _settings["hwdec"] = headless ? "no" : options.Decoder switch
        {
            DecoderMode.Software => "no",
            DecoderMode.D3D11 => "d3d11va,d3d11va-copy",
            DecoderMode.D3D11Copy => "d3d11va-copy",
            _ => "auto-safe"
        };
        _settings["volume"] = Invariant(Math.Clamp(options.Volume, 0, 100));
        _settings["mute"] = options.Mute ? "yes" : "no";
        _settings["speed"] = Invariant(Safe(options.Speed, 0.25, 4));
        _settings["slang"] = Languages(options.SubtitleLanguages);
        _settings["alang"] = Languages(options.AudioLanguages);
        _settings["sub-visibility"] = options.Subtitles ? "yes" : "no";
        _settings["secondary-sub-visibility"] = _settings["sub-visibility"];
        _settings["sub-scale"] = Invariant(Safe(options.SubtitleScale, 0.25, 4));
        _settings["sub-pos"] = Invariant(options.SubtitlePosition);
        _settings["secondary-sub-pos"] = Invariant(options.SecondarySubtitlePosition);
        _settings["sub-ass-override"] = options.PlainTextAss ? "strip" : "scale";
        // mpv parses MiB as int64. Keep the unit here so a 2–8 GiB budget never passes
        // through a 32-bit byte count. Both queues grow only as packets arrive.
        // In disk mode the relay owns the whole configured read-ahead. Keep
        // only a small native packet queue for decoding and device latency.
        int forwardMiB = options.DiskCache ? VideoCachePolicy.DecoderQueueMiB : options.CacheLimitMiB;
        _settings["demuxer-max-bytes"] = FormattableString.Invariant($"{forwardMiB}MiB");
        _settings["demuxer-max-back-bytes"] = FormattableString.Invariant($"{Math.Clamp(forwardMiB / 4, 4, 128)}MiB");
        _settings["audio-spdif"] = options.Passthrough && !headless ? "ac3,eac3,dts,dts-hd,truehd" : "";
        _settings["tone-mapping"] = options.ToneMapping switch
        {
            "bt.2390" or "bt.2446a" or "spline" or "reinhard" or "mobius" or "hable" or "clip" => options.ToneMapping,
            _ => "auto"
        };
    }

    private static string Invariant(double value) => value.ToString("0.####", CultureInfo.InvariantCulture);
    private static double Safe(double value, double min, double max) =>
        double.IsFinite(value) ? Math.Clamp(value, min, max) : 1;

    private static string Languages(string? value) => string.Join(',', (value ?? "")
        .Split([',', '，', ';', ' '], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
        .Where(s => s.Length <= 24 && s.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
        .Distinct(StringComparer.OrdinalIgnoreCase).Take(24));

    private HdrMode Effective(DisplayInfo display) => _hdr switch
    {
        HdrMode.Sdr => HdrMode.Sdr,
        _ when display.Detected && !display.HdrEnabled => HdrMode.Sdr,
        HdrMode.Source or HdrMode.ScRgb when !display.HdrEnabled => HdrMode.Auto,
        _ => _hdr
    };

    public string Status(DisplayInfo display) => Effective(display) switch
    {
        HdrMode.Source => "源色彩空间",
        HdrMode.ScRgb => "scRGB 浮点输出",
        HdrMode.Sdr when _hdr is HdrMode.Source or HdrMode.ScRgb => "系统 HDR 已关闭，已回退 SDR",
        HdrMode.Sdr when _hdr == HdrMode.Auto => "自动 · SDR",
        HdrMode.Sdr => "SDR 色调映射",
        _ => display.HdrEnabled ? "自动 · Windows HDR" : "自动 · 显示状态未知"
    };

    public Dictionary<string, string> Settings(DisplayInfo display)
    {
        // gpu-next selects the matching swap chain. target-trc=scrgb requests FP16.
        // Do not override gamma or primaries in source mode, or mpv cannot forward source metadata.
        var mode = Effective(display);
        return new(_settings)
        {
            ["target-colorspace-hint"] = mode is HdrMode.Source or HdrMode.ScRgb ? "yes" : "auto",
            ["target-colorspace-hint-mode"] = mode == HdrMode.Source ? "source" : "target",
            ["target-trc"] = mode switch { HdrMode.Sdr => "srgb", HdrMode.ScRgb => "scrgb", _ => "auto" },
            ["target-prim"] = mode == HdrMode.Sdr ? "bt.709" : "auto",
            ["target-peak"] = display.HdrEnabled && (mode is HdrMode.Auto or HdrMode.ScRgb) && _peakNits > 0
                ? Invariant(_peakNits) : "auto"
        };
    }

    public static Dictionary<string, string> Startup(nint hwnd)
    {
        var options = new Dictionary<string, string>
        {
            ["config"] = "no",
            ["terminal"] = "no",
            ["load-scripts"] = "no",
            ["use-filedir-conf"] = "no",
            ["ytdl"] = "no",
            ["load-console"] = "no",
            ["load-stats-overlay"] = "no",
            ["load-context-menu"] = "no",
            ["load-unsafe-playlists"] = "no",
            ["media-controls"] = "no",
            ["drag-and-drop"] = "no",
            ["input-builtin-drag-and-drop"] = "no",
            ["input-default-bindings"] = "no",
            ["input-builtin-bindings"] = "no",
            ["input-vo-keyboard"] = "no",
            ["input-media-keys"] = "no",
            ["input-cursor"] = "no",
            ["osc"] = "no",
            ["osd-level"] = "0",
            ["idle"] = "yes",
            ["keep-open"] = "no",
            ["resume-playback"] = "no",
            ["save-position-on-quit"] = "no",
            ["save-watch-history"] = "no",
            ["prefetch-playlist"] = "no",
            ["tls-verify"] = "yes",
            ["network-timeout"] = "15",
            ["cache"] = "auto",
            // Match mpv's 1000-hour network ceiling so demuxer-max-bytes or EOF
            // normally stops prefetch. Local playback keeps its short read-ahead.
            ["cache-secs"] = "3600000",
            ["demuxer-readahead-secs"] = "2",
            // Start immediately and resume after a short refill, even on a large budget.
            ["demuxer-cache-wait"] = "no",
            ["cache-pause-wait"] = "1.5",
            ["volume-max"] = "100",
            ["audio-pitch-correction"] = "yes",
            ["audio-file-auto"] = "exact",
            ["sub-auto"] = "fuzzy",
            ["sub-codepage"] = "auto",
            ["sub-font"] = "Microsoft YaHei UI",
            ["sub-hdr-peak"] = "auto",
            ["hdr-reference-white"] = "auto",
            ["hdr-compute-peak"] = "auto",
            ["keepaspect"] = "yes",
            ["vo"] = hwnd != 0 ? "gpu-next,gpu" : "null"
        };
        if (hwnd == 0)
        {
            options["ao"] = "null";
        }
        else
        {
            options["wid"] = hwnd.ToInt64().ToString(CultureInfo.InvariantCulture);
            options["gpu-context"] = "d3d11";
            options["gpu-api"] = "d3d11";
            options["d3d11-flip"] = "yes";
            options["d3d11-output-format"] = "auto";
            options["d3d11-output-csp"] = "auto";
            options["d3d11-output-mode"] = "window";
            options["stop-playback-on-init-failure"] = "yes";
            options["audio-fallback-to-null"] = "yes";
        }
        return options;
    }
}
