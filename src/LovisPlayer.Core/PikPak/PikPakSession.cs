using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text.Json;

namespace LovisPlayer.Core;

public sealed partial class FileLibrary
{
    private readonly ConditionalWeakTable<LibrarySource, PikPakSession> _drives = new();

    private PikPakSession Drive(LibrarySource source) =>
        _drives.GetValue(source, s => new PikPakSession(_http, s, credentialsChanged));

    // Build a candidate first. The UI verifies its root before replacing any saved account.
    public async Task<LibrarySource> ConnectPikPakAsync(Action<Uri> openBrowser, string name,
        IReadOnlyList<LibrarySource> knownSources, CancellationToken ct = default)
    {
        var grant = await PikPakOAuth.ConnectAsync(_http, openBrowser, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        var known = grant.Subject == null ? null :
            knownSources.FirstOrDefault(s => s.Kind == SourceKind.PikPak && s.UserId == grant.Subject);
        var source = new LibrarySource
        {
            Kind = SourceKind.PikPak,
            Address = "https://pikpak.ai/",
            Name = string.IsNullOrWhiteSpace(name) ? known?.Name ?? "PikPak" : name.Trim(),
            Key = known?.Key ?? Guid.NewGuid().ToString("N"),
            PlaybackThreads = known?.PlaybackThreads ?? 1,
            UserId = grant.Subject ?? "",
            Secret = grant.Refresh
        };
        _drives.Add(source, new PikPakSession(_http, source, credentialsChanged, grant));
        return source;
    }

    public Task DisconnectPikPakAsync(LibrarySource source, bool revoke, CancellationToken ct = default)
    {
        if (source.Kind != SourceKind.PikPak) throw new ArgumentException("请选择 PikPak 媒体源。");
        string refresh = Drive(source).Disconnect();
        return revoke ? PikPakOAuth.RevokeAsync(_http, refresh, ct) : Task.CompletedTask;
    }
}

/// <summary>One rotating refresh token per source, shared by directory, artwork, video and subtitle requests.</summary>
internal sealed partial class PikPakSession(HttpClient http, LibrarySource source, Func<LibrarySource, Task>? save,
    PikPakGrant? initial = null)
{
    private const string Api = "https://pikpak.ai/api/v1/";
    private readonly Lock _gate = new();
    private readonly CancellationTokenSource _stop = new();
    private PikPakGrant? _current = initial;
    private Task<PikPakGrant>? _refresh;
    private bool _disconnected;

    public string Disconnect()
    {
        string token;
        lock (_gate)
        {
            _disconnected = true;
            _current = null;
            _refresh = null;
            token = source.Secret;
            source.Secret = "";
        }
        _stop.Cancel();
        return token;
    }

    private Task<PikPakGrant> GrantAsync(PikPakGrant? rejected, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (_disconnected || string.IsNullOrEmpty(source.Secret)) throw PikPakOAuth.Expired();
            if (_current != null && _current != rejected && _current.RenewAt > DateTimeOffset.UtcNow)
                return Task.FromResult(_current);

            // Readers can leave independently. A seek or a cancelled page must not throw away an
            // in-flight rotation: the old refresh token may already be invalid at the issuer.
            if (_refresh == null || _refresh.IsCompleted) _refresh = RotateAsync(source.Secret);
            return _refresh.WaitAsync(ct);
        }
    }

    private async Task<PikPakGrant> RotateAsync(string refresh)
    {
        PikPakGrant next;
        try
        {
            next = await PikPakOAuth.RefreshAsync(http, refresh, _stop.Token).ConfigureAwait(false);
            // A refresh rotates credentials for this session, without a new account selection.
            if (next.Subject != null && source.UserId.Length > 0 && next.Subject != source.UserId)
                throw PikPakOAuth.Expired();
        }
        catch (ServiceException error) when (error.Status == HttpStatusCode.Unauthorized)
        {
            lock (_gate)
            {
                _current = null;
                source.Secret = "";
            }
            if (save != null) await save(source).ConfigureAwait(false);
            throw;
        }
        lock (_gate)
        {
            if (_disconnected) throw PikPakOAuth.Expired();
            source.Secret = next.Refresh;
            _current = next;
        }
        if (save != null) await save(source).ConfigureAwait(false);
        return next;
    }

    private async Task<JsonDocument> GetAsync(string relative, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct, _stop.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(45));
        PikPakGrant? rejected = null;
        while (true)
        {
            var grant = await GrantAsync(rejected, timeout.Token).ConfigureAwait(false);
            using var request = new HttpRequestMessage(HttpMethod.Get, Api + relative);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", grant.Access);
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                .ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.Unauthorized && rejected == null)
            {
                rejected = grant;
                continue;
            }
            if (!response.IsSuccessStatusCode)
            {
                string message = response.StatusCode switch
                {
                    HttpStatusCode.Unauthorized => throw PikPakOAuth.Expired(),
                    HttpStatusCode.Forbidden => "PikPak 文件接口拒绝访问（HTTP 403），请确认应用已获准接入，并已授权「查看与下载您的文件」。",
                    HttpStatusCode.NotFound => "PikPak 找不到文件或目录，请刷新后重试。",
                    HttpStatusCode.Conflict => "PikPak 文件暂不可播放，请确认云端任务已完成后重试。",
                    HttpStatusCode.TooManyRequests => "PikPak 请求过于频繁或流量受限，请稍后再试。",
                    _ => $"PikPak 暂时无法处理请求（HTTP {(int)response.StatusCode}）。"
                };
                throw new ServiceException(message, response.StatusCode);
            }
            var bytes = await FileTransport.ReadBodyAsync(response, 16 * 1024 * 1024, timeout.Token).ConfigureAwait(false);
            return JsonDocument.Parse(bytes);
        }
    }

    // No API headers on signed CDN requests. Do not follow links that echo credentials.
    private Uri? ContentUri(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Any(char.IsControl) || value.Contains('\\') ||
            !Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
            uri.Host.Length == 0 || uri.UserInfo != "" || uri.IsLoopback || uri.Fragment.Length > 0) return null;
        lock (_gate)
        {
            if (_disconnected || _current == null || SourceLinks.ContainsToken(uri, _current.Access) ||
                SourceLinks.ContainsToken(uri, _current.Refresh)) return null;
        }
        return uri;
    }
}
