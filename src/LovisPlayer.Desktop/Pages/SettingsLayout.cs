using System.Windows.Automation;

namespace LovisPlayer.Desktop;

public partial class MainWindow
{
    // RouteIndex is stable even when the order of categories changes. Switching
    // tabs replaces the current settings entry, so Back still returns to the film.
    private sealed record SettingsCategory(int RouteIndex, string Title, string Icon, params SettingsGroup[] Groups);
    private sealed record SettingsGroup(string Title, params SettingItem[] Items)
    {
        private GlassBorder? _panel;
        public GlassBorder Panel => _panel ??= Card(new StackPanel());
        public StackPanel Rows => (StackPanel)Panel.Child!;
    }

    // Keep the searchable text independent of user data. Only matching controls
    // are created, and filtering reuses them (including edits to sliders).
    private sealed class SettingItem(string terms, Func<FrameworkElement> create)
    {
        private FrameworkElement? _view;
        public string Terms => terms;
        public FrameworkElement View => _view ??= create();
    }

    private void SettingsPage()
    {
        var catalog = SettingsCatalog();
        var active = catalog.FirstOrDefault(c => c.RouteIndex == Current.PageIndex) ?? catalog[0];
        var filter = Field("", "查找设置");
        var status = Txt("", 13, "Muted");
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        var heading = Row(Txt("设置", 26, "Text", true).Space(right: 20), SettingsFilter(filter));
        var categories = SettingsTabs(catalog, active, filter);
        var sections = new StackPanel();
        Page.MaxWidth = 1160;
        Page.Children.Add(Sides(heading, status).Space(top: 12, bottom: 20));
        Page.Children.Add(categories.Space(bottom: 20));
        Page.Children.Add(sections);
        UpdateSections();
        filter.TextChanged += (_, _) =>
        {
            UpdateSections();
            Scroller.StopMotion();
            Scroller.ScrollToTop();
        };

        void UpdateSections()
        {
            string[] words = filter.Text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            bool searching = words.Length != 0;
            int count = 0;
            sections.Children.Clear();
            categories.Visibility = searching ? Visibility.Collapsed : Visibility.Visible;
            foreach (var category in catalog)
            {
                if (!searching && category != active) continue;
                foreach (var group in category.Groups)
                {
                    group.Rows.Children.Clear();
                    foreach (var item in group.Items)
                    {
                        if (searching)
                        {
                            string text = $"{category.Title} {group.Title} {item.Terms}";
                            if (!words.All(word => text.Contains(word, StringComparison.OrdinalIgnoreCase))) continue;
                        }
                        if (group.Rows.Children.Count > 0)
                            group.Rows.Children.Add(Rule());
                        group.Rows.Children.Add(item.View);
                        count++;
                    }
                    if (group.Rows.Children.Count == 0) continue;
                    string title = searching ? $"{category.Title}  ·  {group.Title}" : group.Title;
                    sections.Children.Add(Txt(title, 16, "Text", true).Space(
                        top: sections.Children.Count == 0 ? 0 : 20, bottom: 8));
                    group.Panel.Padding = new Thickness(20, 0, 20, 0);
                    sections.Children.Add(group.Panel);
                }
            }

            status.Text = searching ? $"找到 {count} 项设置" : "更改自动保存到当前 Windows 账号";
            if (count == 0)
            {
                var empty = Column(Txt("没有匹配的设置", 16, "Text", true),
                    Txt("试试更短的名称，如「字幕」或「缓存」。", 13, "Muted").Space(top: 4));
                sections.Children.Add(Card(Sides(empty, Btn("返回全部分类", filter.Clear)), padding: 20));
            }
        }
    }

    private static Grid SettingsFilter(TextBox field)
    {
        field.MaxLength = 80;
        field.Style = (Style)Application.Current.FindResource("EmbeddedField");
        field.Padding = new Thickness(0);
        field.Margin = new Thickness(36, 0, 36, 0);
        var icon = Icon(Glyph.Filter, 14, "Body");
        icon.IsHitTestVisible = false;
        icon.HorizontalAlignment = HorizontalAlignment.Left;
        var hint = Txt("查找设置", 14, "Muted");
        hint.IsHitTestVisible = false;
        var clear = Symbol(Glyph.Close, "清除设置查找", () => { field.Clear(); field.Focus(); }, 12);
        clear.HorizontalAlignment = HorizontalAlignment.Right;
        clear.Visibility = Visibility.Collapsed;
        var box = new LiquidGlass { Kind = GlassKind.Inset, Radius = Corners.Control, Width = 232, Height = 36 };
        box.Children.Add(field);
        box.Children.Add(icon.Space(left: 12));
        box.Children.Add(hint.Space(left: 40));
        box.Children.Add(clear);
        box.MouseLeftButtonDown += (_, e) =>
        {
            if (e.Handled) return;
            field.Focus();
            e.Handled = true;
        };
        void Update()
        {
            hint.Visibility = !field.IsKeyboardFocused && field.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            clear.Visibility = field.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        field.IsKeyboardFocusedChanged += (_, _) => Update();
        field.TextChanged += (_, _) => Update();
        field.PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape) return;
            if (field.Text.Length > 0) field.Clear();
            else Keyboard.ClearFocus();
            e.Handled = true;
        };
        return box;
    }

    private LiquidGlass SettingsTabs(SettingsCategory[] catalog, SettingsCategory active, TextBox filter)
    {
        var grid = new Grid();
        var icons = new List<TextBlock>();
        KeyboardNavigation.SetDirectionalNavigation(grid, KeyboardNavigationMode.Cycle);
        AutomationProperties.SetName(grid, "设置分类");
        foreach (var category in catalog)
        {
            bool current = category == active;
            var button = Btn(category.Title, () =>
            {
                if (current) filter.Clear();
                else Navigate(Current with { PageIndex = category.RouteIndex }, true);
            }, current ? "GlassSelection" : "Quiet");
            var icon = Icon(category.Icon, 15, current ? "BrandAccent" : "Body");
            var text = Txt(category.Title, 14, current ? "Text" : "Body", current);
            button.Content = Row(icon.Space(right: 8), text);
            button.Padding = new Thickness(2, 0, 2, 0);
            button.Height = 38;
            AutomationProperties.SetItemStatus(button, current ? "当前分类" : "");
            AutomationProperties.SetHelpText(button, string.Join("、", category.Groups.Select(g => g.Title)));
            Grid.SetColumn(button, grid.ColumnDefinitions.Count);
            // Give longer labels proportionately more space. Even with an
            // expanded rail at minimum window width all eight titles still fit.
            double weight = category.Title.Length * 14 + 48;
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(weight, GridUnitType.Star) });
            grid.Children.Add(button);
            icons.Add(icon);
        }
        grid.SizeChanged += (_, args) =>
        {
            var visibility = args.NewSize.Width >= 812 ? Visibility.Visible : Visibility.Collapsed;
            foreach (var icon in icons) icon.Visibility = visibility;
        };
        return Toolbar(grid, HorizontalAlignment.Stretch);
    }

    private static SettingItem Setting(string label, string help, Func<FrameworkElement> create, string terms = "") =>
        new($"{label} {help} {terms}", () =>
        {
            var control = create();
            control.VerticalAlignment = VerticalAlignment.Center;
            if (string.IsNullOrEmpty(AutomationProperties.GetName(control)))
                AutomationProperties.SetName(control, label);
            AutomationProperties.SetHelpText(control, help);
            var description = Column(Txt(label, 14, "Text", true, wrap: true));
            if (help.Length > 0)
                description.Children.Add(Txt(help, 12.5, "Muted", wrap: true).Space(top: 4));
            description.VerticalAlignment = VerticalAlignment.Center;
            var row = Sides(description.Space(right: 20), control);
            row.MinHeight = help.Length > 0 ? 44 : 32;
            double gap = help.Length > 0 ? 10 : 5;
            return row.Space(top: gap, bottom: gap);
        });
}
