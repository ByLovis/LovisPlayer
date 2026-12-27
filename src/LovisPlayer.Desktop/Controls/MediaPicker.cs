using Microsoft.Win32;

namespace LovisPlayer.Desktop.Controls;

internal static class MediaPicker
{
    private const string Extensions =
        "*.mkv;*.mp4;*.mov;*.avi;*.wmv;*.webm;*.flv;*.mpg;*.mpeg;*.m4v;*.ts;*.m2ts;*.mts;*.vob;" +
        "*.iso;*.bdmv;*.ifo;*.mpls;*.rmvb;*.asf;*.ogm;*.3gp;*.m3u;*.m3u8;*.mpd;*.strm;*.flac;*.mp3;*.m4a;*.wav";

    internal static string[]? Files(Window owner)
    {
        var dialog = new OpenFileDialog
        {
            Title = "选择媒体或光盘镜像",
            Multiselect = true,
            Filter = $"媒体文件|{Extensions}|光盘镜像和目录入口|*.iso;index.bdmv;VIDEO_TS.IFO;*.mpls|播放列表|*.m3u;*.m3u8|所有文件|*.*"
        };
        return dialog.ShowDialog(owner) == true ? dialog.FileNames : null;
    }

    internal static string? Stream(Window owner, bool append = false)
    {
        var dialog = new Sheet(owner, append ? "添加链接" : "播放链接", 510);
        var field = Field("", "网络媒体链接");
        dialog.Body.Children.Add(Labeled("视频或直播地址", field, "HTTP(S)、RTSP(S)、RTMP(S)、FTP(S) 或 HLS 地址。"));
        dialog.Hint("请使用可信链接。带签名的网络地址可能过期。");
        string? value = null;
        dialog.Submit(append ? "加入队列" : "播放", _ =>
        {
            value = field.Text.Trim();
            if (!FileLibrary.IsStream(value)) throw new ArgumentException("请输入有效地址，不支持含账号密码的链接。");
            return Task.CompletedTask;
        });
        dialog.Loaded += (_, _) => field.Focus();
        return dialog.ShowDialog() == true ? value : null;
    }
}
