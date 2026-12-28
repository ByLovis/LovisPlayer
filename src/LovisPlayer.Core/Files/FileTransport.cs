using System.Buffers;
using System.Net;
using System.Xml;

namespace LovisPlayer.Core;

internal static class FileTransport
{
    // ResponseHeadersRead avoids loading a video when a URL intended for a manifest points at the movie.
    public static async Task<byte[]> SendAsync(HttpClient http, HttpRequestMessage request, int bytes, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
            .ConfigureAwait(false);
        ServiceException.Check(response);
        return await ReadBodyAsync(response, bytes, timeout.Token).ConfigureAwait(false);
    }

    public static async Task<(byte[] Data, Uri? Location)> ReadAsync(
        HttpClient http, FileResource resource, int bytes, CancellationToken ct)
    {
        if (Path.IsPathFullyQualified(resource.Address))
        {
            byte[] local = await Task.Run(async () =>
            {
                await using var file = new FileStream(LibraryPath.LocalRoot(resource.Address), FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete, 8192, FileOptions.Asynchronous | FileOptions.SequentialScan);
                return await ReadLimitedAsync(file, file.Length, bytes, ct).ConfigureAwait(false);
            }, ct).WaitAsync(ct).ConfigureAwait(false);
            return (local, null);
        }
        if (!Uri.TryCreate(resource.Address, UriKind.Absolute, out var uri) || !Endpoints.IsWeb(uri) ||
            uri.UserInfo != "")
            throw new ArgumentException("播放列表和资料文件仅支持本地路径或 HTTP(S) 地址。");

        Uri original = uri;
        bool sendHeaders = true;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        for (int hop = 0; hop < 6; hop++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            if (sendHeaders)
                foreach (var (key, value) in resource.Headers)
                    request.Headers.Add(key, value);
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                .ConfigureAwait(false);
            if (response.StatusCode is HttpStatusCode.Redirect or HttpStatusCode.MovedPermanently or
                HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect or HttpStatusCode.SeeOther)
            {
                if (!LibraryPath.TryWeb(uri, response.Headers.Location?.OriginalString, out var next))
                    throw new InvalidDataException("资料地址重定向无效。");
                SourceLinks.CheckRedirect(uri, next, original, resource.Headers);
                sendHeaders &= Endpoints.SameOrigin(uri, next);
                uri = next;
                continue;
            }
            ServiceException.Check(response);
            return (await ReadBodyAsync(response, bytes, timeout.Token).ConfigureAwait(false), uri);
        }
        throw new InvalidDataException("资料地址重定向次数过多。");
    }

    internal static async Task<byte[]> ReadBodyAsync(HttpResponseMessage response, int bytes, CancellationToken ct)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        return await ReadLimitedAsync(stream, response.Content.Headers.ContentLength, bytes, ct).ConfigureAwait(false);
    }

    private static async Task<byte[]> ReadLimitedAsync(Stream stream, long? size, int limit, CancellationToken ct)
    {
        if (size > limit) throw new InvalidDataException("目录或资料文件过大。");
        using var data = new MemoryStream((int)(size ?? 0));
        byte[] buffer = ArrayPool<byte>.Shared.Rent(32 * 1024);
        try
        {
            int count;
            while ((count = await stream.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
            {
                if (data.Length + count > limit) throw new InvalidDataException("目录或资料文件过大。");
                data.Write(buffer, 0, count);
            }
            return data.Capacity == data.Length ? data.GetBuffer() : data.ToArray();
        }
        finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
    }

    public static XmlReader Xml(byte[] data) => XmlReader.Create(new MemoryStream(data, writable: false),
        new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = data.Length + 1L,
            CloseInput = true,
            IgnoreComments = true
        });
}
