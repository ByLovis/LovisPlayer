using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.InteropServices;
using LovisPlayer.Core;
using Native = LovisPlayer.Playback.MpvNative;

namespace LovisPlayer.Playback;

/// <summary>File-local ffmpeg indices. External tracks arrive separately after the file opens.</summary>
public readonly record struct InitialTracks(int? AudioIndex, int? SubtitleIndex, bool? SubtitlesVisible,
    bool ExternalAudio = false, bool ExternalSubtitle = false);

/// <summary>
/// Owns one libmpv client. The native handle and each returned event belong to one worker.
/// Never synchronously wait for this player from the thread owning the video HWND.
/// </summary>
public sealed partial class MpvPlayer : IAsyncDisposable
{
    private readonly nint _hwnd;
    private readonly string? _shaderCache;
    private readonly object _gate = new();
    private readonly ConcurrentQueue<WorkItem> _work = new();
    private readonly Dictionary<ulong, TaskCompletionSource> _commands = [];
    private readonly Task _worker;
    private volatile bool _closing;
    private Exception? _failure;
    private nint _wakeHandle;
    private nint _handle;
    private PlaybackProfile _profile;
    private DisplayInfo _display = new();
    private Dictionary<string, string> _applied = [];
    private ulong _nextCommand;
    private long _nextLoad;
    private long _startedEntry;
    private LoadRequest? _current;

    public MpvPlayer(nint hwnd, PlaybackOptions options, string? shaderCacheDirectory = null)
    {
        _hwnd = hwnd;
        _shaderCache = shaderCacheDirectory;
        _profile = new(options, _hwnd == 0);
        _worker = Task.Factory.StartNew(Run, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    /// <summary>Reads the most recent immutable snapshot without a native call.</summary>
    public PlaybackSnapshot Snapshot => Volatile.Read(ref _published);

    /// <summary>Raised on the event thread. Dispatch asynchronously to the UI.</summary>
    public event Action<PlaybackSnapshot>? Changed;

    /// <summary>Raised for natural end or playback error, never for explicit stop, replacement or failed load.</summary>
    public event Action<PlaybackEnd>? Ended;

    /// <summary>Completes on FILE_LOADED. Replacing or stopping an in-flight load cancels that task.</summary>
    public Task LoadAsync(string path, double startSeconds = 0, CancellationToken cancellationToken = default) =>
        LoadAsync(path, startSeconds, null, cancellationToken);

    public async Task LoadAsync(string path, double startSeconds, InitialTracks? tracks, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var request = new LoadRequest(path, startSeconds, cancellationToken, tracks);
        using var registration = cancellationToken.Register(() => Enqueue(new WorkItem(
            () =>
            {
                if (_current == request && !request.Ready.Task.IsCompleted) StopCurrent();
            }, _ => { })));
        await Invoke(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            StopCurrent();
            _current = request;
            _state = BlankState(++_nextLoad);
            Publish(true);
            _ = ResolveAsync(request);
        }).ConfigureAwait(false);
        await request.Ready.Task.ConfigureAwait(false);
    }

    public Task StopAsync() => Invoke(StopCurrent);

    /// <summary>Select a disc title or container edition without leaking the selection into subsequent files.</summary>
    public Task SelectEditionAsync(int id) => Invoke(() =>
    {
        var selected = _state.Editions.FirstOrDefault(edition => edition.Id == id);
        if (!_state.Loaded || _current?.Input is not { } input || selected == null)
            throw new MpvException(-10, "此标题不可用，请刷新后重试。");
        if (selected.Selected) return Task.CompletedTask;

        // Reload with a file-local edition. Setting the global property would change future loads
        // and restart the file in place, losing the distinction between a stop and a title change.
        long entry = Native.Load(_handle, input.Path, $"edition={id}");
        CancelCommands();
        _current = new LoadRequest(_current.Path, 0, CancellationToken.None)
        {
            Input = input,
            Entry = entry
        };
        _state = BlankState(_state.LoadId);
        Publish(true);
        return _current.Ready.Task;
    }).Unwrap();

    internal Task<PreviewFrame> CaptureWindowAsync() => Invoke(() => Native.Capture(_handle, window: true));

    public Task CommandAsync(params string[] args)
    {
        if (args.Length == 0) throw new ArgumentException("播放命令不能为空。", nameof(args));
        var copy = (string[])args.Clone();
        return Invoke(() =>
        {
            ulong id = ++_nextCommand;
            var reply = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Native.Send(_handle, id, copy);
            _commands.Add(id, reply);
            return reply.Task;
        }).Unwrap();
    }

    public Task<string?> GetAsync(string property) => Invoke(() =>
    {
        if (string.IsNullOrWhiteSpace(property) || property.Contains('\0')) throw new MpvException(-4);
        return Native.Get(_handle, property);
    });

    public Task SetAsync(string property, string value) => Invoke(() =>
    {
        if (string.IsNullOrWhiteSpace(property) || property.Contains('\0') || value == null || value.Contains('\0'))
            throw new MpvException(-4);
        Native.Check(Native.Set(_handle, property, value));
        if (_applied.ContainsKey(property)) _applied[property] = value;
    });

    /// <summary>Apply one renderer setting on the mpv worker. Unlike media commands,
    /// a change to this player-wide list must survive an episode replacement.</summary>
    public Task SetShaderEnabledAsync(string file, bool enabled) =>
        Invoke(() => Native.SetShaderEnabled(_handle, file, enabled));

    public Task ApplyOptionsAsync(PlaybackOptions options)
    {
        var profile = new PlaybackProfile(options, _hwnd == 0);
        return Invoke(() => Apply(profile, _display));
    }

    public Task RefreshDisplayAsync() => Invoke(() =>
    {
        if (_hwnd == 0) return;
        var display = DisplayInfo.ForWindow(_hwnd);
        if (display != _display) Apply(_profile, display, displayOnly: true);
    });

    /// <summary>Call before destroying the host HWND. Repeated calls wait for the same teardown.</summary>
    public ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            if (!_closing)
            {
                _closing = true;
                if (_wakeHandle != 0) Native.Wakeup(_wakeHandle);
            }
        }
        return new(_worker);
    }

    private sealed record WorkItem(Action Run, Action<Exception> Reject);

    private Task Invoke(Action action) => Invoke(() => { action(); return true; });

    private Task<T> Invoke<T>(Func<T> action)
    {
        var result = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        Enqueue(new(() => result.TrySetResult(action()), error =>
        {
            if (error is OperationCanceledException canceled) result.TrySetCanceled(canceled.CancellationToken);
            else result.TrySetException(error);
        }));
        return result.Task;
    }

    private void Enqueue(WorkItem request)
    {
        lock (_gate)
        {
            if (_closing)
            {
                request.Reject(_failure ?? new ObjectDisposedException(nameof(MpvPlayer)));
                return;
            }
            _work.Enqueue(request);
            if (_wakeHandle != 0) Native.Wakeup(_wakeHandle);
        }
    }

    private void Run()
    {
        Exception? failure = null;
        try
        {
            if (_closing) return;
            Initialize();
            lock (_gate) _wakeHandle = _handle;
            while (!_closing)
            {
                for (int i = 0; !_closing && i < 64 && _work.TryDequeue(out var work); i++)
                {
                    try { work.Run(); }
                    catch (Exception ex) { work.Reject(ex); }
                }
                if (_closing) break;

                // Native wakeups and events share the same wait. Idle players do not poll.
                long due = _outputRefreshAt;
                if (_current is { DvdEndCheckAt: > 0 } dvd && (due == 0 || dvd.DvdEndCheckAt < due))
                    due = dvd.DvdEndCheckAt;
                double wait = due == 0 ? -1 : Math.Max(0, due - Environment.TickCount64) / 1000d;
                var e = Native.Wait(_handle, _work.IsEmpty ? wait : 0);
                for (int i = 0; !_closing && e.Id != Native.EventId.None; i++)
                {
                    Handle(e);
                    if (i >= 63) break;
                    e = Native.Wait(_handle, 0);
                }
                if (!_closing) FlushState();
            }
        }
        catch (Exception ex)
        {
            failure = ex switch
            {
                DllNotFoundException or BadImageFormatException or EntryPointNotFoundException =>
                    new MpvException(-3, "无法加载播放内核，请检查与程序同目录的 x64 版 libmpv-2.dll。"),
                MpvException known => known,
                _ => new MpvException(-20, $"播放引擎运行失败（{ex.GetType().Name}）。")
            };
        }
        finally
        {
            lock (_gate)
            {
                _failure = failure;
                _closing = true;
                _wakeHandle = 0;
            }
            var terminal = failure ?? new ObjectDisposedException(nameof(MpvPlayer));
            while (_work.TryDequeue(out var work)) work.Reject(terminal);
            foreach (var reply in _commands.Values) reply.TrySetException(terminal);
            _commands.Clear();
            if (_current != null)
            {
                if (failure == null) _current.Ready.TrySetCanceled();
                else if (!_current.Ready.TrySetException(failure) && _state.Loaded)
                    Notify(Ended, new(_state.LoadId, failure.Message));
                _current = null;
            }
            if (_handle != 0)
            {
                Native.Destroy(_handle);
                _handle = 0;
            }
        }
    }

    private void Initialize()
    {
        if (Native.ApiVersion() >> 16 != 2)
            throw new MpvException(-18, "请使用随程序提供的 libmpv 2.x 播放内核。");

        _handle = Native.Create();
        if (_handle == 0) throw new MpvException(-3, "播放内核初始化失败。");

        _display = _hwnd == 0 ? new() : DisplayInfo.ForWindow(_hwnd);
        _applied = _profile.Settings(_display);
        foreach (var (name, value) in PlaybackProfile.Startup(_hwnd).Concat(_applied))
        {
            int result = Native.Option(_handle, name, value);
            if (result < 0) throw new MpvException(result, $"播放内核拒绝设置 {name}，请检查版本。");
        }
        // libmpv with config disabled may have no writable default cache.
        // Keep compiled D3D shaders with this profile, outside the install tree.
        // A locked or read-only profile must not prevent video initialization.
        if (_hwnd != 0 && !string.IsNullOrWhiteSpace(_shaderCache))
            try
            {
                var cache = Directory.CreateDirectory(_shaderCache);
                Native.Option(_handle, "gpu-shader-cache-dir", cache.FullName);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { }
        Native.Check(Native.Initialize(_handle));
        Subscribe();
        _version = Native.Get(_handle, "mpv-version") ?? "";
        _state = BlankState(0);
        Publish(true);
    }

    private void Apply(PlaybackProfile profile, DisplayInfo display, bool displayOnly = false)
    {
        foreach (var (name, value) in profile.Settings(display))
        {
            // Moving to another monitor must not reset runtime changes to volume, speed or subtitles.
            if (displayOnly && !name.StartsWith("target-", StringComparison.Ordinal)) continue;
            if (value == _applied.GetValueOrDefault(name)) continue;
            Native.Check(Native.Set(_handle, name, value));
            _applied[name] = value;
            // gpu-next may finish rebuilding the swap chain several frames after the option reply.
            if (_state.Loaded && name.StartsWith("target-", StringComparison.Ordinal))
                _outputRefreshAt = Environment.TickCount64 + 350;
        }
        _profile = profile;
        _display = display;
        _diagnosticsDirty = true;
        FlushState();
    }

    private sealed class LoadRequest(string path, double start, CancellationToken token, InitialTracks? tracks = null)
    {
        public string Path { get; } = path;
        public InitialTracks? Tracks { get; } = tracks;
        public string Options { get; } = FileOptions(start, tracks);
        public CancellationToken Token { get; } = token;
        public TaskCompletionSource Ready { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public long Entry { get; set; }
        public PlaybackInput? Input { get; set; }
        public SubtitlePair? Translation { get; set; }
        public bool DvdEof { get; set; }
        public long DvdEndCheckAt { get; set; }

        private static string FileOptions(double start, InitialTracks? tracks)
        {
            var options = new List<string>();
            if (double.IsFinite(start) && start > 0)
                options.Add("start=" + start.ToString("0.###", CultureInfo.InvariantCulture));
            if (tracks is { } initial)
            {
                // Don't inherit a numeric track ID, a second subtitle or an
                // explicit visibility choice from the preceding episode.
                options.Add(initial.ExternalAudio ? "aid=no" : "aid=auto");
                options.Add(initial.ExternalSubtitle ? "sid=no" : "sid=auto");
                options.Add("secondary-sid=no");
                if (initial.SubtitlesVisible is { } visible)
                {
                    options.Add(visible ? "sub-visibility=yes" : "sub-visibility=no");
                    options.Add(visible ? "secondary-sub-visibility=yes" : "secondary-sub-visibility=no");
                }
            }
            return string.Join(',', options);
        }
    }

    // Directory.Exists can block for a disconnected share. Never perform those checks on either event loop.
    private async Task ResolveAsync(LoadRequest request)
    {
        try
        {
            var input = await Task.Run(() => PlaybackInput.Resolve(request.Path), request.Token).ConfigureAwait(false);
            await Invoke(() =>
            {
                if (_current != request) return;
                request.Token.ThrowIfCancellationRequested();
                request.Input = input;
                // Wait for the demuxer's real mpv IDs before emitting audio.
                Native.Check(Native.Set(_handle, "pause", request.Tracks?.AudioIndex != null ? "yes" : "no"));
                request.Entry = Native.Load(_handle, input.Path, request.Options);
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            request.Ready.TrySetCanceled(request.Token);
        }
        catch (Exception ex)
        {
            request.Ready.TrySetException(ex is MpvException ? ex : new MpvException(-13));
        }
    }

    private void StopCurrent()
    {
        if (_current == null) return;
        var previous = _current;
        _current = null;
        previous.Ready.TrySetCanceled(previous.Token);
        CancelCommands();
        if (previous.Entry > 0) Native.Stop(_handle);
        _state = _state with { Loaded = false, Started = false, Buffering = false, Seeking = false };
        Publish(true);
    }

    private void CancelCommands()
    {
        foreach (var (id, reply) in _commands)
        {
            Native.Abort(_handle, id);
            reply.TrySetCanceled();
        }
        _commands.Clear();
    }

    private void Handle(Native.Event e)
    {
        switch (e.Id)
        {
            case Native.EventId.CommandReply:
                if (_commands.Remove(e.Tag, out var reply))
                {
                    if (e.Error < 0) reply.TrySetException(new MpvException(e.Error));
                    else reply.TrySetResult();
                }
                break;
            case Native.EventId.StartFile:
                _startedEntry = Marshal.ReadInt64(e.Data);
                break;
            case Native.EventId.FileLoaded:
                if (_current is { } load && load.Entry == _startedEntry)
                {
                    InitializeFileState();
                    if (load.Tracks is { } tracks) SelectInitialTracks(tracks);
                    load.Ready.TrySetResult();
                }
                break;
            case Native.EventId.EndFile:
                Finish(Marshal.PtrToStructure<Native.EndFile>(e.Data));
                break;
            case Native.EventId.VideoReconfig:
            case Native.EventId.AudioReconfig:
                _tracksDirty = _diagnosticsDirty = true;
                break;
            case Native.EventId.PlaybackRestart:
                if (_state.Loaded && _current?.Entry == _startedEntry)
                {
                    // The first decoded frame supplies codec profiles. A later restart
                    // confirms that decoding resumed after a seek or buffer stall.
                    if (!_state.Started) _tracksDirty = true;
                    _state = _state with { Started = true, RestartCount = _state.RestartCount + 1 };
                    _notifyImmediately = true;
                }
                _diagnosticsDirty = true;
                break;
            case Native.EventId.PropertyChange:
                OnProperty((Watched)e.Tag, Marshal.PtrToStructure<Native.Property>(e.Data));
                break;
            case Native.EventId.Overflow:
                throw new MpvException(-1);
            case Native.EventId.Shutdown:
                _closing = true;
                break;
        }
    }

    private void SelectInitialTracks(InitialTracks initial)
    {
        // mpv IDs start at one in each lane. Emby uses absolute ffmpeg
        // stream indices, which can be sparse or interleaved with attachments.
        void Select(string type, string property, int? index)
        {
            if (index == null) return;
            var track = _state.Tracks.FirstOrDefault(t => t.Type == type && !t.External && t.FfmpegIndex == index);
            if (track is { Selected: false })
                Native.Set(_handle, property, track.Id.ToString(CultureInfo.InvariantCulture));
        }
        if (initial.AudioIndex == null && initial.SubtitleIndex == null) return;
        Select("audio", "aid", initial.AudioIndex);
        Select("sub", "sid", initial.SubtitleIndex);
        if (initial.AudioIndex != null)
        {
            Native.Set(_handle, "pause", "no");
            _state = _state with { Paused = Native.Flag(_handle, "pause") };
        }
        _tracksDirty = _notifyImmediately = true;
        FlushState();
    }

    private void Finish(Native.EndFile end)
    {
        if (_current is not { } load || end.EntryId != load.Entry) return;
        if (end.Reason == Native.EndReason.Redirect && end.InsertCount > 1)
        {
            // The app owns the queue. Otherwise mpv silently plays entry two after we report EOF
            // for entry one, even if the user has already closed the playback session.
            StopCurrentPlaylist(load);
            return;
        }
        if (end.Reason == Native.EndReason.Redirect && end.InsertCount == 1)
        {
            load.Entry = end.InsertId;
            return;
        }
        if (end.Reason == Native.EndReason.Error && !load.Ready.Task.IsCompleted &&
            load.Input?.Alternate is string fallback && !load.Token.IsCancellationRequested)
        {
            load.Input = new(fallback, IsDisc: true);
            load.Entry = Native.Load(_handle, fallback, load.Options);
            return;
        }

        _current = null;
        bool loaded = _state.Loaded;
        _state = _state with { Loaded = false, Started = false, Buffering = false, Seeking = false };
        Publish(true);
        if (end.Reason is Native.EndReason.Stop or Native.EndReason.Quit)
        {
            load.Ready.TrySetCanceled(load.Token);
            return;
        }
        MpvException? error = null;
        if (end.Reason != Native.EndReason.Eof || !loaded)
        {
            error = load.Input?.IsDisc == true && end.Error is -13 or -16 or -17
                ? new MpvException(end.Error, "无法读取光盘，请确认是结构完整的未加密蓝光或 DVD。")
                : new MpvException(end.Error < 0 ? end.Error : -13);
        }
        if (!loaded) load.Ready.TrySetException(error ?? new MpvException(-13));
        else Notify(Ended, new(_state.LoadId, error?.Message));
    }

    // DVD VM stills can drain both decoders but hold the last image indefinitely.
    // An ordinary END_FILE always wins. Never guess EOF from the position alone.
    private void CheckDvdEnd()
    {
        if (_current is not { DvdEof: true } dvd || !_state.Loaded) return;
        if (_state.Paused || _state.Seeking || _state.Buffering || _state.Duration <= 0 ||
            Math.Abs(_state.Duration - _state.Position) > .5 || _commands.Count > 0)
        {
            dvd.DvdEndCheckAt = 0;
            return;
        }
        long now = Environment.TickCount64;
        if (dvd.DvdEndCheckAt == 0) dvd.DvdEndCheckAt = now + 800;
        if (now < dvd.DvdEndCheckAt) return;

        dvd.DvdEndCheckAt = 0;
        dvd.DvdEof = false;
        if (_startedEntry != dvd.Entry || !Native.Flag(_handle, "eof-reached") || !Native.Flag(_handle, "core-idle") ||
            Native.Flag(_handle, "pause") || Native.Flag(_handle, "seeking") || Native.Flag(_handle, "paused-for-cache") ||
            Native.Get(_handle, "disc-menu-active") != "no" || Native.Get(_handle, "keep-open") != "no" ||
            Math.Abs(_state.Duration - Native.Number(_handle, "playback-time")) > .5 ||
            _state.Chapters.Count > 1 && Native.Number(_handle, "chapter") < _state.Chapters.Count - 1) return;

        // Clear the native entry first so the ensuing STOP event cannot finish it twice.
        long loadId = _state.LoadId;
        StopCurrent();
        Notify(Ended, new(loadId, null));
    }

    private void StopCurrentPlaylist(LoadRequest load)
    {
        var error = new MpvException(-17, "此链接包含多个节目，请将它添加为播放列表媒体源。");
        load.Ready.TrySetException(error);
        bool loaded = _state.Loaded;
        StopCurrent();
        if (loaded) Notify(Ended, new(_state.LoadId, error.Message));
    }

    private static void Notify<T>(Action<T>? handler, T args)
    {
        try { handler?.Invoke(args); }
        catch (Exception ex)
        {
            // UI teardown must never prevent the native thread from releasing the decoder and HWND.
            System.Diagnostics.Trace.TraceWarning("Playback observer: {0}", ex.GetType().Name);
        }
    }
}
