using System.Windows;
using LovisPlayer.Desktop.Controls;

namespace LovisPlayer.UiTests;

// CenterOwner can move dialogs back onto the desktop. The setter takes effect when
// Sheet assigns its style, before WPF creates either the HWND or a modal dispatcher.
internal sealed class OffscreenSheets : IDisposable
{
    private static readonly DependencyProperty OffScreen = DependencyProperty.RegisterAttached(
        "OffScreen", typeof(bool), typeof(OffscreenSheets), new PropertyMetadata(false, (target, args) =>
        {
            if (target is Sheet dialog && args.NewValue is true) HideFromDesktop(dialog);
        }));

    private readonly ResourceDictionary _scope;

    internal OffscreenSheets()
    {
        var app = Application.Current;
        var style = new Style(typeof(Window), (Style)app.FindResource(typeof(Window)));
        style.Setters.Add(new Setter(OffScreen, true));
        _scope = new ResourceDictionary { [typeof(Window)] = style };
        app.Resources.MergedDictionaries.Add(_scope);
    }

    internal static void HideFromDesktop(Window window)
    {
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Left = Math.Min(-24000, SystemParameters.VirtualScreenLeft - 3000);
        window.Top = Math.Min(-24000, SystemParameters.VirtualScreenTop - 3000);
        window.Opacity = 0;
        window.ShowActivated = window.ShowInTaskbar = false;
    }

    internal static bool Hidden(Window window) => window.WindowStartupLocation == WindowStartupLocation.Manual &&
        !window.ShowActivated && !window.ShowInTaskbar && window.Opacity == 0 &&
        window.Left + window.Width < SystemParameters.VirtualScreenLeft;

    public void Dispose() => Application.Current.Resources.MergedDictionaries.Remove(_scope);
}
