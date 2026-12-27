using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;

namespace LovisPlayer.UiTests;

/// <summary>Only installed in the test process. Never touches other processes' windows or input.</summary>
internal sealed class BackgroundWindows
{
    private const int ExtendedStyle = -20;
    private const int NoActivate = 0x08000000;
    private static readonly DependencyProperty Guard = DependencyProperty.RegisterAttached(
        "Guard", typeof(BackgroundWindows), typeof(BackgroundWindows), new PropertyMetadata(null, (target, args) =>
        {
            if (args.NewValue is BackgroundWindows guard && target is Window window)
            {
                window.ShowActivated = false;
                window.SourceInitialized += guard.Protect;
            }
        }));

    private int _activations, _focusChanges, _protected;

    public BackgroundWindows(Application application)
    {
        var style = new Style(typeof(Window), (Style)application.FindResource(typeof(Window)));
        style.Setters.Add(new Setter(Guard, this));
        application.Resources.MergedDictionaries.Add(new ResourceDictionary { [typeof(Window)] = style });
        application.Activated += (_, _) => _activations++;
        EventManager.RegisterClassHandler(typeof(Window), Keyboard.PreviewGotKeyboardFocusEvent,
            new KeyboardFocusChangedEventHandler((_, e) => { if (e.NewFocus != null) e.Handled = true; }), true);
        EventManager.RegisterClassHandler(typeof(Window), Keyboard.GotKeyboardFocusEvent,
            new KeyboardFocusChangedEventHandler((_, _) => _focusChanges++), true);
    }

    private void Protect(object? sender, EventArgs e)
    {
        if (sender is not Window window) return;
        window.SourceInitialized -= Protect;
        nint handle = new WindowInteropHelper(window).Handle;
        int style = GetWindowLong(handle, ExtendedStyle);
        if (style == 0 && Marshal.GetLastPInvokeError() != 0) throw new Win32Exception();
        if (SetWindowLong(handle, ExtendedStyle, style | NoActivate) == 0 && Marshal.GetLastPInvokeError() != 0)
            throw new Win32Exception();
        window.Activated += (_, _) => Console.Error.WriteLine($"Unexpected activation of {window.GetType().Name}.");
        _protected++;
    }

    public void Verify()
    {
        Console.WriteLine($"Background windows: protected={_protected}, activations={_activations}, keyboard focus={_focusChanges}.");
        if (_protected == 0 || _activations != 0 || _focusChanges != 0)
            throw new InvalidOperationException("Offline windows were unprotected or took focus.");
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW", SetLastError = true)]
    private static extern int GetWindowLong(nint hwnd, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongW", SetLastError = true)]
    private static extern int SetWindowLong(nint hwnd, int index, int value);
}
