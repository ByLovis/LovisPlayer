namespace LovisPlayer.Desktop.Services;

internal static class PlayerLabels
{
    public static readonly string[] Hdr = ["自动适配（推荐）", "源色彩空间", "scRGB 浮点输出", "映射至 SDR"];
    public static readonly string[] Decoder = ["自动硬解（推荐）", "D3D11VA", "D3D11VA 复制回传", "软件解码"];
    public static readonly SkipMode[] SkipModes = [SkipMode.Prompt, SkipMode.Delayed, SkipMode.Auto, SkipMode.Off];
    public static readonly string[] Skip = ["仅提示", "延迟跳过", "自动跳过", "关闭"];
    public static readonly (string Action, string Keys)[] Shortcuts =
    [
        ("打开文件", "Ctrl + O"),
        ("播放链接", "Ctrl + U  /  Ctrl + L"),
        ("搜索 / 设置", "Ctrl + K  /  Ctrl + ,"),
        ("收起或展开侧栏", "Ctrl + B"),
        ("播放或暂停", "空格"),
        ("快退 / 快进", "←  /  →"),
        ("音量 / 静音", "↑  ↓  /  M"),
        ("全屏 / 退出", "F 或双击  /  Esc"),
        ("上一项 / 下一项", "Page Up  /  Page Down"),
        ("播放速度", "[  /  ]  /  退格键复原"),
        ("字幕 / 弹幕", "S  /  D"),
        ("上移 / 下移主字幕", "Ctrl + ↑  /  ↓"),
        ("上移 / 下移第二字幕", "Ctrl + Shift + ↑  /  ↓"),
        ("播放信息", "I"),
        ("播放队列 / 章节", "Q  /  C"),
        ("跳过片头或片尾", "Enter")
    ];
}
