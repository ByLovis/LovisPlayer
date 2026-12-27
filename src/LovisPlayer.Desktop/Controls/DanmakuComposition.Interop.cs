using System.Runtime.InteropServices;

namespace LovisPlayer.Desktop.Controls;

// Windows SDK ABI for the subset used by the comment plane. The numbers are
// vtable slots (including IUnknown). MSVC orders overloaded COM methods with
// the animation overload before the float overload. The app targets x64.
internal sealed partial class DanmakuComposition
{
    private const int Commit = 3, CreateVisual = 6, CreateSurface = 8, CreateEffect = 21,
        CreateAnimation = 23, CreateTargetForWindow = 24; // IDCompositionDesktopDevice
    private const int SetAnimationX = 3, SetX = 4, SetY = 6, SetEffect = 10, SetClipRect = 14,
        SetContent = 15, AddVisual = 16, RemoveVisual = 17, RemoveAllVisuals = 18; // IDCompositionVisual
    private const int SetRoot = 3, SetOpacity = 4;
    private const int CheckDeviceState = 26; // IDCompositionDevice, via QueryInterface
    private const int BeginDraw = 3, EndDraw = 4; // IDCompositionSurface
    private const int SetAbsoluteBeginTime = 4, AddCubic = 5, EndAnimation = 8;
    private const int CreateTextFormat = 15, CreateTextLayout = 18, CreateEllipsis = 20; // IDWriteFactory
    private const int SetTextAlignment = 3, SetParagraphAlignment = 4, SetWordWrapping = 5, SetTrimming = 9;
    private const int PushAxisAlignedClip = 45, PopAxisAlignedClip = 46;
    private const int CreateSolidColorBrush = 8, DrawTextLayout = 28, SetTextAntialiasMode = 34, Clear = 47;
    private static readonly Guid DxgiDevice = new("54ec77fa-1377-44e6-8c32-88fd5f44c84c");
    private static readonly Guid HealthDevice = new("c37ea93a-e7aa-450d-b16f-9746cb0407f3");
    private static readonly Guid CompositionDevice = new("5f4633fe-1e08-4cb8-8c75-ce24333f5602");
    private static readonly Guid WriteFactory = new("b859ee5a-d838-4b5b-a2e8-1adc7d93db48");
    private static readonly Guid D2DContext = new("e8f7fe7a-191c-466d-ad95-975678bda998");

    private static void Check(int hr)
    {
        if (hr < 0) throw new COMException("The comment composition device is unavailable.", hr);
    }

    private static void Release(ref nint value)
    {
        if (value != 0) Marshal.Release(value);
        value = 0;
    }

    private static T Method<T>(nint instance, int slot) where T : Delegate =>
        Marshal.GetDelegateForFunctionPointer<T>(Marshal.ReadIntPtr(Marshal.ReadIntPtr(instance), slot * nint.Size));

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct Origin(int X, int Y);
    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct PixelPoint(float X, float Y);
    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct Box(float Left, float Top, float Right, float Bottom);
    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct Rgba(float R, float G, float B, float A);
    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct Trimming(int Granularity, int Delimiter, int Count);

    private delegate int Operation(nint self);
    private delegate int Health(nint self, out int valid);
    private delegate int Put(nint self, nint value);
    private delegate int Create(nint self, out nint value);
    private delegate int Scalar(nint self, float value);
    private delegate int Target(nint self, nint hwnd, int aboveChildren, out nint target);
    private delegate int Insert(nint self, nint visual, int above, nint reference);
    private delegate int ClipRect(nint self, in Box rectangle);
    private delegate int Surface(nint self, int width, int height, int format, int alpha, out nint surface);
    private delegate int Draw(nint self, nint rect, in Guid iid, out nint context, out Origin offset);
    private delegate int BeginAt(nint self, long begin);
    private delegate int Cubic(nint self, double begin, float a, float b, float c, float d);
    private delegate int Finish(nint self, double end, float value);

    private delegate int NewFormat(nint self, [MarshalAs(UnmanagedType.LPWStr)] string family,
        nint collection, int weight, int style, int stretch, float size,
        [MarshalAs(UnmanagedType.LPWStr)] string locale, out nint format);
    private delegate int Mode(nint self, int value);
    private delegate int Ellipsis(nint self, nint format, out nint sign);
    private delegate int Trim(nint self, in Trimming options, nint sign);
    private delegate int TextLayout(nint self, [MarshalAs(UnmanagedType.LPWStr)] string text,
        int count, nint format, float width, float height, out nint layout);
    private delegate void PushClip(nint self, in Box bounds, int mode);
    private delegate void PopClip(nint self);
    private delegate void Erase(nint self, in Rgba color);
    private delegate void SetMode(nint self, int value);
    private delegate int Brush(nint self, in Rgba color, nint properties, out nint brush);
    private delegate void DrawLayout(nint self, PixelPoint origin, nint layout, nint brush, int options);

    [DllImport("d3d11.dll", ExactSpelling = true)]
    private static extern int D3D11CreateDevice(nint adapter, int driverType, nint software, int flags,
        nint levels, int count, int sdk, out nint device, out int feature, nint context);

    [DllImport("d2d1.dll", ExactSpelling = true)]
    private static extern int D2D1CreateDevice(nint dxgi, nint properties, out nint device);

    [DllImport("dwrite.dll", ExactSpelling = true)]
    private static extern int DWriteCreateFactory(int type, in Guid iid, out nint write);

    [DllImport("dcomp.dll", ExactSpelling = true)]
    private static extern int DCompositionCreateDevice2(nint renderingDevice, in Guid iid, out nint composition);
}
