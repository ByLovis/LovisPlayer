using System.Net;
using System.Net.Sockets;
using LovisPlayer.Core;
using LovisPlayer.Playback;

namespace LovisPlayer.Tests;

internal static class CaptionAudioTests
{
    public static async Task RunAsync()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = deadline.Token;
        var wav = StereoFixture();
        string file = Path.Combine(Path.GetTempPath(), $"LovisPlayer 语音 {Guid.NewGuid():N}.wav");
        await File.WriteAllBytesAsync(file, wav, ct);
        try
        {
            CheckWindow(await CaptionAudio.ReadAsync(file, 1, 0, 1.5, 2, ct));
            var tail = await CaptionAudio.ReadAsync(file, 1, null, 3.5, 5, ct);
            if (Math.Abs(tail.Length - 8000) > 32 ||
                (await CaptionAudio.ReadAsync(file, 1, 0, 4, 1, ct)).Length != 0 ||
                (await CaptionAudio.ReadAsync(file, 1, 0, 5, 1, ct)).Length != 0)
                throw new InvalidDataException("PCM extraction did not stop at EOF.");
            try
            {
                await CaptionAudio.ReadAsync(file, 1, 7, 0, 2, ct);
                throw new InvalidOperationException("A mismatched audio stream was transcribed.");
            }
            catch (InvalidDataException) { }
        }
        finally { File.Delete(file); }

        using var upstream = new HttpClient(new WaveHandler(wav));
        await using var relay = new MediaRelay(upstream);
        string url = relay.Register(new WebMedia(new Uri("https://example.invalid/media.wav")), "wav");
        CheckWindow(await CaptionAudio.ReadAsync(url, 1, 0, 1.5, 2, ct));

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var read = CaptionAudio.ReadAsync($"http://{listener.LocalEndpoint}/stall.wav", 1, 0, 0, 1, cancel.Token);
        using var pending = await listener.AcceptTcpClientAsync(ct);
        await cancel.CancelAsync();
        try
        {
            await read.WaitAsync(TimeSpan.FromSeconds(5));
            throw new InvalidOperationException("Canceled PCM read succeeded.");
        }
        catch (OperationCanceledException) when (read.IsCanceled && !ct.IsCancellationRequested) { }
        Console.WriteLine("PASS  Caption audio · track, stereo downmix, resampling, seek, relay, EOF and cancellation.");
    }

    private static void CheckWindow(float[] samples)
    {
        // At source time 1.5s this window starts with half a second of silence.
        if (Math.Abs(samples.Length - 32000) > 32 || samples.Any(x => !float.IsFinite(x)) ||
            Array.FindIndex(samples, x => Math.Abs(x) > .05) is < 7968 or > 8032 ||
            samples.Skip(8100).Max() is < .1f or > .6f)
            throw new InvalidDataException("Incorrect 16 kHz mono window.");
    }

    private static byte[] StereoFixture()
    {
        const int rate = 48_000, frames = rate * 4;
        using var data = new MemoryStream();
        using var w = new BinaryWriter(data);
        w.Write("RIFF"u8);
        w.Write(36 + frames * 4);
        w.Write("WAVEfmt "u8);
        w.Write(16);
        w.Write((short)1);
        w.Write((short)2);
        w.Write(rate);
        w.Write(rate * 4);
        w.Write((short)4);
        w.Write((short)16);
        w.Write("data"u8);
        w.Write(frames * 4);
        for (int i = 0; i < frames; i++)
        {
            w.Write((short)0);
            w.Write((short)(i < 2 * rate ? 0 : 12000 * Math.Sin(i * 2 * Math.PI * 600 / rate)));
        }
        return data.ToArray();
    }

    private sealed class WaveHandler(byte[] data) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var range = request.Headers.Range?.Ranges.FirstOrDefault();
            int start = (int)(range?.From ?? 0);
            int end = (int)Math.Min(data.Length - 1, range?.To ?? long.MaxValue);
            if (start > end) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.RequestedRangeNotSatisfiable));
            var response = new HttpResponseMessage(range == null ? HttpStatusCode.OK : HttpStatusCode.PartialContent)
            {
                Content = new ByteArrayContent(data, start, end - start + 1)
            };
            response.Headers.AcceptRanges.Add("bytes");
            response.Content.Headers.ContentType = new("audio/wav");
            if (range != null) response.Content.Headers.ContentRange = new(start, end, data.Length);
            return Task.FromResult(response);
        }
    }
}
