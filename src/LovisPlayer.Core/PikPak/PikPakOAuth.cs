using System.Buffers.Text;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace LovisPlayer.Core;

// Do not use a record here: its generated ToString would include the bearer and refresh tokens.
internal sealed class PikPakGrant(string? subject, string access, string refresh, DateTimeOffset renewAt)
{
    public string? Subject { get; } = subject;
    public string Access { get; } = access;
    public string Refresh { get; } = refresh;
    public DateTimeOffset RenewAt { get; } = renewAt;
}

internal static class PikPakOAuth
{
    // Public desktop client. Pin production endpoints from user.mypikpak.com/.well-known/openid-configuration.
    private const string ClientId = "3044fba7-959a-4ad8-a5f7-73db1d36be18";
    private const string Authorization = "https://mypikpak.com/drive/auth-center";
    private const string Issuer = "https://user.mypikpak.com";
    private const string TokenUrl = Issuer + "/v1/auth/token";

    public static async Task<PikPakGrant> ConnectAsync(HttpClient http, Action<Uri> launch, CancellationToken ct)
    {
        string verifier = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
        string challenge = Base64Url.EncodeToString(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        string state = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
        var url = new Uri(Authorization + "?" + Endpoints.Query(
            ("client_id", ClientId), ("response_type", "code"), ("redirect_uri", PikPakCallback.Redirect),
            ("scope", "openid files:read"), ("state", state), ("code_challenge", challenge), ("code_challenge_method", "S256")));
        var code = await PikPakCallback.ReceiveAsync(url, state, launch, ct).ConfigureAwait(false);
        return await ExchangeAsync(http, new()
        {
            ["grant_type"] = "authorization_code",
            ["redirect_uri"] = PikPakCallback.Redirect,
            ["code"] = code,
            ["code_verifier"] = verifier
        }, ct).ConfigureAwait(false);
    }

    public static Task<PikPakGrant> RefreshAsync(HttpClient http, string refresh, CancellationToken ct) =>
        ExchangeAsync(http, new() { ["grant_type"] = "refresh_token", ["refresh_token"] = refresh }, ct);

    public static async Task RevokeAsync(HttpClient http, string refresh, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(refresh)) return;
        using var request = new HttpRequestMessage(HttpMethod.Post, Issuer + "/v1/auth/revoke")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["client_id"] = ClientId,
                ["token"] = refresh,
                ["token_type_hint"] = "refresh_token"
            })
        };
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        ServiceException.Check(response);
    }

    public static ServiceException Expired() =>
        new("PikPak 授权已失效，请在「媒体源」中重新授权。", HttpStatusCode.Unauthorized);

    private static async Task<PikPakGrant> ExchangeAsync(HttpClient http, Dictionary<string, string> fields, CancellationToken ct)
    {
        fields["client_id"] = ClientId;
        using var request = new HttpRequestMessage(HttpMethod.Post, TokenUrl) { Content = new FormUrlEncodedContent(fields) };
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(25));
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
            .ConfigureAwait(false);
        var data = await FileTransport.ReadBodyAsync(response, 128 * 1024, timeout.Token).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            string? error = null;
            try
            {
                using var problem = JsonDocument.Parse(data);
                error = Text(problem.RootElement, "error");
            }
            catch (JsonException) { }
            if (error == "invalid_client")
                throw new ServiceException("PikPak 客户端未获批准，请检查应用注册状态。");
            if (error == "invalid_scope")
                throw new ServiceException("PikPak 未授予文件读取权限，请检查应用的授权范围。");
            if (error == "invalid_grant" || response.StatusCode == HttpStatusCode.Unauthorized)
                throw fields.ContainsKey("refresh_token") ? Expired() : new ServiceException("授权码已失效，请重新连接 PikPak。");
            if (response.StatusCode == HttpStatusCode.TooManyRequests) ServiceException.Check(response);
            throw new ServiceException($"PikPak 授权未成功（HTTP {(int)response.StatusCode}），请稍后重试。");
        }
        using var json = JsonDocument.Parse(data);
        var result = json.RootElement;
        var access = Text(result, "access_token");
        var refresh = Text(result, "refresh_token");
        if (string.IsNullOrWhiteSpace(access) || string.IsNullOrWhiteSpace(refresh) ||
            access.Any(char.IsWhiteSpace) || access.Any(char.IsControl) || refresh.Any(char.IsControl) ||
            Text(result, "token_type") is { } type && !type.Equals("Bearer", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("PikPak 没有返回有效的登录凭据。");
        // Access tokens are opaque to the desktop client. Only the file API can decide whether
        // it accepts one. Account IDs are optional and only used for matching local histories.
        var subject = Identifier(result, "sub") ?? Identifier(result, "user_id");
        if (subject == null && fields["grant_type"] == "authorization_code")
            subject = await UserInfoAsync(http, access, ct).ConfigureAwait(false);
        int lifetime = result.TryGetProperty("expires_in", out var expires) &&
            int.TryParse(expires.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out int seconds)
            && seconds > 0 ? Math.Min(seconds, 86400) : 3600;
        return new(subject, access, refresh, DateTimeOffset.UtcNow.AddSeconds(lifetime - Math.Min(90, lifetime / 5)));
    }

    // The issuer's advertised UserInfo endpoint accepts the access token. Do not request
    // the separate account scope or use names, e-mail addresses or file owners as identity.
    private static async Task<string?> UserInfoAsync(HttpClient http, string access, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        using var request = new HttpRequestMessage(HttpMethod.Get, Issuer + "/v1/user/me");
        request.Headers.Authorization = new("Bearer", access);
        try
        {
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                .ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return null;
            var bytes = await FileTransport.ReadBodyAsync(response, 128 * 1024, timeout.Token).ConfigureAwait(false);
            using var profile = JsonDocument.Parse(bytes);
            var root = profile.RootElement;
            return Identifier(root, "sub") ?? Identifier(root, "user_id") ?? Identifier(root, "id");
        }
        catch (Exception e) when (!ct.IsCancellationRequested &&
            e is HttpRequestException or IOException or InvalidDataException or JsonException or OperationCanceledException)
        {
            // A file-only grant can work without profile information. Never merge it into a previous source.
            return null;
        }
    }

    private static string? Identifier(JsonElement obj, string name)
    {
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(name, out var field)) return null;
        string? value = field.ValueKind switch
        {
            JsonValueKind.String => field.GetString(),
            JsonValueKind.Number => field.GetRawText(),
            _ => null
        };
        if (string.IsNullOrWhiteSpace(value) || value.Length > 512 || value.Any(char.IsControl) ||
            field.ValueKind == JsonValueKind.Number && !value.All(char.IsAsciiDigit)) return null;
        return value;
    }

    internal static string? Text(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var field) &&
        field.ValueKind == JsonValueKind.String ? field.GetString() : null;
}
