using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Whisper.net;
using Whisper.net.LibraryLoader;

namespace LovisPlayer.Desktop.Services;

internal sealed record SpeechLine(double Start, double End, string Text);

// Native models and GPU drivers run outside the WPF and mpv process. Only the
// checked model path, language and short PCM buffers cross the anonymous pipes.
internal static class CaptionWorker
{
    public const int Rate = 16000;

    public static async Task<int> RunAsync()
    {
        if (!Console.IsInputRedirected || !Console.IsOutputRedirected) return 2;
        try
        {
            using var reader = new BinaryReader(Console.OpenStandardInput());
            using var writer = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true };
            string id = reader.ReadString();
            var model = CaptionModels.All.Single(m => m.Id == id);
            string path = reader.ReadString();
            string language = reader.ReadString();
            bool gpu = reader.ReadBoolean();
            using var guard = File.OpenRead(path);
            if (guard.Length != model.Bytes || Convert.ToHexStringLower(SHA256.HashData(guard)) != model.Sha256) return 3;
            RuntimeOptions.RuntimeLibraryOrder = gpu ? [RuntimeLibrary.Vulkan, RuntimeLibrary.Cpu] : [RuntimeLibrary.Cpu];
            using var factory = WhisperFactory.FromPath(path, new WhisperFactoryOptions { UseGpu = gpu });
            var builder = factory.CreateBuilder().WithThreads(Math.Clamp(Environment.ProcessorCount / 2, 1, 4))
                .WithNoContext().WithTemperatureInc(0).WithTokenTimestamps().WithMaxSegmentLength(60).SplitOnWord();
            if (language.Length == 0) builder.WithLanguageDetection();
            else builder.WithLanguage(language);
            using var decoder = builder.Build();
            using var raw = typeof(CaptionWorker).Assembly.GetManifestResourceStream("silero.bin")!;
            using var detector = WhisperVadFactory.FromStream(raw);
            using var vad = detector.CreateBuilder().WithUseGpu(false).WithThreads(1)
                .WithMinSpeechDuration(TimeSpan.FromMilliseconds(140)).WithSpeechPadding(TimeSpan.FromMilliseconds(180)).Build();
            writer.WriteLine("ready " + (RuntimeOptions.LoadedLibrary == RuntimeLibrary.Vulkan ? "Vulkan" : "CPU"));
            while (true)
            {
                int count = reader.ReadInt32();
                if (count == 0) return 0;
                if (count is < 1 or > Rate * 30) return 4;
                float[] audio = new float[count];
                reader.BaseStream.ReadExactly(MemoryMarshal.AsBytes(audio.AsSpan()));
                var intervals = vad.DetectSpeech(audio).ToArray();
                var lines = new List<SpeechLine>();
                if (intervals.Length != 0)
                {
                    // Keep the original time base, including silences, when filtering model output.
                    await foreach (var segment in decoder.ProcessAsync(audio))
                    {
                        string text = segment.Text.Trim();
                        double start = Math.Max(0, segment.Start.TotalSeconds);
                        double end = Math.Min((double)count / Rate, segment.End.TotalSeconds);
                        if (text.Length == 0 || end <= start) continue;
                        var matching = intervals.Where(i => i.Start.TotalSeconds < end && i.End.TotalSeconds > start).ToList();
                        if (matching.Count == 0) continue;
                        start = Math.Max(start, matching[0].Start.TotalSeconds);
                        end = Math.Min(end, matching[^1].End.TotalSeconds + .25);
                        lines.Add(new(start, end, text));
                    }
                }
                writer.WriteLine("lines " + JsonSerializer.Serialize(lines));
            }
        }
        catch (EndOfStreamException) { return 0; }
        catch (Exception error)
        {
            Console.Error.WriteLine(error.GetType().Name);
            return 1;
        }
    }
}

internal sealed class CaptionRecognizer(CaptionModel model, string path, string language, bool preferGpu) : IDisposable
{
    private Process? _process;
    private bool _gpu = preferGpu;
    public string Backend { get; private set; } = "";

    // One request at a time on a worker thread. A stalled native call, a seek or
    // closing the player can all interrupt a blocking read without touching mpv.
    public Task<SpeechLine[]> DecodeAsync(float[] samples, CancellationToken ct) => Task.Run(() =>
    {
        try
        {
            try { return Request(samples, ct); }
            catch (Exception ex) when (_gpu && !ct.IsCancellationRequested && ex is not OutOfMemoryException)
            {
                Dispose();
                _gpu = false;
                return Request(samples, ct);
            }
        }
        finally { if (ct.IsCancellationRequested) Dispose(); }
    }, ct);

    private SpeechLine[] Request(float[] samples, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        bool starting = _process == null;
        var process = _process ??= Process.Start(new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "LovisPlayer.exe"))
        {
            Arguments = "--caption-worker",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8
        }) ?? throw new IOException();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(2));
        using var registration = timeout.Token.Register(() => Stop(process));
        using var input = new BinaryWriter(process.StandardInput.BaseStream, Encoding.UTF8, leaveOpen: true);
        if (starting)
        {
            process.BeginErrorReadLine();
            input.Write(model.Id);
            input.Write(path);
            input.Write(language);
            input.Write(_gpu);
            input.Flush();
            Backend = Read("ready ");
        }
        input.Write(samples.Length);
        input.Write(MemoryMarshal.AsBytes(samples.AsSpan()));
        input.Flush();
        return JsonSerializer.Deserialize<SpeechLine[]>(Read("lines ")) ?? throw new IOException();

        string Read(string prefix)
        {
            while (process.StandardOutput.ReadLine() is { } line)
                if (line.StartsWith(prefix, StringComparison.Ordinal)) return line[prefix.Length..];
            ct.ThrowIfCancellationRequested();
            throw new InvalidDataException("识别引擎未能运行，请检查模型、显卡驱动和 VC++ 运行库。");
        }
    }

    private static void Stop(Process process)
    {
        try { if (!process.HasExited) process.Kill(); }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
    }

    public void Dispose()
    {
        if (_process == null) return;
        Stop(_process);
        _process.Dispose();
        _process = null;
    }
}
