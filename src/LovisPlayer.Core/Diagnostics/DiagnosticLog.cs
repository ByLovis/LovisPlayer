using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;

namespace LovisPlayer.Core;

public enum DiagnosticEvent
{
    AppStarted, AppExit, UnhandledError, SettingsError, LoggingEnabled,
    PlaybackOpening, PlaybackStarted, PlaybackError, PlaybackStopped, PlaybackSeek,
    SubtitleSelected, TranslationStarted, SubtitleExtractEmby, SubtitleExtractExternal,
    SubtitleExtractFile, SubtitleExtractWindow, SubtitleExtractDecoded, SubtitleBufferRead, SubtitleBufferWait, SubtitleExtractError, SubtitleFallback, SubtitleExtracted,
    TranslationCacheHit, TranslationRequest, TranslationProgress, TranslationApplied, TranslationError,
    TranslationCanceled, ModelListRequested, ModelListLoaded, ModelListError,
    SpeechStarted, SpeechReadFailed, SpeechReadCanceled, SpeechBufferWait, SpeechBufferRead, SpeechRecognized, SpeechTranslated,
    SpeechError, SpeechStopped, SpeechTranslationError, TranslationWindowReady,
    SpeechPrepared, SpeechPrepareWait, DiskCacheActive, DiskCacheUnavailable, DiskCacheFailed, TranslationBatchRetry
}

/// <summary>
/// A bounded local event log. Only typed, non-content fields cross the queue.
/// Neither application messages nor exception strings are eligible for logging.
/// </summary>
public sealed class DiagnosticLog : IDisposable
{
    private const int MaxBytes = 1024 * 1024;
    private const int Files = 4;
    private const int PerSecond = 64;
    private static readonly Version ClientVersion = new(Endpoints.ClientVersion);
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        Converters =
        {
            new JsonStringEnumConverter<DiagnosticEvent>(allowIntegerValues: false),
            new JsonStringEnumConverter<Failure>(allowIntegerValues: false)
        }
    };

    private enum Failure
    {
        Service, Network, Dns, Connection, Tls, Timeout, Canceled, InvalidData, InvalidArgument,
        Unsupported, AccessDenied, MissingFile, Storage, Json, Native, Unexpected
    }

    private abstract record Job;

    private sealed record Entry(DateTimeOffset Utc, Version Version, int Run, long Sequence, DiagnosticEvent Event,
        long? LoadId, int? TrackId, int? StreamIndex, double? Position, double? Duration, int? Count,
        int? Status, long? ElapsedMs, Failure? Error, int? Code, int? SessionId, long? Dropped) : Job;

    private enum Operation { Flush, Clear, Export }

    private sealed record Barrier(Operation Action, string? Destination) : Job
    {
        public TaskCompletionSource Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private readonly Channel<Job> _queue = Channel.CreateBounded<Job>(new BoundedChannelOptions(512)
    {
        SingleReader = true,
        AllowSynchronousContinuations = false
    });
    private readonly int _run = Random.Shared.Next(1, int.MaxValue);
    private readonly Lock _gate = new();
    private readonly int[] _rate = new int[Enum.GetValues<DiagnosticEvent>().Length];
    private readonly Task _writer;
    private long _second, _sequence, _dropped;
    private volatile bool _enabled;

    public string DirectoryPath { get; }
    public bool Enabled
    {
        get => _enabled;
        set { lock (_gate) _enabled = value; }
    }

    public DiagnosticLog(string root, bool enabled = true)
    {
        DirectoryPath = Path.Combine(Path.GetFullPath(root), "logs");
        _enabled = enabled;
        _writer = Task.Run(ProcessAsync);
    }

    // Never wait for the filesystem or for space in the queue on a playback thread.
    public void Write(DiagnosticEvent kind, long? loadId = null, int? trackId = null, int? streamIndex = null,
        double? position = null, double? duration = null, int? count = null, int? status = null,
        long? elapsedMs = null, Exception? error = null, int? code = null, int? sessionId = null)
    {
        if (!_enabled || !Enum.IsDefined(kind)) return;
        lock (_gate)
        {
            if (!_enabled) return;
            long second = Environment.TickCount64 / 1000;
            if (_second != second)
            {
                Array.Clear(_rate);
                _second = second;
            }
            if (_rate[(int)kind] >= PerSecond) { _dropped++; return; }
            _rate[(int)kind]++;
            status ??= error switch
            {
                ServiceException service => (int?)service.Status,
                HttpRequestException http => (int?)http.StatusCode,
                _ => null
            };
            var entry = new Entry(DateTimeOffset.UtcNow, ClientVersion, _run, ++_sequence, kind, loadId, trackId,
                streamIndex, Seconds(position), Seconds(duration), count, status, elapsedMs, Classify(error, code),
                code, sessionId, _dropped == 0 ? null : _dropped);
            if (_queue.Writer.TryWrite(entry)) _dropped = 0;
            else _dropped++;
        }
    }

    private static double? Seconds(double? seconds) =>
        seconds is double value && double.IsFinite(value) ? Math.Round(value, 3) : null;

    private static Failure? Classify(Exception? error, int? code) => error switch
    {
        null => null,
        ServiceException => Failure.Service,
        HttpRequestException { HttpRequestError: HttpRequestError.NameResolutionError } => Failure.Dns,
        HttpRequestException { HttpRequestError: HttpRequestError.ConnectionError } => Failure.Connection,
        HttpRequestException { HttpRequestError: HttpRequestError.SecureConnectionError } => Failure.Tls,
        HttpRequestException => Failure.Network,
        TimeoutException or OperationCanceledException { InnerException: TimeoutException } => Failure.Timeout,
        OperationCanceledException => Failure.Canceled,
        InvalidDataException => Failure.InvalidData,
        ArgumentException => Failure.InvalidArgument,
        NotSupportedException => Failure.Unsupported,
        UnauthorizedAccessException => Failure.AccessDenied,
        FileNotFoundException or DirectoryNotFoundException => Failure.MissingFile,
        IOException => Failure.Storage,
        JsonException => Failure.Json,
        _ => code.HasValue ? Failure.Native : Failure.Unexpected
    };

    public Task FlushAsync() => EnqueueAsync(Operation.Flush);
    public Task ClearAsync() => EnqueueAsync(Operation.Clear);
    public Task ExportAsync(string destination) => EnqueueAsync(Operation.Export, destination);

    private async Task EnqueueAsync(Operation action, string? destination = null)
    {
        var barrier = new Barrier(action, destination);
        await _queue.Writer.WriteAsync(barrier).ConfigureAwait(false);
        await barrier.Completion.Task.ConfigureAwait(false);
    }

    private async Task ProcessAsync()
    {
        bool failed = false;
        await foreach (var job in _queue.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            if (job is Entry entry)
            {
                try { Append(entry); }
                catch (Exception e) when (e is not OutOfMemoryException) { failed = true; }
                continue;
            }
            var barrier = (Barrier)job;
            try
            {
                switch (barrier.Action)
                {
                    case Operation.Flush when failed:
                        failed = false;
                        throw new IOException("部分诊断记录未能写入，请检查磁盘空间与目录权限。");
                    case Operation.Clear:
                        if (HasDirectory())
                            for (int i = 0; i < Files; i++) File.Delete(Slot(i));
                        failed = false;
                        break;
                    case Operation.Export:
                        Export(barrier.Destination!);
                        break;
                }
                barrier.Completion.TrySetResult();
            }
            catch (Exception e) when (e is not OutOfMemoryException) { barrier.Completion.TrySetException(e); }
        }
    }

    private bool HasDirectory()
    {
        if (!Directory.Exists(DirectoryPath)) return false;
        if (File.GetAttributes(DirectoryPath).HasFlag(FileAttributes.ReparsePoint))
            throw new IOException("诊断目录不能是链接。");
        return true;
    }

    private string Slot(int index)
    {
        string name = Path.Combine(DirectoryPath, $"events-{index}.jsonl");
        var info = new FileInfo(name);
        if (info.Exists && info.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new IOException("诊断文件不能是链接。");
        return name;
    }

    private void Append(Entry entry)
    {
        if (!HasDirectory())
        {
            Directory.CreateDirectory(DirectoryPath);
            if (!HasDirectory()) throw new IOException("无法创建诊断目录。");
        }
        var file = new FileInfo(Slot(0));
        var bytes = JsonSerializer.SerializeToUtf8Bytes(entry, Json);
        if (file.Exists && file.Length + bytes.Length + 1 > MaxBytes)
        {
            for (int i = Files - 2; i >= 0; i--)
            {
                string source = Slot(i);
                if (File.Exists(source)) File.Move(source, Slot(i + 1), overwrite: true);
            }
        }
        using var stream = new FileStream(file.FullName, FileMode.Append, FileAccess.Write, FileShare.Read);
        stream.Write(bytes);
        stream.WriteByte((byte)'\n');
    }

    private void Export(string destination)
    {
        // Never zip the directory or copy a file verbatim. Revalidate each line
        // and reserialize only the whitelisted fields, including after manual edits.
        using var buffer = new MemoryStream();
        bool any = false;
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            if (HasDirectory())
            {
                for (int i = Files - 1; i >= 0; i--)
                {
                    var file = new FileInfo(Slot(i));
                    if (!file.Exists || file.Length is <= 0 or > MaxBytes) continue;
                    using var validated = new MemoryStream();
                    foreach (string line in File.ReadLines(file.FullName))
                    {
                        if (line.Length is 0 or > 2048) continue;
                        Entry? entry;
                        try { entry = JsonSerializer.Deserialize<Entry>(line, Json); }
                        catch (JsonException) { continue; }
                        if (entry is not { Sequence: > 0, Version: not null, Run: > 0 } || entry.Utc == default ||
                            !Enum.IsDefined(entry.Event) || entry.Error is { } error && !Enum.IsDefined(error) ||
                            !double.IsFinite(entry.Position ?? 0) || !double.IsFinite(entry.Duration ?? 0)) continue;
                        var bytes = JsonSerializer.SerializeToUtf8Bytes(entry, Json);
                        if (validated.Length + bytes.Length + 1 > MaxBytes) break;
                        validated.Write(bytes);
                        validated.WriteByte((byte)'\n');
                    }
                    if (validated.Length == 0) continue;
                    using var output = zip.CreateEntry(file.Name, CompressionLevel.Fastest).Open();
                    validated.WriteTo(output);
                    any = true;
                }
            }
            if (!any) throw new InvalidOperationException("没有可导出的诊断记录。");
        }
        using var archive = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        buffer.WriteTo(archive);
    }

    public void Dispose()
    {
        Enabled = false;
        _queue.Writer.TryComplete();
        _writer.Wait(TimeSpan.FromMilliseconds(500));
    }
}
