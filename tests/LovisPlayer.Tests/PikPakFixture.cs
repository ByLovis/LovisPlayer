using System.Buffers.Text;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Web;

namespace LovisPlayer.Testing;

/// <summary>Fake OAuth, Open API and CDN. The browser callback and the player relay use real loopback sockets.</summary>
internal sealed class PikPakFixture(byte[] video, byte[]? poster = null) : HttpMessageHandler
{
    public const string Callback = "http://127.0.0.1:17896/callback";
    private const string Client = "3044fba7-959a-4ad8-a5f7-73db1d36be18";
    private const string Code = "code+one&two==";
    private const string Cursor = "next+/#?& 字";
    private const string FolderId = "folder+#雪";
    public const string Subject = "offline-account";
    public const string FirstRefresh = "refresh-fixture-1+&";
    public const string SecondRefresh = "refresh-fixture-2+&";
    public const string FolderName = "纪录片 #1";
    public const string VideoName = "海岸 S01E02";
    public const string PictureName = "远山.png";
    public string? State { get; private set; }
    private string? _challenge;
    public int Connections, Refreshes, RootReads, LinkReads, Revokes, ResumedReads, FailedCdnReads, UserInfoReads;
    public int ProbeBytes, ProbeLinks, ProbeRequests, ProbeCancelled, StaleReads, RefreshedReads, PictureReads, PictureThumbs;
    public bool IgnoreRange { get; set; }
    public bool WrongRange { get; set; }
    public TaskCompletionSource? HoldProbe { get; set; }
    public bool RejectAccess { get; set; }
    public bool RejectRefresh { get; set; }
    public bool RepeatCursor { get; set; }
    public bool DenyContent { get; set; }
    public HttpStatusCode? ApiError { get; set; }
    public string? CustomLinks { get; set; }
    public bool OpaqueAccess { get; set; }
    public bool InvalidClient { get; set; }
    public string? UserInfoJson { get; set; }
    public HttpStatusCode UserInfoStatus { get; set; } = HttpStatusCode.OK;
    public object? TokenSubject { get; set; }
    public string User = Subject;
    public TaskCompletionSource? HoldRefresh { get; set; }
    public string Refresh = FirstRefresh;
    private string _access = "";

    public static void Check(bool condition, string reason)
    {
        if (!condition) throw new InvalidOperationException("PikPak: " + reason);
    }

    public void Browser(Uri url)
    {
        Check(url.GetLeftPart(UriPartial.Path) == "https://mypikpak.com/drive/auth-center", "unexpected authorization origin");
        var args = HttpUtility.ParseQueryString(url.Query);
        Check(args["client_id"] == Client && args["redirect_uri"] == Callback && args["response_type"] == "code" &&
            args["scope"] == "openid files:read" && args["code_challenge_method"] == "S256" &&
            args["client_secret"] == null && args["code_verifier"] == null, "unexpected authorization parameters");
        Check(args["state"] is { Length: >= 32 } && args["state"] != State &&
            args["code_challenge"] is { Length: 43 } && args["code_challenge"] != _challenge, "state/challenge reused");
        State = args["state"];
        _challenge = args["code_challenge"];
    }

    public async Task CallbackAsync(bool denied = false)
    {
        Check(State != null, "browser was not launched");
        using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(6) };
        string data = denied ? "error=access_denied" : "code=" + Uri.EscapeDataString(Code);
        using var response = await http.GetAsync(Callback + "?state=" + State + "&" + data);
        string text = await response.Content.ReadAsStringAsync();
        Check(response.StatusCode == HttpStatusCode.OK && response.Headers.CacheControl?.NoStore == true &&
            !text.Contains(State!) && !text.Contains(Code) && text.Contains("LovisPlayer"), "callback leaked data or was rejected");
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var uri = request.RequestUri!;
        Check(uri.Scheme == "https" && uri.UserInfo == "" && !uri.AbsoluteUri.Contains("refresh-fixture"), "insecure request");
        if (uri.Host == "user.mypikpak.com")
        {
            if (uri.AbsolutePath == "/v1/user/me")
            {
                Check(request.Method == HttpMethod.Get && uri.Query.Length == 0 &&
                    request.Headers.Authorization?.Scheme == "Bearer" && request.Headers.Authorization.Parameter == _access,
                    "unexpected userinfo request");
                Interlocked.Increment(ref UserInfoReads);
                return Json(UserInfoJson ?? JsonSerializer.Serialize(new { sub = User, email = "private@fixture.invalid" }), UserInfoStatus);
            }
            Check(request.Method == HttpMethod.Post && request.Headers.Authorization == null &&
                request.Content?.Headers.ContentType?.MediaType == "application/x-www-form-urlencoded", "token request method or credentials");
            var form = HttpUtility.ParseQueryString(await request.Content!.ReadAsStringAsync(ct));
            Check(form["client_id"] == Client && form["client_secret"] == null, "unexpected client identity");
            if (uri.AbsolutePath == "/v1/auth/revoke")
            {
                Check(form["token"] == Refresh && form["token_type_hint"] == "refresh_token", "revoked a stale token");
                Interlocked.Increment(ref Revokes);
                return Json("{}");
            }
            Check(uri.AbsolutePath == "/v1/auth/token", "unexpected token route");
            if (InvalidClient) return Json("""{"error":"invalid_client","error_description":"private-text"}""", HttpStatusCode.Unauthorized);
            if (form["grant_type"] == "authorization_code")
            {
                string verifier = form["code_verifier"]!;
                Check(form["code"] == Code && form["redirect_uri"] == Callback &&
                    Base64Url.EncodeToString(SHA256.HashData(Encoding.ASCII.GetBytes(verifier))) == _challenge,
                    "incorrect verifier or callback encoding");
                Interlocked.Increment(ref Connections);
                Refresh = FirstRefresh;
            }
            else
            {
                Check(form["grant_type"] == "refresh_token" && form["refresh_token"] == Refresh, "refresh token reuse");
                int n = Interlocked.Increment(ref Refreshes);
                if (HoldRefresh != null) await HoldRefresh.Task.WaitAsync(ct);
                if (RejectRefresh) return Json("""{"error":"invalid_grant","error_description":"private-text"}""", HttpStatusCode.BadRequest);
                Refresh = $"refresh-fixture-{n + 1}+&";
                RejectAccess = false;
            }
            // Neither the resource's audience nor the bearer format is a desktop login contract.
            var payload = Base64Url.EncodeToString(JsonSerializer.SerializeToUtf8Bytes(new { sub = User, aud = "https://pikpak.ai/api/v1" }));
            _access = OpaqueAccess ? $"opaque-token-{Connections}-{Refreshes}" : $"fixture.{payload}.v{Connections}-{Refreshes}";
            return Json(JsonSerializer.Serialize(new
            {
                access_token = _access,
                token_type = "Bearer",
                expires_in = 7200,
                refresh_token = Refresh,
                sub = TokenSubject
            }));
        }

        if (uri.Host == "cdn.invalid")
        {
            Check(request.Headers.Authorization == null, "bearer sent to CDN");
            if (uri.AbsolutePath == "/stale")
            {
                Interlocked.Increment(ref StaleReads);
                return new(HttpStatusCode.OK) { Content = new StringContent("<html>expired</html>") };
            }
            if (uri.AbsolutePath is "/fresh" or "/picture" or "/photo-thumb")
            {
                if (uri.AbsolutePath == "/fresh") Interlocked.Increment(ref RefreshedReads);
                if (uri.AbsolutePath == "/picture") Interlocked.Increment(ref PictureReads);
                if (uri.AbsolutePath == "/photo-thumb") Interlocked.Increment(ref PictureThumbs);
                return new(HttpStatusCode.OK) { Content = new ByteArrayContent(poster ?? [1, 2, 3]) };
            }
            if (uri.AbsolutePath == "/subs") return new(HttpStatusCode.OK)
            {
                Content = new StringContent("1\n00:00:00,010 --> 00:00:09,800\n海岸字幕\n\n")
            };
            if (uri.AbsolutePath == "/poster") return new(HttpStatusCode.OK) { Content = new ByteArrayContent(poster ?? [1, 2, 3]) };
            if (uri.AbsolutePath is "/invalid" or "/video.m3u8" or "/ambiguous" || DenyContent)
            {
                Interlocked.Increment(ref FailedCdnReads);
                return new(HttpStatusCode.Forbidden);
            }
            if (uri.AbsolutePath == "/renewed") return new(HttpStatusCode.OK) { Content = new ByteArrayContent([9, 8, 7]) };
            bool probe = uri.AbsolutePath == "/probe";
            Check((probe || uri.AbsolutePath == "/original") && uri.Query == "?sig=abc%2Bdef", "wrong rendition or mangled signature");
            var range = request.Headers.Range?.Ranges.Single();
            int first = (int)(range?.From ?? 0);
            int last = (int)Math.Min(video.Length - 1, range?.To ?? long.MaxValue);
            if (first > last) return new(HttpStatusCode.RequestedRangeNotSatisfiable);
            if (probe)
            {
                Check(range?.From != null && range.To != null && range.To - range.From < 2 * 1024 * 1024,
                    "unbounded thumbnail request");
                Interlocked.Increment(ref ProbeRequests);
                if (HoldProbe != null)
                {
                    try { await HoldProbe.Task.WaitAsync(ct); }
                    catch (OperationCanceledException) { Interlocked.Increment(ref ProbeCancelled); throw; }
                }
                if (IgnoreRange) return new(HttpStatusCode.OK) { Content = new ByteArrayContent(video) };
                Interlocked.Add(ref ProbeBytes, last - first + 1);
            }
            else if (first > 0) Interlocked.Increment(ref ResumedReads);
            var reply = new HttpResponseMessage(range == null ? HttpStatusCode.OK : HttpStatusCode.PartialContent)
            {
                Content = new ByteArrayContent(video, first, last - first + 1)
            };
            if (range != null) reply.Content.Headers.ContentRange =
                new ContentRangeHeaderValue(probe && WrongRange ? first + 1 : first, last, video.Length);
            reply.Headers.AcceptRanges.Add("bytes");
            return reply;
        }

        Check(uri.Host == "pikpak.ai" && request.Method == HttpMethod.Get &&
            request.Headers.Authorization?.Scheme == "Bearer" && request.Headers.Authorization.Parameter != null, "unexpected API request");
        if (RejectAccess || request.Headers.Authorization!.Parameter != _access) return new(HttpStatusCode.Unauthorized);
        if (ApiError is { } status) return Json("""{"message":"private-text"}""", status);
        if (uri.AbsolutePath == "/api/v1/files")
        {
            var query = HttpUtility.ParseQueryString(uri.Query);
            Check(query["trashed"] == "false" && query["limit"] == "500", "list filters");
            if (query["parent_id"] == null)
            {
                Interlocked.Increment(ref RootReads);
                return Json(JsonSerializer.Serialize(new { items = new[] { new { id = FolderId, name = FolderName, kind = "drive#folder" } } }));
            }
            Check(query["parent_id"] == FolderId, "file name used instead of encoded parent id");
            if (query["page_token"] == null || RepeatCursor)
                return Json(JsonSerializer.Serialize(new
                {
                    items = new[]
                    {
                        new { kind = "drive#file", id = "episode10", name = "海岸 S01E10.mkv" },
                        new { kind = "drive#file", id = "subtitle", name = VideoName + ".zh-Hans.srt" },
                        new { kind = "drive#file", id = "image", name = VideoName + "-poster.jpg" }
                    },
                    next_page_token = Cursor
                }));
            Check(query["page_token"] == Cursor, "opaque cursor changed");
            return Json("""
                {"items":[
                  {"kind":"drive#file","name":"海岸 S01E02.mp4","id":"episode02","size":"5987654321","modified_time":"2026-12-01T10:00:00Z"},
                  {"kind":"drive#file","name":"海岸 S01E02.mp4","id":"episode02"},
                  {"kind":"drive#file","name":"海岸 S01E03","id":"opaque","mime_type":"video/mp4","thumbnail_link":"https://cdn.invalid/stale"},
                  {"kind":"drive#file","name":"远山.png","id":"photo","mime_type":"image/png","size":"1955843",
                    "thumbnail_link":"//cdn.invalid/photo-thumb?sig=one"},
                  {"kind":"drive#file","name":"拒绝.svg","id":"svg","mime_type":"image/svg+xml"},
                  {"kind":"drive#file","name":"../other.mp4","id":"bad"},
                  {"kind":"drive#file","name":"外部.strm","id":"external"},
                  {"kind":"drive#file","name":"播放列表.m3u8","id":"manifest"},
                  {"kind":"drive#file","name":"回收站.mp4","id":"trash","trashed":true},
                  {"kind":"drive#file","name":"文件.txt","id":"unrelated"}
                ]}
                """);
        }
        if (uri.AbsolutePath == "/api/v1/files/subtitle/links")
            return Json("""{"links":[{"kind":"content","url":"https://cdn.invalid/subs"}]}""");
        if (uri.AbsolutePath == "/api/v1/files/image/links")
            return Json("""{"links":[{"kind":"content","url":"https://cdn.invalid/poster"}]}""");
        if (uri.AbsolutePath == "/api/v1/files/photo/links")
            return Json("""{"links":[{"kind":"content","url":"https://cdn.invalid/picture?sig=abc"}]}""");
        if (uri.AbsolutePath == "/api/v1/files/episode10/links")
        {
            Interlocked.Increment(ref ProbeLinks);
            return Json("""{"links":[{"kind":"content","url":"https://cdn.invalid/probe?sig=abc%2Bdef"}]}""");
        }
        if (uri.Query == "?usage=BASE")
        {
            if (uri.AbsolutePath == "/api/v1/files/opaque")
                return Json("""{"id":"opaque","medias":[{"thumbnail_link":"https://cdn.invalid/fresh?sig=two"}]}""");
            if (uri.AbsolutePath == "/api/v1/files/episode10") return Json("""{"id":"episode10"}""");
            if (uri.AbsolutePath == "/api/v1/files/image") return Json("""{"id":"image"}""");
        }
        Check(uri.AbsolutePath == "/api/v1/files/episode02/links", "unexpected file lookup");
        int count = Interlocked.Increment(ref LinkReads);
        if (CustomLinks != null) return Json(CustomLinks.Replace("ACCESS_FIXTURE", _access));
        string path = count == 1 ? "invalid" : "original";
        return Json($$"""
            {"file_id":"episode02","links":[{"kind":"app","url":"https://cdn.invalid/app"},
              {"kind":"media","media_id":"low","url":"https://cdn.invalid/transcode"},
              {"kind":"content","url":"https://cdn.invalid/{{path}}?sig=abc%2Bdef"}]}
            """);
    }

    private static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
}
