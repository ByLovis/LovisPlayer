using System.Windows.Automation;

namespace LovisPlayer.Desktop.Controls;

internal sealed class SpeechModelDialog
{
    private readonly PlayerServices _app;
    private readonly SpeechSettingsControls _speech;
    private readonly Sheet _dialog;
    private readonly ComboBox _picker;
    private readonly TextBlock _detail = Txt("", 13, "Body", wrap: true).Space(top: 12);
    private readonly TextBlock _status = Txt("", 13, "Muted", wrap: true).Space(top: 12);
    private readonly StackPanel _actions;
    private readonly Button _install, _remove, _cancel;
    private CancellationTokenSource? _active;
    private bool _verify;
    private CaptionModel Selected => CaptionModels.All[_picker.SelectedIndex];

    internal static Sheet Create(Window owner, PlayerServices app) => new SpeechModelDialog(owner, app)._dialog;

    private SpeechModelDialog(Window owner, PlayerServices app)
    {
        _app = app;
        _speech = new(app);
        _dialog = new Sheet(owner, "管理语音模型", 484);
        _picker = _speech.ModelPicker(() => Update());
        AutomationProperties.SetName(_status, "语音模型状态");
        AutomationProperties.SetLiveSetting(_status, AutomationLiveSetting.Polite);
        _install = Btn("下载模型", () => _ = InstallAsync(), "Primary");
        var import = Btn("导入本地模型", () =>
        {
            var file = SpeechSettingsControls.ImportPicker(Selected);
            if (file.ShowDialog(_dialog) == true) _ = InstallAsync(file.FileName);
        });
        _remove = Btn("移除模型", Remove, "SoftAction");
        _cancel = Btn("取消操作", () => _active?.Cancel(), "SoftAction");
        _actions = Row(_install, import.Space(left: 8), _remove.Space(left: 8));
        _dialog.Body.Children.Add(Labeled("语音模型", _picker));
        _dialog.Body.Children.Add(_detail);
        _dialog.Hint("模型来自 Hugging Face，下载和导入时会校验文件。此处只管理模型，不会开启实时字幕。");
        _dialog.Body.Children.Add(_actions.Space(top: 16));
        _dialog.Body.Children.Add(Sides(_status, _cancel.Space(left: 8, top: 12)));
        Update();
    }

    private void Update(string message = "", bool repair = false)
    {
        var model = Selected;
        bool installed = _speech.Installed(model);
        _verify = installed && !repair;
        _detail.Text = $"ggml-{model.Id}.bin  ·  {(installed ? "已安装" : "未安装")}";
        string label = repair ? "重新下载" : installed ? "校验模型" : "下载模型";
        _install.Content = label;
        AutomationProperties.SetName(_install, label);
        _remove.IsEnabled = installed;
        _status.Text = message;
        _cancel.Visibility = Visibility.Collapsed;
        _dialog.ShowError("");
    }

    private async Task InstallAsync(string? path = null)
    {
        if (_active != null) return;
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(_dialog.Token);
        _active = operation;
        var model = Selected;
        bool verify = path == null && _verify;
        string action = path != null ? "正在导入" : verify ? "正在校验" : "正在下载";
        _dialog.ShowError("");
        _actions.IsEnabled = _picker.IsEnabled = false;
        _cancel.Visibility = Visibility.Visible;
        _status.Text = action + "…";
        var progress = new Progress<double>(value =>
        {
            if (_active == operation && !operation.IsCancellationRequested)
                _status.Text = $"{action} {model.Label}  ·  {value:P0}";
        });
        try
        {
            if (path != null) await _speech.Models.ImportAsync(model, path, progress, operation.Token);
            else if (verify) await _speech.Models.VerifyAsync(model, progress, operation.Token);
            else await _speech.Models.EnsureAsync(model, progress, operation.Token);
            Update($"{model.Label} 已就绪，校验通过。");
        }
        catch (Exception) when (operation.IsCancellationRequested) { Update("已取消操作。"); }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            _app.Log.Write(DiagnosticEvent.SpeechError, error: error);
            Update(repair: verify && error is InvalidDataException);
            _dialog.ShowError(error switch
            {
                InvalidDataException => error.Message,
                HttpRequestException or OperationCanceledException => "下载模型超时或网络不可用，请重试或导入本地模型。",
                _ => "无法读写模型文件，请检查文件路径、磁盘空间和目录权限。"
            });
        }
        finally
        {
            _active = null;
            _actions.IsEnabled = _picker.IsEnabled = true;
            _speech.RefreshModels();
        }
    }

    private void Remove()
    {
        var model = Selected;
        if (!Sheet.Confirm(_dialog, "移除语音模型", $"确认删除播放器模型目录中的 {model.Label} 文件？", "移除"))
            return;
        try
        {
            File.Delete(_speech.Models.PathFor(model));
            _speech.RefreshModels();
            Update($"已移除 {model.Label}。");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            _dialog.ShowError("无法移除模型，请检查文件占用和目录权限。");
        }
    }
}
