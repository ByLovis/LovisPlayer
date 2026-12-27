using System.Globalization;

namespace LovisPlayer.Core;

public static class DanmakuLoader
{
    public static Uri BuildUri(string template, MediaItem item)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(template);
        template = template.Trim();
        const string invalid = "弹幕地址需使用 HTTP 或 HTTPS，占位符只能写在路径或查询参数中。";
        if (template.Length > 4096 || template.Contains('\\') || template.Contains('#') ||
            !Uri.TryCreate(template, UriKind.Absolute, out var origin) || !Endpoints.IsWeb(origin) ||
            origin.UserInfo.Length != 0) throw new ArgumentException(invalid);

        var url = template;
        Insert("{id}", item.Id);
        Insert("{seriesId}", item.SeriesId);
        Insert("{title}", item.Title);
        Insert("{season}", item.ParentIndexNumber?.ToString(CultureInfo.InvariantCulture));
        Insert("{episode}", item.IndexNumber?.ToString(CultureInfo.InvariantCulture));
        if (url.Contains('{') || url.Contains('}'))
            throw new ArgumentException("支持的弹幕占位符为 {id}、{seriesId}、{title}、{season} 和 {episode}。");
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || !Endpoints.SameOrigin(origin, uri))
            throw new ArgumentException(invalid);
        return ValidateAddress(uri);

        void Insert(string token, string? field)
        {
            if (!url.Contains(token, StringComparison.Ordinal)) return;
            field ??= "";
            if (field.Length > 1024) throw new InvalidDataException("弹幕地址的替换内容过长。");
            if (!DanmuQuery.CanSendTemplateField(field, token is "{id}" or "{seriesId}"))
                throw new InvalidDataException("出于隐私保护，无法将媒体链接或路径发送给弹幕源。");
            url = url.Replace(token, field is "." or ".." ? "" : Uri.EscapeDataString(field), StringComparison.Ordinal);
            if (url.Length > 8192) throw new InvalidDataException("生成的弹幕地址过长。");
        }
    }

    public static async Task<IReadOnlyList<DanmakuComment>> DownloadAsync(HttpClient http, Uri uri, CancellationToken ct = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, ValidateAddress(uri));
        return await RequestAsync(http, request, DanmakuParser.MaxBytes, DanmakuParser.Parse, ct).ConfigureAwait(false);
    }

    internal static async Task<T> RequestAsync<T>(HttpClient http, HttpRequestMessage request, int limit,
        Func<byte[], int, CancellationToken, T> parse, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(45));
        var token = timeout.Token;
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        // Endpoints.Client has no cookies, automatic credentials or redirects. Do not reflect a service's error body.
        if (response.StatusCode is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden)
            throw new ServiceException("弹幕服务拒绝访问，请检查地址中的令牌。", response.StatusCode);
        ServiceException.Check(response);
        var size = response.Content.Headers.ContentLength ?? 0;
        if (size > limit) throw new InvalidDataException("弹幕服务响应过大。");
        await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        using var data = new MemoryStream((int)size);
        var chunk = new byte[64 * 1024];
        while (true)
        {
            int read = await stream.ReadAsync(chunk, token).ConfigureAwait(false);
            if (read == 0) break;
            if (data.Length + read > limit) throw new InvalidDataException("弹幕服务响应过大。");
            data.Write(chunk, 0, read);
        }
        return await Task.Run(() => parse(data.GetBuffer(), (int)data.Length, token), token).ConfigureAwait(false);
    }

    private static Uri ValidateAddress(Uri uri)
    {
        if (!Endpoints.IsWeb(uri) || uri.UserInfo.Length != 0)
            throw new ArgumentException("弹幕地址需要使用 HTTP 或 HTTPS，且不能包含登录信息。");
        return uri;
    }
}
