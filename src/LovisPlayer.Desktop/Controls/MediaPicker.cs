using System.Runtime.InteropServices;
using System.Windows.Automation;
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

    internal sealed record StreamInput(string Address, bool Remember);

    internal static StreamInput? Stream(Window owner, bool keepHistory, bool append = false, string initial = "")
    {
        var dialog = new Sheet(owner, append ? "添加链接" : "播放链接", 540);
        var field = Field(initial, "视频或直播地址");
        // Never truncate a signature at the generic field's character limit.
        field.MaxLength = 0;
        field.TextChanged += (_, _) => dialog.ShowError("");
        // A single-line TextBox otherwise silently opens only the first line.
        DataObject.AddPastingHandler(field, (_, e) =>
        {
            if (e.SourceDataObject.GetData(DataFormats.UnicodeText) is not string text ||
                !text.AsSpan().ContainsAny('\r', '\n')) return;
            e.CancelCommand();
            PasteText(text);
        });
        var paste = Btn("粘贴", Paste, "SoftAction");
        var input = Sides(field, paste.Space(left: 8));
        dialog.Body.Children.Add(Labeled("视频或直播地址", input,
            "支持 HTTP(S) 视频直链、HLS、RTSP(S)、RTMP(S) 和 FTP(S)。"));
        var remember = Switch(false, _ => { });
        if (keepHistory)
        {
            const string label = "将链接和进度保存到播放历史";
            AutomationProperties.SetName(remember, label);
            dialog.Body.Children.Add(Sides(Txt(label, 14, "Body"), remember).Space(top: 20));
            dialog.Hint("开启后，完整链接会在本机加密保存。带签名的链接可能过期。");
        }
        else dialog.Hint("播放历史已关闭，此链接仅用于本次播放。");

        StreamInput? value = null;
        dialog.Submit(append ? "加入队列" : "播放", _ =>
        {
            value = new(ValidateStream(field.Text), keepHistory && remember.IsChecked == true);
            return Task.CompletedTask;
        });
        dialog.Loaded += (_, _) => { field.Focus(); field.SelectAll(); };
        return dialog.ShowDialog() == true ? value : null;

        void Paste()
        {
            field.Focus();
            try { PasteText(Clipboard.GetText()); }
            catch (ExternalException) { dialog.ShowError("暂时无法读取剪贴板，请重试或手动输入。"); }
        }

        void PasteText(string input)
        {
            string text = input.Trim();
            if (text.Length == 0) { dialog.ShowError("剪贴板中没有文本，请先复制视频链接。"); return; }
            if (text.Any(char.IsControl)) { dialog.ShowError("请一次只粘贴一条完整链接。"); return; }
            dialog.ShowError("");
            field.Text = text;
            field.SelectAll();
        }
    }

    internal static string ValidateStream(string input)
    {
        string address = input.Trim();
        if (address.Length == 0) throw new ArgumentException("请输入视频或直播地址。");
        if (address.Any(char.IsControl)) throw new ArgumentException("请一次只输入一条完整链接。");
        if (!address.Contains("://", StringComparison.Ordinal))
            throw new ArgumentException("链接需要包含协议，例如 https://。");
        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) || uri.Host.Length == 0)
            throw new ArgumentException("地址无效，请检查主机名、端口和链接是否完整。");
        if (uri.UserInfo.Length > 0)
            throw new ArgumentException("请移除链接中的账号和密码，改用不含登录信息的直链。");
        if (!FileLibrary.IsStream(address))
            throw new ArgumentException("请使用 HTTP(S)、RTSP(S)、RTMP(S) 或 FTP(S) 的媒体直链。");
        // Preserve the original escaping, case and query string of signed URLs.
        return address;
    }
}
