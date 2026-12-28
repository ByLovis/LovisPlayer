using System.Diagnostics;
using Microsoft.Win32;

namespace LovisPlayer.Desktop;

public partial class MainWindow
{
    private bool _logActionPending;

    private FrameworkElement LogActions()
    {
        var actions = Row();
        actions.Children.Add(Btn("打开日志文件夹", () => _ = RunAsync(OpenAsync, "无法打开日志文件夹"), "SoftAction"));
        actions.Children.Add(Btn("导出日志", () => _ = RunAsync(ExportAsync, "导出失败，请检查保存位置和写入权限"), "SoftAction").Space(left: 8));
        actions.Children.Add(Btn("清除日志", () => _ = RunAsync(ClearAsync, "无法清除日志，请稍后重试"), "Quiet").Space(left: 8));
        return actions;

        async Task RunAsync(Func<Task> action, string error)
        {
            if (_logActionPending || _closed) return;
            _logActionPending = true;
            actions.IsEnabled = false;
            try { await action(); }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                // Shell and filesystem exception messages can contain personal paths.
                Toast(error);
            }
            finally
            {
                _logActionPending = false;
                actions.IsEnabled = true;
            }
        }

        async Task OpenAsync()
        {
            await _app.Log.FlushAsync();
            if (_closed) return;
            var path = _app.Log.DirectoryPath;
            if (!Directory.Exists(path)) { Toast("暂无诊断日志"); return; }
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true })?.Dispose();
        }

        async Task ExportAsync()
        {
            var picker = new SaveFileDialog
            {
                Title = "导出诊断日志",
                Filter = "ZIP 压缩包|*.zip",
                DefaultExt = ".zip",
                FileName = $"LovisPlayer-Logs-{DateTime.Now:yyyyMMdd-HHmmss}.zip",
                OverwritePrompt = false
            };
            if (picker.ShowDialog(this) != true) return;
            if (File.Exists(picker.FileName)) { Toast("同名文件已存在，请换一个文件名"); return; }
            try { await _app.Log.ExportAsync(picker.FileName); }
            catch (InvalidOperationException) { Toast("暂无可导出的诊断日志"); return; }
            Toast("诊断日志已导出，分享前请先检查内容");
        }

        async Task ClearAsync()
        {
            if (!Sheet.Confirm(this, "清除诊断日志", "将删除播放器保存在本机的诊断日志。已导出的压缩包和播放历史会保留。", "清除"))
                return;
            await _app.Log.ClearAsync();
            Toast("已清除诊断日志");
        }
    }
}
