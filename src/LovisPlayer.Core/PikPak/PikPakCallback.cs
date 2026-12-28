using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Web;

namespace LovisPlayer.Core;

/// <summary>One authorization, one local browser redirect. No URL reservation or administrator rights required.</summary>
internal static class PikPakCallback
{
    internal const string Redirect = "http://127.0.0.1:17896/callback";
    private static readonly Uri Target = new(Redirect);

    public static async Task<string> ReceiveAsync(Uri authorization, string state, Action<Uri> launch, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var listener = new TcpListener(IPAddress.Loopback, Target.Port);
        try
        {
            listener.ExclusiveAddressUse = true;
            listener.Start(8);
        }
        catch (SocketException)
        {
            throw new ServiceException($"无法监听本机端口 {Target.Port}。请关闭其他授权窗口或占用该端口的程序，再试一次。");
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(5));
        launch(authorization);
        try
        {
            while (true)
            {
                using var client = await listener.AcceptTcpClientAsync(timeout.Token).ConfigureAwait(false);
                using var read = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
                read.CancelAfter(TimeSpan.FromSeconds(3));
                try
                {
                    var stream = client.GetStream();
                    string? query = await ReadQueryAsync(stream, read.Token).ConfigureAwait(false);
                    var fields = HttpUtility.ParseQueryString(query ?? "");
                    if (query == null || fields.GetValues("state") is not [var received] || received != state)
                    {
                        // Ignore speculative sockets, favicon requests and stale tabs. Only our state can finish the flow.
                        await ReplyAsync(stream, 400, "请求无效，请返回 LovisPlayer 重新发起授权。", read.Token).ConfigureAwait(false);
                        continue;
                    }

                    bool denied = fields.GetValues("error") != null;
                    string? code = fields.GetValues("code") is [var value] ? value : null;
                    bool valid = !denied && !string.IsNullOrWhiteSpace(code) && !code.Any(char.IsControl);
                    try
                    {
                        await ReplyAsync(stream, 200, valid
                            ? "已收到授权，请返回 LovisPlayer 查看连接结果。可以关闭此窗口。"
                            : "未完成授权。可以关闭此窗口并返回 LovisPlayer。", read.Token).ConfigureAwait(false);
                    }
                    catch (Exception e) when (e is IOException or SocketException or OperationCanceledException)
                    {
                        // Closing the tab after sending a valid callback must not lose a one-time code.
                    }
                    ct.ThrowIfCancellationRequested();
                    if (!valid) throw new ServiceException(denied ? "未获得 PikPak 授权，请重新连接。" : "没有收到有效的授权码，请重试。");
                    return code!;
                }
                catch (Exception ex) when (ex is IOException or SocketException || ex is OperationCanceledException && !timeout.IsCancellationRequested)
                {
                    // A browser can preconnect and then drop an unused connection.
                }
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new ServiceException("等待 PikPak 授权超时，请重新连接。");
        }
    }

    private static async Task<string?> ReadQueryAsync(NetworkStream stream, CancellationToken ct)
    {
        var buffer = new byte[16 * 1024];
        int length = 0;
        while (length < buffer.Length)
        {
            int count = await stream.ReadAsync(buffer.AsMemory(length), ct).ConfigureAwait(false);
            if (count == 0) return null;
            length += count;
            int end = buffer.AsSpan(0, length).IndexOf("\r\n\r\n"u8);
            if (end < 0) continue;
            var lines = Encoding.ASCII.GetString(buffer, 0, end).Split("\r\n");
            if (lines[0].Split(' ') is not ["GET", var path, "HTTP/1.1" or "HTTP/1.0"] ||
                !path.StartsWith(Target.AbsolutePath + "?", StringComparison.Ordinal) || path.Contains('#')) return null;
            bool host = false;
            foreach (string line in lines.Skip(1))
            {
                int colon = line.IndexOf(':');
                if (colon <= 0) return null;
                if (!line[..colon].Equals("Host", StringComparison.OrdinalIgnoreCase)) continue;
                if (host || line[(colon + 1)..].Trim() != Target.Authority) return null;
                host = true;
            }
            return host ? path[(Target.AbsolutePath.Length + 1)..] : null;
        }
        return null;
    }

    private static ValueTask ReplyAsync(NetworkStream stream, int status, string message, CancellationToken ct)
    {
        // Never echo the request, error details, state or code into the page.
        string page = "<!doctype html><html lang=\"zh-CN\"><meta charset=utf-8><meta name=\"viewport\" content=\"width=device-width\">" +
            "<title>LovisPlayer</title><style>body{background:#10151e;color:white;font:18px/1.75 system-ui;" +
            "max-width:30em;margin:20vh auto;padding:24px}h1{color:#ff9872}</style>" +
            $"<h1>LovisPlayer</h1><p>{message}</p></html>";
        string headers = $"HTTP/1.1 {status} {(status == 200 ? "OK" : "Bad Request")}\r\n" +
            "Content-Type: text/html; charset=utf-8\r\nCache-Control: no-store\r\nReferrer-Policy: no-referrer\r\n" +
            "Content-Security-Policy: default-src 'none'; style-src 'unsafe-inline'; frame-ancestors 'none'\r\n" +
            $"Content-Length: {Encoding.UTF8.GetByteCount(page)}\r\nConnection: close\r\n\r\n";
        return stream.WriteAsync(Encoding.UTF8.GetBytes(headers + page), ct);
    }
}
