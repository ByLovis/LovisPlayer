using System.Net;
using System.Security.Cryptography;
using LovisPlayer.Desktop.Services;

namespace LovisPlayer.UiTests;

internal static class CaptionModelTests
{
    public static async Task RunAsync()
    {
        var temp = Directory.CreateTempSubdirectory("LovisPlayer-models-");
        try
        {
            var bytes = RandomNumberGenerator.GetBytes(160_000);
            var model = CaptionModels.All[0] with { Bytes = bytes.Length, Sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes)) };
            var feed = new Feed(bytes);
            var models = new CaptionModels(Path.Combine(temp.FullName, "模型"), () => new(feed, disposeHandler: false));
            var reports = new Reports();
            string path = await models.EnsureAsync(model, reports, default);
            if (reports.Values is not [0, > 0 and < 1, .., 1] || !bytes.SequenceEqual(File.ReadAllBytes(path)) ||
                Path.GetFileName(path) != "ggml-tiny.bin" || feed.Requests != 2)
                throw new InvalidOperationException("Missing progress, anonymous redirect or verified model.");
            await models.EnsureAsync(model, null, default);
            if (feed.Requests != 2) throw new InvalidOperationException("A valid model was downloaded again.");

            var damaged = bytes.ToArray();
            damaged[^1] ^= 1;
            string source = Path.Combine(temp.FullName, "local.bin");
            File.WriteAllBytes(source, damaged);
            await RejectAsync(models.ImportAsync(model, source, null, default));
            File.WriteAllBytes(source, bytes[..^1]);
            await RejectAsync(models.ImportAsync(model, source, null, default));
            await models.VerifyAsync(model, null, default);
            File.WriteAllBytes(path, damaged);
            await RejectAsync(models.VerifyAsync(model, null, default));
            if (feed.Requests != 2) throw new InvalidOperationException("Local model validation contacted the network.");
            File.WriteAllBytes(source, bytes);
            await models.ImportAsync(model, source, null, default);
            await models.VerifyAsync(model, null, default);

            File.Delete(path);
            using var cancel = new CancellationTokenSource();
            try
            {
                await models.EnsureAsync(model, new Reports(cancel), cancel.Token);
                throw new InvalidOperationException("Cancelled model download completed.");
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
            feed.Body = damaged;
            await RejectAsync(models.EnsureAsync(model, null, default));
            feed.Location = "https://hf.co.invalid/redirect";
            await RejectAsync(models.EnsureAsync(model, null, default));
            feed.Location = "http://huggingface.co/downgrade";
            await RejectAsync(models.EnsureAsync(model, null, default));
            if (Directory.EnumerateFiles(Path.GetDirectoryName(path)!).Any())
                throw new InvalidOperationException("A cancelled or rejected model left a file behind.");
        }
        finally { temp.Delete(recursive: true); }
        Console.WriteLine("PASS  Caption model install, import, verification, cancellation and anonymous redirects.");
    }

    private static async Task RejectAsync(Task task)
    {
        try { await task; }
        catch (InvalidDataException) { return; }
        throw new InvalidOperationException("Invalid model or unsafe redirect was accepted.");
    }

    private sealed class Reports(CancellationTokenSource? cancel = null) : IProgress<double>
    {
        internal List<double> Values { get; } = [];
        public void Report(double value)
        {
            Values.Add(value);
            if (value > 0) cancel?.Cancel();
        }
    }

    private sealed class Feed(byte[] bytes) : HttpMessageHandler
    {
        internal int Requests { get; private set; }
        internal byte[] Body { get; set; } = bytes;
        internal string Location { get; set; } = "https://cas-bridge.xethub.hf.co/file";

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests++;
            if (request.Method != HttpMethod.Get || request.Headers.Authorization != null || request.Headers.Contains("Cookie") ||
                request.Headers.Contains("X-Emby-Token"))
                throw new InvalidOperationException("Model requests must be anonymous.");
            if (request.RequestUri is { Host: "huggingface.co" } url && url.AbsolutePath.EndsWith("/ggml-tiny.bin", StringComparison.Ordinal))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Redirect) { Headers = { Location = new Uri(Location) } });
            if (request.RequestUri?.Host != "cas-bridge.xethub.hf.co")
                throw new InvalidOperationException("Unexpected model host.");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Body) });
        }
    }
}
