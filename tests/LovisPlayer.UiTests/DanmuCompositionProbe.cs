using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using LovisPlayer.Core;
using LovisPlayer.Desktop;
using LovisPlayer.Desktop.Controls;
using LovisPlayer.Playback;

namespace LovisPlayer.UiTests;

/// <summary>
/// Opt-in pixel-motion probe. Samples only two synthetic windows constructed here.
/// No media, external input, monitor selection, screenshots or output files.
/// Windows Graphics Capture timestamps describe delivered window images, not
/// physical scan-out. Count both repeated positions and gaps between movements.
/// </summary>
internal static class DanmuCompositionProbe
{
    private const int Rows = 24;
    private const int DelayMs = 75;
    private const double SampleStart = .2, SampleEnd = 1.65;

    internal static async Task RunAsync()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 18362))
            throw new PlatformNotSupportedException("The window probe requires Windows Graphics Capture.");

        foreach (bool delay in new[] { false, true })
        {
            await RunFixtureAsync(native: true, delay);
            await RunFixtureAsync(native: false, delay);
        }
        Console.WriteLine("PASS  Sampled synthetic DirectComposition and WPF windows with and without a dispatcher stall.");
    }

    private static Window CreateWindow(FrameworkElement content, bool transparent) => new()
    {
        Width = 1440,
        Height = 810,
        Left = -24000,
        Top = -24000,
        WindowStartupLocation = WindowStartupLocation.Manual,
        WindowStyle = WindowStyle.None,
        ShowInTaskbar = false,
        ShowActivated = false,
        AllowsTransparency = transparent,
        Background = transparent ? Brushes.Transparent : Brushes.Black,
        Content = content
    };

    private static nint VerifyFixture(Window window, FrameworkElement content)
    {
        nint hwnd = new WindowInteropHelper(window).Handle;
        if (!IsOurs(hwnd) || !ReferenceEquals(HwndSource.FromHwnd(hwnd)?.RootVisual, window) ||
            !ReferenceEquals(window.Content, content) || !window.IsVisible ||
            !(window.Left + window.ActualWidth < SystemParameters.VirtualScreenLeft &&
              window.Top + window.ActualHeight < SystemParameters.VirtualScreenTop))
            throw new InvalidOperationException("Expected this test's own isolated offscreen window.");
        return hwnd;
    }

    private static bool IsOurs(nint hwnd) => hwnd != 0 &&
        GetWindowThreadProcessId(hwnd, out int pid) != 0 && pid == Environment.ProcessId;

    private static async Task RunFixtureAsync(bool native, bool delay)
    {
        // Use the real HWND hierarchy with a blank static child. No PlayerWindow,
        // decoder, video surface, media file or network client is created.
        using var host = new VideoHost();
        var layer = new DanmakuLayer();
        var owner = CreateWindow(host, false);
        var overlay = CreateWindow(layer, true);
        owner.SourceInitialized += (_, _) =>
            HwndSource.FromHwnd(new WindowInteropHelper(owner).Handle)?.AddHook(
                (nint hwnd, int msg, nint wp, nint lp, ref bool handled) => host.IdleBrush(msg, lp, ref handled));
        try
        {
            owner.Show();
            overlay.Owner = owner;
            overlay.Show();
            await Task.Delay(180);
            if (overlay.Owner != owner || !IsOurs(host.Handle))
                throw new InvalidOperationException("Missing synthetic child or overlay owner.");
            var parent = VerifyFixture(owner, host);
            VerifyFixture(overlay, layer);
            layer.CompositionWindow = native ? parent : 0;
            layer.ApplyOptions(new() { Size = 16, Duration = 4.8, Opacity = .92, Area = .85, MaxRows = Rows });
            layer.Sync(1, true);
            layer.SetComments(Enumerable.Range(0, Rows * 8).Select(i => new DanmakuComment(
                i / Rows * .70, i == 0 ? "Orbit sample 123" : $"轨道观测 {i:D3} 近地轨道",
                i == 0 ? 0xFF3737u : 0x11FFBBu)).ToArray());
            layer.Sync(1, false);
            for (int i = 1; native && !layer.Independent && i <= 100; i++)
            {
                await Task.Delay(20);
                layer.Sync(1 + i * .02, false);
            }
            if (native && !layer.Independent)
                throw new InvalidOperationException("Independent composition unavailable. No native measurement.");
            layer.Sync(1, true);
            await Task.Delay(300);

            // Verify the exact root again after the asynchronous warm-up. There
            // is no fallback to a different window or to a monitor.
            var target = native ? VerifyFixture(owner, host) : VerifyFixture(overlay, layer);
            double scale = VisualTreeHelper.GetDpi(layer).DpiScaleY;
            Console.WriteLine($"  {(native ? "DirectComposition" : "WPF")} · 1440 × 810 DIP · {scale:P0} · " +
                $"requested UI delay {(delay ? DelayMs : 0)} ms.");
            var result = await Task.Run(() => Observe(target, layer, scale, delay));
            if (layer.Independent != native || layer.DisplayedCount == 0)
                throw new InvalidOperationException("The renderer changed or the fixture became empty during sampling.");
            result.Report(layer.DisplayedCount);
        }
        finally
        {
            layer.ReadSnapshot = null;
            layer.Clear();
            overlay.Close();
            owner.Close();
        }
    }

    // Use an independent MTA frame pool. Polling on the dispatcher being measured
    // would lose samples precisely when its queue stalls.
    private static MotionSample Observe(nint target, DanmakuLayer layer, double scale, bool delay)
    {
        Check(RoInitialize(1)); // RO_INIT_MULTITHREADED
        try
        {
            using var source = new WindowFrames(target, scale);
            var sample = new MotionSample();
            var reports = Enumerable.Range(0, 4 * 24).Select(i => new PlaybackSnapshot
            {
                Loaded = true,
                Started = true,
                Speed = 1,
                Position = 1 + i / 24d
            }).ToArray();

            long start = Stopwatch.GetTimestamp(), lastPoll = start, playback = 0;
            Task<double>? delayTask = null;
            while (Stopwatch.GetElapsedTime(start).TotalSeconds < 2.45)
            {
                if (playback == 0 && Stopwatch.GetElapsedTime(start).TotalSeconds >= .4)
                {
                    playback = layer.Dispatcher.Invoke(() =>
                    {
                        long anchor = Stopwatch.GetTimestamp();
                        layer.ReadSnapshot = () => reports[Math.Clamp(
                            (int)(Stopwatch.GetElapsedTime(anchor).TotalSeconds * 24), 0, reports.Length - 1)];
                        layer.Sync(1, false);
                        return anchor;
                    });
                }
                double elapsed = playback == 0 ? 0 : Stopwatch.GetElapsedTime(playback).TotalSeconds;
                if (delay && elapsed >= .74 && delayTask == null)
                {
                    delayTask = layer.Dispatcher.InvokeAsync(() =>
                    {
                        long before = Stopwatch.GetTimestamp();
                        Thread.Sleep(DelayMs); // Intentional, in the opt-in test process only.
                        return Stopwatch.GetElapsedTime(before).TotalMilliseconds;
                    }).Task;
                }
                long now = Stopwatch.GetTimestamp();
                sample.Polls.Add(Stopwatch.GetElapsedTime(lastPoll, now).TotalMilliseconds);
                lastPoll = now;
                if (source.TryRead(out long stamp, out double x))
                {
                    sample.Delivered++;
                    if (elapsed is > SampleStart and < SampleEnd) sample.Observe(stamp, x);
                }
                source.WaitForPoll();
            }
            if (delay && delayTask is not { IsCompletedSuccessfully: true })
                throw new InvalidOperationException("The test delay failed to complete.");
            sample.Delay = delayTask?.Result ?? 0;
            return sample;
        }
        finally { RoUninitialize(); }
    }

    private sealed class MotionSample
    {
        internal readonly List<double> Polls = new(3000);
        internal int Delivered;
        internal double Delay;
        private readonly List<double> _frames = new(400), _movement = new(400), _steps = new(400);
        private long _last, _lastMove;
        private double _x;
        private int _repeated, _missing;

        internal void Observe(long stamp, double x)
        {
            if (!double.IsFinite(x))
            {
                _missing++;
                return;
            }
            if (_last != 0)
            {
                // SystemRelativeTime is in 100 ns units, independent of polling time.
                _frames.Add((stamp - _last) / (double)TimeSpan.TicksPerMillisecond);
                double step = _x - x;
                _steps.Add(step);
                if (Math.Abs(step) < .001) _repeated++;
                else
                {
                    _movement.Add((stamp - _lastMove) / (double)TimeSpan.TicksPerMillisecond);
                    _lastMove = stamp;
                }
            }
            else _lastMove = stamp;
            _x = x;
            _last = stamp;
        }

        private static string Range(List<double> values)
        {
            var ordered = values.Order().ToArray();
            return $"{ordered[(int)((ordered.Length - 1) * .95)]:F2}/{ordered[^1]:F2}";
        }

        internal void Report(int visible)
        {
            if (_movement.Count < 12 || _missing > 0)
                throw new InvalidOperationException($"Insufficient red marker coverage. Movements {_movement.Count}, missing {_missing}.");
            Console.WriteLine($"  {visible} visible · {Delivered} delivered · actual UI delay {Delay:F2} ms · " +
                $"poll p95/max {Range(Polls)} ms.");
            Console.WriteLine($"  {_frames.Count} intervals · {_repeated} repeated · window p95/max {Range(_frames)} ms · " +
                $"{_movement.Count} distinct movements p95/max {Range(_movement)} ms · " +
                $"step min/p95/max {_steps.Min():F2}/{Range(_steps)} px.");
        }
    }

    /// <summary>Owns the fixture's capture resources on the sampling thread.
    /// Only numeric marker coordinates and timestamps leave this object.</summary>
    private sealed class WindowFrames : IDisposable
    {
        private const int Bgra8 = 87;
        private readonly byte[] _pixels;
        private readonly Box _region;
        private readonly SizeI _size;
        private readonly int _stride, _rows;
        private nint _timer, _device, _context, _item, _pool, _session, _staging;

        internal WindowFrames(nint target, double scale)
        {
            nint factory = 0, statics = 0, dxgi = 0, winrt = 0;
            try
            {
                factory = GetFactory("Windows.Graphics.Capture.GraphicsCaptureItem", CaptureInterop);
                if (!IsOurs(target)) throw new InvalidOperationException("Synthetic window ownership changed.");
                // IGraphicsCaptureItemInterop::CreateForWindow, IGraphicsCaptureItem::get_Size.
                Check(Method<ForWindow>(factory, 3)(factory, target, in CaptureItem, out _item));
                Check(Method<GetSize>(_item, 7)(_item, out _size));
                if (_size.Width is < 256 or > 16384 || _size.Height < 100)
                    throw new InvalidOperationException("Unexpected synthetic window dimensions.");

                // The first lane is within the top 90 physical rows on the test
                // system. Inset all non-client edges to exclude accent borders,
                // and retain only an interior strip that contains the red text.
                int edge = Math.Max(10, _size.Width / 16);
                _region = new(edge, Math.Min(60, (int)Math.Ceiling(7 * scale)), 0, _size.Width - edge, 90, 1);
                _stride = (_region.Right - _region.Left) * 4;
                _rows = _region.Bottom - _region.Top;
                _pixels = new byte[_stride * _rows];

                // D3D_DRIVER_TYPE_HARDWARE, D3D11_CREATE_DEVICE_BGRA_SUPPORT.
                Check(D3D11CreateDevice(0, 1, 0, 0x20, 0, 0, 7, out _device, out _, out _context));
                Check(Marshal.QueryInterface(_device, in DxgiDevice, out dxgi));
                Check(CreateDirect3D11DeviceFromDXGIDevice(dxgi, out winrt));
                statics = GetFactory("Windows.Graphics.Capture.Direct3D11CaptureFramePool", FreeThreadedPool);
                // IDirect3D11CaptureFramePoolStatics2::CreateFreeThreaded and
                // IDirect3D11CaptureFramePool::CreateCaptureSession.
                Check(Method<NewPool>(statics, 6)(statics, winrt, Bgra8, 3, _size, out _pool));
                Check(Method<NewSession>(_pool, 10)(_pool, _item, out _session));
                bool unrestricted = false;
                if (Marshal.QueryInterface(_session, in CaptureSession5, out var fast) >= 0)
                {
                    // IGraphicsCaptureSession5::put_MinUpdateInterval affects
                    // only this capture session. Do not change display settings.
                    try { unrestricted = Method<SetTime>(fast, 7)(fast, 0) >= 0; }
                    finally { Release(fast); }
                }
                Console.WriteLine($"  Fixture {_size.Width} × {_size.Height} px · " +
                    $"minimum capture interval {(unrestricted ? "0" : "system default")}.");
                Check(Method<Operation>(_session, 6)(_session)); // IGraphicsCaptureSession::StartCapture
                _timer = CreateWaitableTimerExW(0, 0, 2, 0x100002); // Private high-resolution waitable timer.
            }
            catch { Dispose(); throw; }
            finally
            {
                Release(statics);
                Release(winrt);
                Release(dxgi);
                Release(factory);
            }
        }

        internal void WaitForPoll()
        {
            long relative = -5000; // 0.5 ms, no process or system timer-resolution changes.
            if (_timer != 0 && SetWaitableTimer(_timer, in relative, 0, 0, 0, false))
                WaitForSingleObject(_timer, 3);
            else Thread.Sleep(1);
        }

        internal bool TryRead(out long stamp, out double x)
        {
            stamp = 0;
            x = double.NaN;
            Check(Method<GetObject>(_pool, 7)(_pool, out var frame)); // TryGetNextFrame
            if (frame == 0) return false;
            nint surface = 0, access = 0, texture = 0;
            try
            {
                // IDirect3D11CaptureFrame::get_SystemRelativeTime and get_Surface.
                Check(Method<GetTime>(frame, 7)(frame, out stamp));
                Check(Method<GetObject>(frame, 6)(frame, out surface));
                Check(Marshal.QueryInterface(surface, in DxgiAccess, out access));
                Check(Method<GetInterface>(access, 3)(access, in Texture2D, out texture));
                ReadStrip(texture);
                x = RedCenter();
                return true;
            }
            finally
            {
                Release(texture);
                Release(access);
                Release(surface);
                Close(frame);
            }
        }

        private void ReadStrip(nint texture)
        {
            Method<Describe>(texture, 10)(texture, out var desc); // ID3D11Texture2D::GetDesc
            if (desc.Width != _size.Width || desc.Height != _size.Height || desc.Format != Bgra8)
                throw new InvalidOperationException("The test surface changed size or format.");
            if (_staging == 0)
            {
                desc.Width = _stride / 4;
                desc.Height = _rows;
                desc.Usage = 3; // D3D11_USAGE_STAGING
                desc.BindFlags = desc.MiscFlags = 0;
                desc.CpuAccess = 0x20000; // D3D11_CPU_ACCESS_READ
                Check(Method<CreateTexture>(_device, 5)(_device, in desc, 0, out _staging)); // CreateTexture2D
            }
            // ID3D11DeviceContext::CopySubresourceRegion, Map(READ) and Unmap.
            Method<CopyRegion>(_context, 46)(_context, _staging, 0, 0, 0, 0, texture, 0, in _region);
            Check(Method<Map>(_context, 14)(_context, _staging, 0, 1, 0, out var mapped));
            try
            {
                for (int row = 0; row < _rows; row++)
                    Marshal.Copy(mapped.Data + row * mapped.RowPitch, _pixels, row * _stride, _stride);
            }
            finally { Method<Unmap>(_context, 15)(_context, _staging, 0); }
        }

        private double RedCenter()
        {
            int count = 0;
            double weighted = 0, total = 0;
            for (int i = 0; i < _pixels.Length; i += 4)
            {
                // BGRA. Neutral highlights, white, cyan and semi-transparent
                // frame shadows must not bias the saturated red marker.
                int red = _pixels[i + 2];
                int excess = red - Math.Max(_pixels[i], _pixels[i + 1]);
                if (red < 120 || excess < 85 || _pixels[i + 3] < 96) continue;
                weighted += excess * (i % _stride / 4);
                total += excess;
                count++;
            }
            return count >= 40 ? _region.Left + weighted / total : double.NaN;
        }

        public void Dispose()
        {
            if (_timer != 0) CloseHandle(_timer);
            Close(_session);
            Close(_pool);
            Release(_item);
            Release(_staging);
            Release(_context);
            Release(_device);
            _timer = _session = _pool = _item = _staging = _context = _device = 0;
        }
    }

    #region Windows SDK COM and WinRT interop (x64, test project only)

    private static readonly Guid CaptureInterop = new("3628e81b-3cac-4c60-b7f4-23ce0e0c3356");
    private static readonly Guid CaptureItem = new("79c3f95b-31f7-4ec2-a464-632ef5d30760");
    private static readonly Guid FreeThreadedPool = new("589b103f-6bbc-5df5-a991-02e28b3b66d5");
    private static readonly Guid CaptureSession5 = new("67c0ea62-1f85-5061-925a-239be0ac09cb");
    private static readonly Guid Closable = new("30d5a829-7fa4-4026-83bb-d75bae4ea99e");
    private static readonly Guid DxgiDevice = new("54ec77fa-1377-44e6-8c32-88fd5f44c84c");
    private static readonly Guid DxgiAccess = new("a9b3d012-3df2-4ee3-b8d1-8695f457d3c1");
    private static readonly Guid Texture2D = new("6f15aaf2-d208-4e89-9ab4-489535d34f9c");

    private static void Check(int hr) => Marshal.ThrowExceptionForHR(hr);
    private static void Release(nint instance) { if (instance != 0) Marshal.Release(instance); }

    // Slots include the three IUnknown methods, plus three more for IInspectable
    // on the Windows Runtime interfaces. Calls stay on the sampling thread.
    private static T Method<T>(nint instance, int slot) where T : Delegate =>
        Marshal.GetDelegateForFunctionPointer<T>(Marshal.ReadIntPtr(Marshal.ReadIntPtr(instance), slot * nint.Size));

    private static nint GetFactory(string name, Guid iid)
    {
        Check(WindowsCreateString(name, name.Length, out var text));
        try
        {
            Check(RoGetActivationFactory(text, in iid, out var factory));
            return factory;
        }
        finally { WindowsDeleteString(text); }
    }

    private static void Close(nint instance)
    {
        if (instance == 0) return;
        if (Marshal.QueryInterface(instance, in Closable, out var handle) >= 0)
        {
            try { _ = Method<Operation>(handle, 6)(handle); } // IClosable::Close
            finally { Release(handle); }
        }
        Release(instance);
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct SizeI(int Width, int Height);
    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct Box(int Left, int Top, int Front, int Right, int Bottom, int Back);
    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct Mapped(nint Data, int RowPitch, int DepthPitch);
    [StructLayout(LayoutKind.Sequential)]
    private struct Description
    {
        public int Width, Height, MipLevels, ArraySize, Format, SampleCount, SampleQuality;
        public int Usage, BindFlags, CpuAccess, MiscFlags;
    }

    private delegate int ForWindow(nint self, nint hwnd, in Guid iid, out nint item);
    private delegate int GetSize(nint self, out SizeI size);
    private delegate int NewPool(nint self, nint device, int format, int frames, SizeI size, out nint pool);
    private delegate int NewSession(nint self, nint item, out nint session);
    private delegate int Operation(nint self);
    private delegate int GetObject(nint self, out nint value);
    private delegate int SetTime(nint self, long interval);
    private delegate int GetTime(nint self, out long time);
    private delegate int GetInterface(nint self, in Guid id, out nint instance);
    private delegate void Describe(nint self, out Description desc);
    private delegate int CreateTexture(nint self, in Description desc, nint initialData, out nint destination);
    private delegate void CopyRegion(nint self, nint destination, int destSubresource, int x, int y, int z,
        nint source, int sourceSubresource, in Box region);
    private delegate int Map(nint self, nint resource, int index, int type, int flags, out Mapped mapped);
    private delegate void Unmap(nint self, nint resource, int index);

    [DllImport("combase.dll", ExactSpelling = true)]
    private static extern int WindowsCreateString([MarshalAs(UnmanagedType.LPWStr)] string source, int count, out nint text);
    [DllImport("combase.dll")] private static extern int WindowsDeleteString(nint text);
    [DllImport("combase.dll")] private static extern int RoGetActivationFactory(nint text, in Guid iid, out nint factory);
    [DllImport("combase.dll")] private static extern int RoInitialize(int type);
    [DllImport("combase.dll")] private static extern void RoUninitialize();
    [DllImport("user32.dll")] private static extern int GetWindowThreadProcessId(nint hwnd, out int pid);
    [DllImport("d3d11.dll")]
    private static extern int D3D11CreateDevice(nint adapter, int type, nint software, int flags,
        nint levels, int count, int sdk, out nint device, out int feature, out nint context);
    [DllImport("d3d11.dll")] private static extern int CreateDirect3D11DeviceFromDXGIDevice(nint device, out nint winrt);
    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern nint CreateWaitableTimerExW(nint security, nint name, int flags, int access);
    [DllImport("kernel32.dll")]
    private static extern bool SetWaitableTimer(nint handle, in long due, int period, nint callback, nint arg, bool resume);
    [DllImport("kernel32.dll")] private static extern uint WaitForSingleObject(nint handle, int milliseconds);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(nint handle);

    #endregion
}
