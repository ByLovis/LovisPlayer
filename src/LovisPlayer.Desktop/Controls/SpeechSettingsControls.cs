using System.Windows.Automation;
using Microsoft.Win32;

namespace LovisPlayer.Desktop.Controls;

/// <summary>Shared preferences for the library and the player's live captions drawer.</summary>
internal sealed class SpeechSettingsControls(PlayerServices app)
{
    private static readonly (string Label, string Code)[] Languages =
    [
        ("自动检测", ""), ("中文", "zh"), ("英语", "en"), ("日语", "ja"), ("韩语", "ko"),
        ("粤语", "yue"), ("法语", "fr"), ("德语", "de"), ("西班牙语", "es"), ("俄语", "ru"),
        ("意大利语", "it"), ("葡萄牙语", "pt"), ("泰语", "th"), ("越南语", "vi")
    ];

    private ComboBox? _picker;
    private bool _syncing;
    internal SpeechRecognitionOptions Preferences => app.Settings.SpeechRecognition;
    internal CaptionModels Models { get; } = new(Path.Combine(app.Store.DirectoryPath, "speech-models"));
    private int LanguageIndex => Math.Max(0, Array.FindIndex(Languages, l => l.Code == Preferences.Language));
    internal string Language => Languages[LanguageIndex].Code;
    internal bool Installed(CaptionModel model) => File.Exists(Models.PathFor(model));

    // Persist stable IDs. Older profiles still prefer an installed model, then Base.
    internal CaptionModel Model => CaptionModels.All.FirstOrDefault(m => m.Id == Preferences.Model)
        ?? CaptionModels.All.FirstOrDefault(Installed) ?? CaptionModels.All[1];

    internal static OpenFileDialog ImportPicker(CaptionModel model) =>
        new() { Filter = $"GGML 模型|ggml-{model.Id}.bin|模型文件|*.bin" };

    internal ComboBox ModelPicker(Action? changed = null, double width = double.NaN)
    {
        var picker = Choices([], -1, i =>
        {
            if (_syncing) return;
            Preferences.Model = CaptionModels.All[i].Id;
            app.Save();
            changed?.Invoke();
        }, width);
        _picker = picker;
        RefreshModels();
        AutomationProperties.SetName(picker, "语音模型");
        picker.IsVisibleChanged += (_, _) => { if (picker.IsVisible) RefreshModels(); };
        return picker;
    }

    internal void RefreshModels()
    {
        if (_picker is not { } picker) return;
        var models = CaptionModels.All;
        var selected = Model;
        var labels = models.Select(m => $"{m.Label}  ·  {m.Bytes / 1048576d:0} MiB" +
            (Installed(m) ? "  已安装" : "")).ToList();
        Sync(() =>
        {
            if (!picker.Items.Cast<string>().SequenceEqual(labels)) picker.ItemsSource = labels;
            picker.SelectedIndex = Enumerable.Range(0, models.Count).First(i => models[i] == selected);
        });
    }

    internal ComboBox LanguagePicker(double width = double.NaN)
    {
        var language = Choices(Languages.Select(l => l.Label), LanguageIndex, i =>
        {
            if (_syncing) return;
            Preferences.Language = Languages[i].Code;
            app.Save();
        }, width);
        AutomationProperties.SetName(language, "识别语言");
        language.IsVisibleChanged += (_, _) => { if (language.IsVisible) Sync(() => language.SelectedIndex = LanguageIndex); };
        return language;
    }

    internal CheckBox CpuOnly() => Toggle("仅使用 CPU", () => Preferences.CpuOnly, v => Preferences.CpuOnly = v);
    internal CheckBox CacheResults() => Toggle("缓存识别结果", () => Preferences.CacheResults, v => Preferences.CacheResults = v);
    internal CheckBox PlaybackAudio(Action? changed = null, bool? forced = null) =>
        Toggle("直接识别播放声音", () => forced ?? Preferences.PreferPlaybackAudio, v =>
        {
            Preferences.PreferPlaybackAudio = v;
            changed?.Invoke();
        });

    private CheckBox Toggle(string name, Func<bool> read, Action<bool> write)
    {
        var toggle = Switch(read(), value =>
        {
            if (_syncing) return;
            write(value);
            app.Save();
        });
        AutomationProperties.SetName(toggle, name);
        toggle.IsVisibleChanged += (_, _) => { if (toggle.IsVisible) Sync(() => toggle.IsChecked = read()); };
        return toggle;
    }

    // The library can remain loaded and hidden while the player changes preferences.
    private void Sync(Action refresh)
    {
        _syncing = true;
        try { refresh(); }
        finally { _syncing = false; }
    }
}
