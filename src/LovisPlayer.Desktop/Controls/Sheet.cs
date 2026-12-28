using System.Windows.Shell;

namespace LovisPlayer.Desktop.Controls;

/// <summary>Owned, cancellable form. It stays open on validation errors and never shows raw network exceptions.</summary>
internal sealed class Sheet : Window
{
    private readonly CancellationTokenSource _lifetime = new();
    private readonly TextBlock _error = Txt("", 13, "Danger", wrap: true);
    private readonly StackPanel _actions = Row();
    private bool _closed;
    internal PointerLight PageLight { get; } = new();
    public StackPanel Body { get; } = new();
    public CancellationToken Token => _lifetime.Token;

    public Sheet(Window owner, string title, double width = 460)
    {
        Owner = owner;
        LiquidGlass.Configure(this, LiquidGlass.GetAppearance(owner));
        Title = title;
        Width = width;
        MaxHeight = Math.Max(400, SystemParameters.WorkArea.Height - 64);
        SizeToContent = SizeToContent.Height;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        Style = (Style)Application.Current.FindResource(typeof(Window));
        WindowChrome.SetWindowChrome(this, new()
        {
            CaptionHeight = 0,
            ResizeBorderThickness = new(0),
            GlassFrameThickness = new(0),
            CornerRadius = Corners.ChromeRadius,
            UseAeroCaptionButtons = false
        });
        SourceInitialized += (_, _) => WindowBounds.TrackCorners(this, new System.Windows.Interop.WindowInteropHelper(this).Handle);
        var header = Sides(Txt(title, 20, "Text", true), Symbol(Glyph.Close, "关闭", Close, 13));
        header.Background = Brushes.Transparent;
        header.MouseLeftButtonDown += (_, e) => { if (!e.Handled && e.LeftButton == MouseButtonState.Pressed) DragMove(); };
        var root = new DockPanel();
        DockPanel.SetDock(header, Dock.Top);
        root.Children.Add(header.Space(bottom: 8));
        _error.Visibility = Visibility.Collapsed;
        _actions.HorizontalAlignment = HorizontalAlignment.Right;
        var footer = Column(_error.Space(top: 12), _actions);
        DockPanel.SetDock(footer, Dock.Bottom);
        root.Children.Add(footer);
        root.Children.Add(new SmoothScrollViewer
        {
            Content = Body,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        });
        Background = ColorOf("LibraryBackdrop");
        var surface = new Grid { Background = Brushes.Transparent, ClipToBounds = true };
        surface.Children.Add(new GlassBorder { Kind = GlassKind.Panel, CornerRadius = Corners.WindowRadius, IsHitTestVisible = false });
        surface.Children.Add(root.Space(24, 20, 24, 24));
        surface.Children.Add(PageLight);
        Content = surface;
        PageLight.Attach(this);
        PreviewKeyDown += (_, e) => CancelOnEscape(this, e);
        Closed += (_, _) =>
        {
            _closed = true;
            _lifetime.Cancel();
            _lifetime.Dispose();
        };
    }

    // An owned window can receive a key from its owner's preview route. Never allow
    // a dialog shortcut to dismiss the player, change tracks or navigate the library.
    internal static bool OwnsInput(Window owner, KeyEventArgs e)
    {
        if (owner.OwnedWindows.OfType<Sheet>().LastOrDefault(w => w.IsVisible) is not { } modal) return false;
        CancelOnEscape(modal, e);
        return true;
    }

    private static void CancelOnEscape(Sheet modal, KeyEventArgs e)
    {
        if (e.Handled || e.Key != Key.Escape || Keyboard.FocusedElement is ComboBox { IsDropDownOpen: true }) return;
        e.Handled = true;
        if (!e.IsRepeat) modal.Close();
    }

    internal static void DismissOwned(Window owner)
    {
        foreach (var modal in owner.OwnedWindows.OfType<Sheet>().Where(w => w.IsVisible).ToArray())
            modal.Close();
    }

    public void Hint(string text) => Body.Children.Add(Txt(text, 13, "Muted", wrap: true).Space(top: 8, bottom: 4));

    internal void ShowError(string message)
    {
        _error.Text = message;
        _error.Visibility = message.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    public void Submit(string label, Func<CancellationToken, Task> accept, bool destructive = false)
    {
        var cancel = Btn("取消", Close, "SoftAction");
        var ok = Btn(label, () => { }, destructive ? "Destructive" : "Primary");
        ok.IsDefault = true;
        ok.MinWidth = 96;
        _actions.Margin = new(0, 24, 0, 0);
        _actions.Children.Add(cancel.Space(right: 8));
        _actions.Children.Add(ok);
        ok.Click += async (_, _) =>
        {
            if (!ok.IsEnabled) return;
            _error.Visibility = Visibility.Collapsed;
            ok.IsEnabled = Body.IsEnabled = false;
            ok.MinWidth = Math.Max(ok.MinWidth, ok.ActualWidth);
            ok.Content = "请稍候…";
            try
            {
                await accept(Token);
                if (!_closed) DialogResult = true;
            }
            catch (Exception error)
            {
                if (_closed) return;
                ShowError(Failure(error));
                ok.Content = label;
                ok.IsEnabled = Body.IsEnabled = true;
            }
        };
    }

    public void Option(string label, string detail, string glyph, Action action, bool active = false)
    {
        var description = Column(Txt(label, 14, "Text", true), Txt(detail, 13, "Muted").Space(top: 4));
        var dock = new DockPanel();
        dock.Children.Add(Icon(glyph, 20, "Body").Space(right: 16));
        dock.Children.Add(Sides(description.Space(right: 12), Icon(active ? Glyph.Check : Glyph.Right, 12, active ? "BrandAccent" : "Muted")));
        var option = Btn(label, () => { Close(); action(); }, "SoftAction");
        option.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        option.Content = dock;
        option.Padding = new(12, 12, 12, 12);
        Body.Children.Add(option.Space(top: 8));
    }

    public static bool Confirm(Window owner, string title, string message, string accept, bool destructive = true)
    {
        var dialog = new Sheet(owner, title);
        dialog.Hint(message);
        dialog.Submit(accept, _ => Task.CompletedTask, destructive);
        return dialog.ShowDialog() == true;
    }
}
