namespace LovisPlayer.Playback;

/// <summary>Windows display state for the monitor containing most of the video host.</summary>
public sealed record DisplayInfo
{
    public string Name { get; init; } = "";
    public bool HdrEnabled { get; init; }
    public bool HdrSupported { get; init; }
    public int BitsPerColor { get; init; }
    public double PeakNits { get; init; }
    public bool Detected { get; init; }

    public static DisplayInfo ForWindow(nint hwnd) => WindowsDisplay.Read(hwnd);
}
