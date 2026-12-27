using System.Runtime.InteropServices;

namespace LovisPlayer.Playback;

/// <summary>
/// DisplayConfig distinguishes HDR from Windows' wide color gamut mode. DXGI reports
/// the active output's luminance. Neither path changes any system-wide setting.
/// </summary>
internal static class WindowsDisplay
{
    private const int ActivePaths = 2;
    private const int InsufficientBuffer = 122;
    private const int Hdr10ColorSpace = 12; // DXGI_COLOR_SPACE_RGB_FULL_G2084_NONE_P2020

    public static DisplayInfo Read(nint hwnd)
    {
        if (!OperatingSystem.IsWindows()) return new();
        nint monitor = MonitorFromWindow(hwnd, hwnd == 0 ? 1 : 2);
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (monitor == 0 || !GetMonitorInfoW(monitor, ref info)) return new();

        var dxgi = ReadOutput(monitor);
        var output = new DisplayInfo
        {
            Detected = dxgi.HasValue,
            Name = info.DeviceName,
            BitsPerColor = dxgi?.BitsPerColor ?? 0,
            HdrSupported = dxgi?.ColorSpace == Hdr10ColorSpace,
            HdrEnabled = dxgi?.ColorSpace == Hdr10ColorSpace,
            PeakNits = dxgi?.MaxLuminance is > 0 and <= 10000 ? Math.Round(dxgi.Value.MaxLuminance) : 0
        };

        foreach (var path in Paths())
        {
            var source = new SourceName { Header = Header.For<SourceName>(1, path.SourceAdapter, path.SourceId) };
            if (GetSourceName(ref source) != 0 ||
                !string.Equals(source.Name, info.DeviceName, StringComparison.OrdinalIgnoreCase)) continue;

            var target = new TargetName { Header = Header.For<TargetName>(2, path.TargetAdapter, path.TargetId) };
            if (GetTargetName(ref target) == 0 && !string.IsNullOrWhiteSpace(target.Name))
                output = output with { Name = target.Name.Trim() };

            // DISPLAYCONFIG_GET_ADVANCED_COLOR_INFO_2, on Windows 11 24H2 and later.
            var color = new ColorInfo { Header = Header.For<ColorInfo>(15, path.TargetAdapter, path.TargetId) };
            if (GetColorInfo(ref color) == 0)
            {
                return output with
                {
                    Detected = true,
                    HdrSupported = (color.Flags & 16) != 0 || color.ActiveMode == 2,
                    HdrEnabled = color.ActiveMode == 2,
                    BitsPerColor = color.Depth > 0 ? color.Depth : output.BitsPerColor
                };
            }

            // Earlier Windows releases accept the same structure without activeColorMode.
            color.Header.Type = 9;
            color.Header.Size -= sizeof(int);
            if (GetColorInfo(ref color) == 0)
            {
                bool wideOnly = (color.Flags & 4) != 0;
                return output with
                {
                    Detected = true,
                    HdrSupported = output.HdrEnabled || ((color.Flags & 1) != 0 && !wideOnly),
                    HdrEnabled = dxgi.HasValue ? output.HdrEnabled : (color.Flags & 10) == 2 && !wideOnly,
                    BitsPerColor = color.Depth > 0 ? color.Depth : output.BitsPerColor
                };
            }
        }
        return output;
    }

    private static DisplayPath[] Paths()
    {
        // A monitor may appear/disappear between querying counts and reading the topology.
        for (int attempt = 0; attempt < 3; attempt++)
        {
            if (GetDisplayConfigBufferSizes(ActivePaths, out int paths, out int modes) != 0 ||
                paths is < 1 or > 1024 || modes is < 1 or > 4096) break;
            var array = new DisplayPath[paths];
            int result = QueryDisplayConfig(ActivePaths, ref paths, array, ref modes, new DisplayMode[modes], 0);
            if (result == 0) return array.AsSpan(0, paths).ToArray();
            if (result != InsufficientBuffer) break;
        }
        return [];
    }

    private static OutputDescription? ReadOutput(nint monitor)
    {
        Guid factoryId = new("7b7166ec-21c7-44ae-b21a-c9ae321ae369"); // IDXGIFactory
        Guid outputId = new("068346e8-aaec-4b84-add7-137f513f77a1"); // IDXGIOutput6
        if (CreateDXGIFactory(ref factoryId, out nint factory) < 0) return null;
        try
        {
            var enumAdapters = Method<Enumerate>(factory, 7);
            for (int a = 0; enumAdapters(factory, a, out var adapter) >= 0; a++)
            {
                try
                {
                    var enumOutputs = Method<Enumerate>(adapter, 7);
                    for (int b = 0; enumOutputs(adapter, b, out var output) >= 0; b++)
                    {
                        try
                        {
                            if (Marshal.QueryInterface(output, in outputId, out var output6) < 0) continue;
                            try
                            {
                                // IDXGIOutput6::GetDesc1 is the first method added by interface version 6.
                                if (Method<GetDescription>(output6, 27)(output6, out var desc) >= 0 &&
                                    desc.Monitor == monitor) return desc;
                            }
                            finally { Marshal.Release(output6); }
                        }
                        finally { Marshal.Release(output); }
                    }
                }
                finally { Marshal.Release(adapter); }
            }
        }
        finally { Marshal.Release(factory); }
        return null;
    }

    private static T Method<T>(nint instance, int slot) where T : Delegate =>
        Marshal.GetDelegateForFunctionPointer<T>(Marshal.ReadIntPtr(Marshal.ReadIntPtr(instance), slot * nint.Size));

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int Enumerate(nint instance, int index, out nint result);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetDescription(nint instance, out OutputDescription data);

    // ABI layouts for win-x64. Only the fields consumed above are marshaled.
    [StructLayout(LayoutKind.Explicit, Size = 152)]
    private struct OutputDescription
    {
        [FieldOffset(88)] public nint Monitor;
        [FieldOffset(96)] public int BitsPerColor;
        [FieldOffset(100)] public int ColorSpace;
        [FieldOffset(140)] public float MaxLuminance;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MonitorInfo
    {
        public int Size, Left, Top, Right, Bottom, WorkLeft, WorkTop, WorkRight, WorkBottom, Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceName;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct Header
    {
        public int Type, Size;
        public long Adapter;
        public int Id;

        public static Header For<T>(int type, long adapter, int id) => new()
        {
            Type = type,
            Size = Marshal.SizeOf<T>(),
            Adapter = adapter,
            Id = id
        };
    }

    [StructLayout(LayoutKind.Explicit, Size = 72)]
    private struct DisplayPath
    {
        [FieldOffset(0)] public long SourceAdapter;
        [FieldOffset(8)] public int SourceId;
        [FieldOffset(20)] public long TargetAdapter;
        [FieldOffset(28)] public int TargetId;
    }

    [StructLayout(LayoutKind.Sequential, Size = 64)]
    private struct DisplayMode;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SourceName
    {
        public Header Header;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Name;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode, Size = 420)]
    private struct TargetName
    {
        public Header Header;
        public int Flags, Technology, Edid, Connector;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string Name;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ColorInfo
    {
        public Header Header;
        public int Flags, Encoding, Depth, ActiveMode;
    }

    [DllImport("user32.dll")]
    private static extern nint MonitorFromWindow(nint hwnd, int flags);
    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool GetMonitorInfoW(nint monitor, ref MonitorInfo info);
    [DllImport("user32.dll")]
    private static extern int GetDisplayConfigBufferSizes(int flags, out int paths, out int modes);
    [DllImport("user32.dll")]
    private static extern int QueryDisplayConfig(int flags, ref int paths, [Out] DisplayPath[] data,
        ref int modes, [Out] DisplayMode[] modesData, nint topology);
    [DllImport("user32.dll", EntryPoint = "DisplayConfigGetDeviceInfo")]
    private static extern int GetSourceName(ref SourceName data);
    [DllImport("user32.dll", EntryPoint = "DisplayConfigGetDeviceInfo")]
    private static extern int GetTargetName(ref TargetName data);
    [DllImport("user32.dll", EntryPoint = "DisplayConfigGetDeviceInfo")]
    private static extern int GetColorInfo(ref ColorInfo data);
    [DllImport("dxgi.dll")]
    private static extern int CreateDXGIFactory(ref Guid id, out nint result);
}
