using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using LovisPlayer.Desktop;
using LovisPlayer.Playback;
using Microsoft.Win32.SafeHandles;

namespace LovisPlayer.UiTests;

// Opt-in, dispatcher-side measurements. The job has no limits and contains
// only the test process and its workers, never an existing desktop player.
internal sealed class BufferPerformanceProbe : IDisposable
{
    private const double MiB = 1024 * 1024;
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private static readonly FieldInfo Engine = typeof(PlayerWindow).GetField("_mpv", Private)!;
    private static readonly FieldInfo VideoDrops = typeof(MpvPlayer).GetField("_voDrops", Private)!;
    private static readonly FieldInfo DecoderDrops = typeof(MpvPlayer).GetField("_decoderDrops", Private)!;
    private readonly PlayerWindow _player;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly Process _self = Process.GetCurrentProcess();
    private readonly SafeFileHandle _job = CreateJobObjectW(0, 0);
    private readonly bool _isolated;
    private PlaybackSnapshot _prior;
    private string _name = "start";
    private double _start, _last, _lastMemory, _maxGap, _active, _advanced, _buffering, _stationary, _maxStationary;
    private int _buffers, _stalls;
    private long _video, _decoder, _initialCpu;
    private double _peakMain, _peakWorker, _peakBoth, _peakWorkingSet, _peakManaged, _peakCache;
    private double _minPhysical, _minCommit;

    internal BufferPerformanceProbe(PlayerWindow player)
    {
        _player = player;
        _isolated = !_job.IsInvalid && AssignProcessToJobObject(_job, _self.SafeHandle);
        if (!_isolated) Console.WriteLine("  Job unavailable. CPU and memory cover the test process only.");
        _prior = player.State;
        Reset();
    }

    internal void Phase(string name)
    {
        Sample();
        if (_last - _start > .1) Report();
        _name = name;
        Reset();
    }

    private (long Video, long Decoder) Drops() => Engine.GetValue(_player) is MpvPlayer mpv
        ? ((long)VideoDrops.GetValue(mpv)!, (long)DecoderDrops.GetValue(mpv)!) : (0, 0);

    private void Reset()
    {
        _lastMemory = _last = _start = _clock.Elapsed.TotalSeconds;
        _maxGap = _active = _advanced = _buffering = _stationary = _maxStationary = 0;
        _buffers = _stalls = 0;
        _peakMain = _peakWorker = _peakBoth = _peakWorkingSet = _peakManaged = _peakCache = 0;
        _minPhysical = _minCommit = double.MaxValue;
        _initialCpu = CpuTicks();
        (_video, _decoder) = Drops();
        Memory();
    }

    internal void Sample()
    {
        double now = _clock.Elapsed.TotalSeconds;
        var state = _player.State;
        double interval = now - _last;
        _maxGap = Math.Max(_maxGap, interval);
        _peakCache = Math.Max(_peakCache, state.Cache.Bytes / MiB);
        // Count only uninterrupted play intervals. Stalls are observed gaps
        // in time-pos, not proof that a particular frame missed vsync.
        if (_prior.Started && state.Started && !_prior.Paused && !state.Paused &&
            !_prior.Seeking && !state.Seeking && state.LoadId == _prior.LoadId &&
            state.RestartCount == _prior.RestartCount)
        {
            _active += interval;
            _advanced += state.Position - _prior.Position;
            if (state.Buffering)
            {
                _buffering += interval;
                if (!_prior.Buffering) _buffers++;
            }
            if (state.Position <= _prior.Position + .001)
            {
                _stationary += interval;
                if (_stationary >= .75 && _stationary - interval < .75) _stalls++;
                _maxStationary = Math.Max(_maxStationary, _stationary);
            }
            else _stationary = 0;
        }
        else _stationary = 0;
        _prior = state;
        _last = now;
        if (now - _lastMemory < .75) return;
        _lastMemory = now;
        Memory();
    }

    private long CpuTicks()
    {
        if (_isolated && QueryInformationJobObject(_job, 1, out Accounting totals, Marshal.SizeOf<Accounting>(), 0))
            return totals.User + totals.Kernel;
        return _self.TotalProcessorTime.Ticks;
    }

    private void Memory()
    {
        var status = new MemoryStatus { Size = (uint)Marshal.SizeOf<MemoryStatus>() };
        if (!GlobalMemoryStatusEx(ref status)) throw new InvalidOperationException("System memory counters unavailable.");
        _minPhysical = Math.Min(_minPhysical, status.FreePhysical / MiB);
        _minCommit = Math.Min(_minCommit, status.FreeCommit / MiB);
        if (_minPhysical < 1536 || _minCommit < 2048)
            throw new InvalidOperationException($"Stopped for low memory: physical {_minPhysical:F0}, commit {_minCommit:F0} MiB available.");
        int size = Marshal.SizeOf<Counters>();
        if (!GetProcessMemoryInfo(_self.SafeHandle, out var main, size))
            throw new InvalidOperationException("Player memory counters unavailable.");
        double worker = 0, working = main.WorkingSet / MiB;
        if (_isolated && QueryInformationJobObject(_job, 3, out ProcessIds ids, Marshal.SizeOf<ProcessIds>(), 0))
        {
            foreach (long pid in ids.Values.Take(ids.Returned))
            {
                if (pid == Environment.ProcessId) continue;
                using var process = OpenProcess(0x1000, false, (int)pid);
                if (process.IsInvalid || !IsProcessInJob(process, _job, out bool ours) || !ours ||
                    !GetProcessMemoryInfo(process, out var child, size)) continue;
                worker += child.Private / MiB;
                working += child.WorkingSet / MiB;
            }
        }
        _peakMain = Math.Max(_peakMain, main.Private / MiB);
        _peakWorker = Math.Max(_peakWorker, worker);
        _peakBoth = Math.Max(_peakBoth, main.Private / MiB + worker);
        _peakWorkingSet = Math.Max(_peakWorkingSet, working);
        _peakManaged = Math.Max(_peakManaged, GC.GetTotalMemory(false) / MiB);
    }

    private void Report()
    {
        double elapsed = Math.Max(.001, _last - _start);
        double cpu = (CpuTicks() - _initialCpu) / (double)TimeSpan.TicksPerSecond / elapsed / Environment.ProcessorCount * 100;
        var drops = Drops();
        var diag = _prior.Diagnostics;
        Console.WriteLine(FormattableString.Invariant(
            $"  PERF {_name} elapsed={elapsed:F2}s, media={_advanced:F2}/{_active:F2}s rate={(_active > 0 ? _advanced / _active : 0):F4}x, CPU={cpu:F2}% of {Environment.ProcessorCount} CPUs, drops VO={Math.Max(0, drops.Video - _video)} decoder={Math.Max(0, drops.Decoder - _decoder)}, rebuffer={_buffers}/{_buffering:F2}s, stalls>=750ms={_stalls}, max flat={_maxStationary:F2}s, max sample gap={_maxGap * 1000:F0}ms, {diag.Renderer} {diag.Decoder} {diag.Resolution} {diag.Fps:F2}fps."));
        Console.WriteLine(FormattableString.Invariant(
            $"  MEMORY {_name} MiB sampled peaks: video={_peakCache:F2}, private main={_peakMain:F2} worker={_peakWorker:F2} simultaneous={_peakBoth:F2}, working set sum={_peakWorkingSet:F2}, managed main={_peakManaged:F2}, min system available physical={_minPhysical:F0} commit={_minCommit:F0}."));
    }

    public void Dispose()
    {
        try { if (_last - _start > .1) Report(); }
        finally { _job.Dispose(); _self.Dispose(); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Accounting
    {
        public long User, Kernel, UserPeriod, KernelPeriod;
        public uint Faults, Count, Active, Terminated;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessIds
    {
        public int Assigned, Returned;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 8)] public long[] Values;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatus
    {
        public uint Size, Load;
        public ulong TotalPhysical, FreePhysical, TotalCommit, FreeCommit, TotalVirtual, FreeVirtual, Extended;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Counters
    {
        public uint Size, Faults;
        public ulong PeakWorkingSet, WorkingSet, PeakPaged, Paged, PeakNonPaged, NonPaged, Pagefile, PeakPagefile, Private;
    }

    [DllImport("kernel32.dll")] private static extern SafeFileHandle CreateJobObjectW(nint security, nint name);
    [DllImport("kernel32.dll")] private static extern bool AssignProcessToJobObject(SafeFileHandle job, SafeProcessHandle process);
    [DllImport("kernel32.dll")] private static extern bool IsProcessInJob(SafeProcessHandle process, SafeFileHandle job, out bool active);
    [DllImport("kernel32.dll")] private static extern bool QueryInformationJobObject(SafeFileHandle job, int kind, out Accounting info, int size, nint written);
    [DllImport("kernel32.dll")] private static extern bool QueryInformationJobObject(SafeFileHandle job, int kind, out ProcessIds info, int size, nint written);
    [DllImport("kernel32.dll")] private static extern SafeProcessHandle OpenProcess(int access, bool inherit, int id);
    [DllImport("kernel32.dll")] private static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);
    [DllImport("psapi.dll")] private static extern bool GetProcessMemoryInfo(SafeProcessHandle process, out Counters counters, int size);
}
