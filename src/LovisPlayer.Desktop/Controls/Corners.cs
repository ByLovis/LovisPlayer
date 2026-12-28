namespace LovisPlayer.Desktop.Controls;

/// <summary>Shared DIP radii for WPF templates, artwork clips and glass surfaces.</summary>
public static class Corners
{
    public const double Small = 6;
    public const double Control = 8;
    public const double Panel = 12;
    public const double Window = Panel;

    public static readonly CornerRadius SmallRadius = new(Small);
    public static readonly CornerRadius ControlRadius = new(Control);
    public static readonly CornerRadius PanelRadius = new(Panel);
    public static readonly CornerRadius WindowRadius = new(Window);
    public static readonly CornerRadius FocusInset = new(Control - 1);

    // WindowChrome with zero glass passes this value to CreateRoundRectRgn
    // as an ellipse diameter. Keep the native edge aligned with the WPF HUD.
    public static readonly CornerRadius ChromeRadius = new(2 * Window);
}
