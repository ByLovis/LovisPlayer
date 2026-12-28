using System.Runtime.InteropServices;

namespace LovisPlayer.Playback;

/// <summary>Windows process loopback for live streams. Never open a microphone or a desktop mix.</summary>
public static class CaptionLoopback
{
    // The callback runs on a single capture worker and must enqueue without waiting for recognition.
    public static Task CaptureAsync(Action<float[]> samples, CancellationToken ct) =>
        Task.Factory.StartNew(() => Capture(samples, ct), ct, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    private static void Capture(Action<float[]> samples, CancellationToken ct)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
            throw new NotSupportedException("直播实时字幕需要 Windows 11 或更高版本。");

        using var ready = new AutoResetEvent(false);
        try
        {
            var client = Activate(ct);
            try
            {
                const uint loopback = 0x20000, eventCallback = 0x40000, autoConvertPcm = 0x80000000;
                var format = new WaveFormat
                {
                    FormatTag = 3,
                    Channels = 1,
                    Rate = 16000,
                    BytesPerSecond = 64000,
                    BlockAlign = 4,
                    Bits = 32
                };
                client.Initialize(0, loopback | eventCallback | autoConvertPcm, 0, 0, in format, 0);
                client.SetEventHandle(ready.SafeWaitHandle.DangerousGetHandle());
                client.GetService(typeof(IAudioCaptureClient).GUID, out var capture);
                try
                {
                    ct.ThrowIfCancellationRequested();
                    client.Start();
                    try { ReadPackets(capture, ready, samples, ct); }
                    finally { client.Stop(); }
                }
                finally { Marshal.ReleaseComObject(capture); }
            }
            finally { Marshal.ReleaseComObject(client); }
        }
        catch (COMException e)
        {
            throw new InvalidDataException($"无法接收播放器的声音，请检查音频输出设备。（0x{e.HResult:X8}）", e);
        }
    }

    private static void ReadPackets(IAudioCaptureClient capture, WaitHandle ready, Action<float[]> samples, CancellationToken ct)
    {
        WaitHandle[] handles = [ct.WaitHandle, ready];
        while (true)
        {
            int signal = WaitHandle.WaitAny(handles, 10000);
            ct.ThrowIfCancellationRequested();
            if (signal == WaitHandle.WaitTimeout) throw new TimeoutException("等待播放器的音频数据超时。");
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                capture.GetNextPacketSize(out uint count);
                if (count == 0) break;
                capture.GetBuffer(out nint data, out int frames, out uint flags, 0, 0);
                if (frames == 0) break;
                float[] block;
                try
                {
                    block = new float[frames];
                    const uint silent = 2;
                    if ((flags & silent) == 0) Marshal.Copy(data, block, 0, frames);
                }
                finally { capture.ReleaseBuffer(frames); }
                samples(block);
            }
        }
    }

    private static IAudioClient Activate(CancellationToken ct)
    {
        // AUDIOCLIENT_ACTIVATION_PARAMS, always INCLUDE_TARGET_PROCESS_TREE for this player.
        // The virtual endpoint is independent of the system default playback device.
        const int processLoopback = 1, includeTree = 0;
        int[] values = [processLoopback, Environment.ProcessId, includeTree];
        var blob = new ActivationBlob { Variant = 65 /* VT_BLOB */, Size = values.Length * sizeof(int) };
        blob.Data = Marshal.AllocCoTaskMem(blob.Size);
        try
        {
            Marshal.Copy(values, 0, blob.Data, values.Length);
            var handler = new Completion();
            ActivateAudioInterfaceAsync(@"VAD\Process_Loopback", typeof(IAudioClient).GUID, in blob, handler, out var operation);
            try
            {
                handler.Ready.Task.WaitAsync(TimeSpan.FromSeconds(10), ct).GetAwaiter().GetResult();
                operation.GetActivateResult(out int result, out object activated);
                Marshal.ThrowExceptionForHR(result);
                return (IAudioClient)activated;
            }
            finally { Marshal.ReleaseComObject(operation); }
        }
        finally { Marshal.FreeCoTaskMem(blob.Data); }
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct ActivationBlob
    {
        [FieldOffset(0)] public ushort Variant;
        [FieldOffset(8)] public int Size;
        [FieldOffset(16)] public nint Data;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 2)]
    private struct WaveFormat
    {
        public ushort FormatTag, Channels;
        public int Rate, BytesPerSecond;
        public ushort BlockAlign, Bits, Extra;
    }

    [DllImport("Mmdevapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true, PreserveSig = false)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern void ActivateAudioInterfaceAsync(string path, in Guid iid, in ActivationBlob blob,
        ICompletion callback, out IActivation operation);

    [ComImport, Guid("72A22D78-CDE4-431D-B8CC-843A71199B6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IActivation
    {
        void GetActivateResult(out int result, [MarshalAs(UnmanagedType.IUnknown)] out object activated);
    }

    [ComVisible(true), Guid("41D949AB-9862-444A-80F6-C261334DA5EB"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ICompletion
    {
        void ActivateCompleted(nint operation);
    }

    [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
    private sealed class Completion : ICompletion
    {
        public TaskCompletionSource Ready { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void ActivateCompleted(nint operation) => Ready.TrySetResult();
    }

    // Unused entries retain the native COM vtable order from audioclient.h.
    [ComImport, Guid("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioClient
    {
        void Initialize(int mode, uint flags, long bufferDuration, long periodicity, in WaveFormat format, nint session);
        void GetBufferSize();
        void GetStreamLatency();
        void GetCurrentPadding();
        void IsFormatSupported();
        void GetMixFormat();
        void GetDevicePeriod();
        void Start();
        void Stop();
        void Reset();
        void SetEventHandle(nint handle);
        void GetService(in Guid iid, out IAudioCaptureClient capture);
    }

    [ComImport, Guid("C8ADBD64-E71E-48A0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioCaptureClient
    {
        void GetBuffer(out nint data, out int frames, out uint flags, nint position, nint qpc);
        void ReleaseBuffer(int frames);
        void GetNextPacketSize(out uint frames);
    }
}
