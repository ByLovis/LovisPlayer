using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace LovisPlayer.Core;

/// <summary>Explicit model discovery through the same non-redirecting client as translation.</summary>
public sealed class SubtitleModelCatalog(HttpClient http)
{
    public async Task<string[]> GetAsync(SubtitleTranslationOptions options, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        options.Validate();
        var chat = options.ChatEndpoint();
        // Preserve a gateway's version and path prefix. Never use a URL supplied by the response.
        var endpoint = new Uri(chat.AbsoluteUri[..^"/chat/completions".Length] + "/models");
        using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        string key = options.KeyFor(chat);
        if (key.Length > 0) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(12));
        var token = deadline.Token;
        try
        {
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token)
                .ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                string hint = response.StatusCode switch
                {
                    HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => "请检查密钥和模型列表的访问权限。",
                    HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed => "此接口未提供模型列表，可手动填写模型名称。",
                    HttpStatusCode.TooManyRequests => "获取模型过于频繁，请稍后重试。",
                    >= HttpStatusCode.MultipleChoices and < HttpStatusCode.BadRequest => "服务要求重定向，请填写最终接口地址。",
                    _ => "获取模型失败，可手动填写模型名称。"
                };
                throw new ServiceException(hint, response.StatusCode);
            }
            await response.Content.LoadIntoBufferAsync(2 * 1024 * 1024, token).ConfigureAwait(false);
            using var body = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            using var json = await JsonDocument.ParseAsync(body, cancellationToken: token).ConfigureAwait(false);
            var list = json.RootElement;
            if (list.ValueKind == JsonValueKind.Object && list.TryGetProperty("data", out var data)) list = data;
            if (list.ValueKind != JsonValueKind.Array) throw new JsonException();

            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in list.EnumerateArray())
            {
                token.ThrowIfCancellationRequested();
                var id = item.ValueKind == JsonValueKind.Object && item.TryGetProperty("id", out var value) ? value : item;
                if (id.ValueKind != JsonValueKind.String || id.GetString() is not { Length: > 0 and <= 160 } name ||
                    name.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) ||
                        char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format) ||
                    name == key || key.Length >= 8 && name.Contains(key, StringComparison.Ordinal)) continue;
                names.Add(name);
                if (names.Count == 2048) break;
            }
            if (names.Count == 0) throw new ServiceException("没有可用的模型名称，请手动填写。");
            return names.Order(StringComparer.OrdinalIgnoreCase).ToArray();
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new ServiceException("获取模型超时，请稍后重试或手动填写。");
        }
        catch (JsonException)
        {
            throw new ServiceException("无法识别模型列表，请手动填写。");
        }
        catch (HttpRequestException e) when (e.HttpRequestError == HttpRequestError.ConfigurationLimitExceeded)
        {
            throw new ServiceException("模型列表过大，请手动填写。");
        }
    }
}
