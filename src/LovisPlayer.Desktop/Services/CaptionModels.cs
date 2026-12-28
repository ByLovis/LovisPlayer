using System.Net;
using System.Security.Cryptography;

namespace LovisPlayer.Desktop.Services;

internal sealed record CaptionModel(string Id, string Label, long Bytes, string Sha256);

internal sealed class CaptionModels(string directory, Func<HttpClient>? createClient = null)
{
    // Multilingual GGML files. Pin both the revision and its LFS object sizes and SHA-256 digests.
    private const string Root = "https://huggingface.co/ggerganov/whisper.cpp/resolve/5359861c739e955e79d9a303bcbc70fb988958b1/";
    public static IReadOnlyList<CaptionModel> All { get; } =
    [
        new("tiny", "Tiny", 77_691_713, "be07e048e1e599ad46341c8d2a135645097a538221678b7acdd1b1919c6e1b21"),
        new("base", "Base", 147_951_465, "60ed5bc3dd14eea856493d334349b405782ddcaf0028d4b5df4088345fba2efe"),
        new("small", "Small", 487_601_967, "1be3a9b2063867b937e64e2ec7483364a79917e157fa98c5d94b5c1fffea987b"),
        new("large-v3-turbo-q5_0", "Large v3 Turbo Q5", 574_041_195, "394221709cd5ad1f40c46e6031ca61bce88931e6e088c188294c6d5a55ffa7e2")
    ];

    public string PathFor(CaptionModel model)
    {
        if (!All.Any(item => item.Id == model.Id)) throw new ArgumentException("未知的语音识别模型。");
        return Path.Combine(directory, $"ggml-{model.Id}.bin");
    }

    // Loading an already installed model must never silently initiate a download.
    public Task<string> VerifyAsync(CaptionModel model, IProgress<double>? progress, CancellationToken ct) =>
        Task.Run(async () =>
        {
            string path = PathFor(model);
            using var input = File.OpenRead(path);
            await TransferAsync(model, input, null, progress, ct);
            progress?.Report(1);
            return path;
        }, ct);

    public Task<string> ImportAsync(CaptionModel model, string source, IProgress<double>? progress, CancellationToken ct) =>
        Task.Run(async () =>
        {
            string path = PathFor(model);
            if (string.Equals(Path.GetFullPath(source), Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase))
                return await VerifyAsync(model, progress, ct);
            using var input = File.OpenRead(source);
            return await InstallAsync(model, path, input, progress, ct);
        }, ct);

    public Task<string> EnsureAsync(CaptionModel model, IProgress<double>? progress, CancellationToken ct) =>
        Task.Run(async () =>
        {
            string path = PathFor(model);
            if (File.Exists(path))
            {
                try { return await VerifyAsync(model, progress, ct); }
                catch (InvalidDataException) { /* Explicit download can repair a damaged local model. */ }
            }

            // A dedicated anonymous client keeps cookies and media server credentials out of model requests.
            using var client = createClient?.Invoke() ?? Endpoints.Client(TimeSpan.FromSeconds(45));
            var uri = new Uri(Root + Path.GetFileName(path));
            for (int redirects = 0; redirects <= 5; redirects++)
            {
                using var response = await client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct);
                if (response.StatusCode is HttpStatusCode.Moved or HttpStatusCode.Redirect or HttpStatusCode.RedirectMethod
                    or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect && response.Headers.Location is { } to)
                {
                    uri = new Uri(uri, to);
                    if (uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort || uri.UserInfo.Length != 0 ||
                        !(uri.IdnHost is "huggingface.co" or "hf.co" || uri.IdnHost.EndsWith(".huggingface.co", StringComparison.Ordinal) ||
                          uri.IdnHost.EndsWith(".hf.co", StringComparison.Ordinal)))
                        throw new InvalidDataException("模型下载地址异常，请改用本地导入。");
                    continue;
                }
                if (response.StatusCode != HttpStatusCode.OK)
                    throw new InvalidDataException($"模型下载失败 (HTTP {(int)response.StatusCode})，请重试或改用本地导入。");
                if (response.Content.Headers.ContentLength is long length && length != model.Bytes)
                    throw new InvalidDataException("下载的模型大小不符，请重试或改用本地导入。");
                using var input = await response.Content.ReadAsStreamAsync(ct);
                return await InstallAsync(model, path, input, progress, ct);
            }
            throw new InvalidDataException("模型下载重定向次数过多。");
        }, ct);

    private static async Task<string> InstallAsync(CaptionModel model, string path, Stream input, IProgress<double>? progress, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temp = path + $".{Guid.NewGuid():N}.part";
        var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, FileOptions.Asynchronous);
        try
        {
            using (output)
                await TransferAsync(model, input, output, progress, ct);
            ct.ThrowIfCancellationRequested();
            File.Move(temp, path, overwrite: true);
        }
        catch
        {
            File.Delete(temp);
            throw;
        }
        progress?.Report(1);
        return path;
    }

    private static async Task TransferAsync(CaptionModel model, Stream input, Stream? output, IProgress<double>? progress, CancellationToken ct)
    {
        if (input.CanSeek && input.Length != model.Bytes) throw new InvalidDataException($"文件大小与 {model.Label} 模型不符。");
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        byte[] buffer = new byte[65536];
        long total = 0, percent = 0;
        progress?.Report(0);
        while (true)
        {
            // ResponseHeadersRead leaves the body outside HttpClient.Timeout.
            timeout.CancelAfter(TimeSpan.FromSeconds(60));
            int count = await input.ReadAsync(buffer, timeout.Token);
            if (count == 0) break;
            total += count;
            if (total > model.Bytes) throw new InvalidDataException("模型文件过大。");
            hash.AppendData(buffer, 0, count);
            if (output != null) await output.WriteAsync(buffer.AsMemory(0, count), ct);
            if (total * 100 / model.Bytes > percent && total < model.Bytes)
            {
                percent = total * 100 / model.Bytes;
                progress?.Report((double)total / model.Bytes);
            }
        }
        ct.ThrowIfCancellationRequested();
        if (total != model.Bytes || Convert.ToHexStringLower(hash.GetHashAndReset()) != model.Sha256)
            throw new InvalidDataException($"{model.Label} 模型校验失败，请重新下载或导入匹配的模型文件。");
    }
}
