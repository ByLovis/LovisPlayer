namespace LovisPlayer.Playback;

/// <summary>No native log output, paths, command arguments, or credentials are included in this error.</summary>
public sealed class MpvException : Exception
{
    public int ErrorCode { get; }

    internal MpvException(int errorCode, string? message = null) : base(message ?? Describe(errorCode))
    {
        ErrorCode = errorCode;
    }

    private static string Describe(int code) => code switch
    {
        -1 => "播放事件积压，请重新打开视频。",
        -2 => "内存不足，请调低缓存后重试。",
        -3 => "播放引擎尚未就绪。",
        -4 => "播放参数有误。",
        -5 or -6 or -7 => "播放内核不支持此设置，请检查 libmpv 版本。",
        -8 or -9 or -10 or -11 => "当前媒体无法应用此设置。",
        -12 => "当前媒体无法执行此操作。",
        -13 => "无法读取媒体，请检查文件、网络和访问权限。",
        -14 => "无法启动音频输出，请检查播放设备或关闭音频直通。",
        -15 => "无法启动视频输出，请检查显卡驱动或改用软件解码。",
        -16 => "媒体中没有可播放的音视频轨道。",
        -17 => "文件格式无法识别，资源可能已损坏或返回了非媒体内容。",
        -18 => "设备不支持所需的播放功能。",
        _ => $"播放内核遇到错误（{code}）。"
    };
}
