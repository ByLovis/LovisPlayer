using System.Windows.Automation;

namespace LovisPlayer.Desktop.Controls;

/// <summary>Edit a private draft. Neither adding a row nor typing a URL contacts a service.</summary>
internal sealed class DanmuSourceList : StackPanel
{
    private sealed record Entry(DockPanel Row, TextBlock Label, TextBox Address, Button Remove);
    private readonly List<Entry> _entries = [];
    private readonly Button _add;
    internal event Action? Changed;

    internal DanmuSourceList(string[] addresses)
    {
        _add = Btn("添加服务", () => Add("", focus: true), "InlineAction", Glyph.Add);
        Children.Add(Sides(Txt("弹幕来源", 15, "Text", true), _add));
        Children.Add(Txt($"每行填写一个含令牌的根地址，最多 {DanmuApi.MaxSources} 个。支持以 /api/v2 结尾的地址。",
            12.5, "Muted", wrap: true).Space(top: 6, bottom: 4));
        foreach (string address in addresses.DefaultIfEmpty("")) Add(address, focus: false);
    }

    private static bool HasValue(Entry entry) => entry.Address.Text.Length > 0;

    internal bool HasAddresses => _entries.Any(HasValue);

    private void Add(string value, bool focus)
    {
        var label = Txt("", 13, "Body", true);
        var host = Txt("", 12, "Muted");
        var identity = Column(label, host);
        identity.Width = 142;
        identity.VerticalAlignment = VerticalAlignment.Center;
        var input = new TextBox
        {
            Text = value,
            MaxLength = 4096,
            MinHeight = 40,
            MaxHeight = 84,
            TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        };
        var remove = Symbol(Glyph.Remove, "移除来源", () => Remove(input), 14);
        var row = new DockPanel();
        row.Children.Add(identity.Space(right: 12));
        DockPanel.SetDock(remove, Dock.Right);
        row.Children.Add(remove.Space(left: 8));
        row.Children.Add(input);
        _entries.Add(new(row, label, input, remove));
        Children.Add(row.Space(top: 10));
        // Keep the full address in the editor only. The label identifies the host.
        void ShowHost(string address)
        {
            host.Text = Uri.TryCreate(address.Trim(), UriKind.Absolute, out var uri) &&
                Endpoints.IsWeb(uri) && uri.UserInfo.Length == 0 ? uri.Authority : "";
            host.Visibility = host.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        }
        ShowHost(value);
        input.TextChanged += (_, _) =>
        {
            host.Visibility = Visibility.Collapsed;
            Refresh();
        };
        input.LostKeyboardFocus += (_, _) => ShowHost(input.Text);
        Refresh();
        if (focus) input.Loaded += (_, _) =>
        {
            if (IsKeyboardFocusWithin) input.Focus();
            input.BringIntoView();
        };
    }

    private void Remove(TextBox input)
    {
        int index = _entries.FindIndex(item => item.Address == input);
        if (index < 0) return;
        bool focus = IsKeyboardFocusWithin;
        if (_entries.Count > 1)
        {
            Children.Remove(_entries[index].Row);
            _entries.RemoveAt(index);
        }
        input.Clear();
        Refresh();
        if (focus) _entries[Math.Min(index, _entries.Count - 1)].Address.Focus();
    }

    private void Refresh()
    {
        for (int i = 0; i < _entries.Count; i++)
        {
            var entry = _entries[i];
            entry.Label.Text = $"来源 {i + 1}";
            AutomationProperties.SetName(entry.Address, i == 0 ? "danmu_api 服务地址" : $"danmu_api 服务地址 {i + 1}");
            entry.Remove.ToolTip = $"移除来源 {i + 1}";
            AutomationProperties.SetName(entry.Remove, (string)entry.Remove.ToolTip);
            entry.Remove.IsEnabled = _entries.Count > 1 || HasValue(entry);
        }
        _add.IsEnabled = _entries.Count < DanmuApi.MaxSources;
        Changed?.Invoke();
    }

    internal string[] Read()
    {
        var addresses = new List<string>();
        foreach (var entry in _entries)
        {
            var address = entry.Address.Text.Trim();
            if (address.Length == 0) continue;
            try { DanmuApi.ServiceRoot(address); }
            catch (ArgumentException ex)
            {
                entry.Address.BringIntoView();
                throw new ArgumentException($"{entry.Label.Text} 的地址无效。{ex.Message}", ex);
            }
            addresses.Add(address);
        }
        return DanmuApi.NormalizeAddresses(addresses);
    }
}
