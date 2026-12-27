using System.Net;
using System.Net.Http.Headers;

namespace LovisPlayer.Core;

public static class Endpoints
{
    public static string ClientVersion { get; } = typeof(Endpoints).Assembly.GetName().Version!.ToString(3);

    public static Uri Normalize(string address, bool emby = false)
    {
        address = address.Trim();
        if (address.Length == 0) throw new ArgumentException("请输入服务器地址。");
        if (!address.Contains("://", StringComparison.Ordinal)) address = "https://" + address;
        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) || !IsWeb(uri) || uri.UserInfo != "")
            throw new ArgumentException("地址需要使用 HTTP 或 HTTPS，请将账号和密码分开填写。");
        var path = uri.AbsolutePath.TrimEnd('/');
        if (emby)
        {
            foreach (string suffix in new[] { "/web/index.html", "/web/home.html", "/web", "/emby" })
                if (path.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                    path = path[..^suffix.Length].TrimEnd('/');
            path += "/emby";
        }
        return new Uri(uri.GetLeftPart(UriPartial.Authority) + path + "/");
    }

    public static bool IsWeb(Uri uri) => uri.IsAbsoluteUri && uri.Scheme is "http" or "https";
    public static bool SameOrigin(Uri a, Uri b) => a.Scheme == b.Scheme && a.IdnHost == b.IdnHost && a.Port == b.Port;
    public static string Escape(string value) => Uri.EscapeDataString(value);
    public static string Query(params (string Key, string? Value)[] pairs) => string.Join("&",
        pairs.Where(p => !string.IsNullOrEmpty(p.Value)).Select(p => $"{Escape(p.Key)}={Escape(p.Value!)}"));

    public static Uri Relative(Uri root, string url)
    {
        var uri = new Uri(root, url);
        if (!IsWeb(uri) || uri.UserInfo != "" || !SameOrigin(root, uri))
            throw new InvalidDataException("媒体地址与服务器来源不匹配。");
        return uri;
    }

    public static HttpClient Client(TimeSpan? timeout = null)
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            AutomaticDecompression = DecompressionMethods.All,
            ConnectTimeout = TimeSpan.FromSeconds(12),
            MaxConnectionsPerServer = 12,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        };
        var client = new HttpClient(handler) { Timeout = timeout ?? TimeSpan.FromSeconds(25) };
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("LovisPlayer", ClientVersion));
        return client;
    }
}

public sealed class ServiceException(string message, HttpStatusCode? status = null) : Exception(message)
{
    public HttpStatusCode? Status { get; } = status;
    public bool Unauthorized => Status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden;

    public static void Check(HttpResponseMessage response)
    {
        if (response.IsSuccessStatusCode) return;
        var status = response.StatusCode;
        var hint = status switch
        {
            HttpStatusCode.Unauthorized => "账号或密码有误，或登录已过期，请重新登录。",
            HttpStatusCode.Forbidden => "服务器拒绝访问，请确认账号权限。",
            HttpStatusCode.NotFound => "找不到资源，请确认服务器地址和路径。",
            HttpStatusCode.TooManyRequests => "请求过于频繁，请稍后重试。",
            >= HttpStatusCode.MultipleChoices and < HttpStatusCode.BadRequest => "服务器要求重定向，请使用重定向后的完整地址。",
            _ => "服务器暂时无法处理请求，请稍后重试。"
        };
        throw new ServiceException($"{hint}  (HTTP {(int)status})", status);
    }

    public static string Describe(Exception error) => error switch
    {
        ServiceException or InvalidDataException or ArgumentException or NotSupportedException => error.Message,
        UnauthorizedAccessException => "没有访问权限，请检查文件权限或共享凭据。",
        FileNotFoundException or DirectoryNotFoundException => "找不到文件或目录，请检查路径。",
        HttpRequestException { HttpRequestError: HttpRequestError.SecureConnectionError } => "证书校验失败，请检查服务器证书和系统时间。",
        HttpRequestException => "无法连接服务器，请检查网络、端口和地址。",
        TaskCanceledException or TimeoutException => "连接超时，请稍后重试。",
        System.Text.Json.JsonException or System.Xml.XmlException => "返回的数据格式不正确，请确认地址和文件格式。",
        IOException => "文件读取或写入失败，请检查路径和访问权限。",
        _ => $"操作失败，请稍后重试。({error.GetType().Name})"
    };
}
