using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using LovisPlayer.Core;
using LovisPlayer.Playback;
using LovisPlayer.Testing;
using static LovisPlayer.Testing.PikPakFixture;

namespace LovisPlayer.Tests;

internal static class PikPakTests
{
    public static async Task RunAsync(byte[] video)
    {
        using var fixture = new PikPakFixture(video);
        using var http = new HttpClient(fixture);
        int saves = 0;
        var files = new FileLibrary(http, _ => { Interlocked.Increment(ref saves); return Task.CompletedTask; });
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(35));
        var ct = limit.Token;
        using var browser = new HttpClient(new SocketsHttpHandler { UseProxy = false });
        using (var cancel = new CancellationTokenSource())
        {
            var pending = files.ConnectPikPakAsync(fixture.Browser, "", [], cancel.Token);
            Check(fixture.State != null, "listener did not start");
            cancel.Cancel();
            await ExpectAsync<OperationCanceledException>(() => pending);
        }

        var denied = files.ConnectPikPakAsync(fixture.Browser, "", [], ct);
        if (denied.IsFaulted) await denied;
        await fixture.CallbackAsync(denied: true);
        await ExpectAsync<ServiceException>(() => denied);
        Check(fixture.Connections == 0, "declined login sent to token endpoint");

        await VerifyIdentityAsync(video, ct);

        var connecting = files.ConnectPikPakAsync(fixture.Browser, " 海岸线 ", [], ct);
        if (connecting.IsFaulted) await connecting;
        var second = await ExpectAsync<ServiceException>(() => files.ConnectPikPakAsync(fixture.Browser, "", [], ct));
        Check(second.Message.Contains("17896"), "competing listener should not open another browser");
        foreach (string suffix in new[] { "?state=old&code=secret", $"?state={fixture.State}&state=duplicate&code=other",
                     "/other?state=" + fixture.State + "&code=wrong" })
        {
            using var reply = await browser.GetAsync(Callback + suffix, ct);
            Check(reply.StatusCode == HttpStatusCode.BadRequest && !connecting.IsCompleted, "invalid callback accepted");
        }
        using (var invalid = new HttpRequestMessage(HttpMethod.Get, Callback + "?state=" + fixture.State + "&code=wrong"))
        {
            invalid.Headers.Host = "unrelated.invalid";
            using var response = await browser.SendAsync(invalid, ct);
            Check(response.StatusCode == HttpStatusCode.BadRequest && !connecting.IsCompleted, "untrusted Host accepted");
        }
        await fixture.CallbackAsync();
        var drive = await connecting;
        Check(drive.Kind == SourceKind.PikPak && drive.UserId == Subject && drive.Name == "海岸线" &&
            drive.Secret == FirstRefresh && fixture.Connections == 1 && fixture.UserInfoReads == 1, "incorrect account");
        string stored = JsonSerializer.Serialize(drive);
        Check(!stored.Contains("fixture.") && !stored.Contains("sig=") && !stored.Contains("private@"), "stored ephemeral credentials or profile");
        var folder = (await files.BrowseAsync(drive, ct: ct)).Single();
        var items = await files.BrowseAsync(drive, folder.Path, ct);
        Check(folder.IsFolder && folder.Name == FolderName && fixture.RootReads == 1 && fixture.LinkReads == 0 &&
            FileLibrary.DisplayPath(drive, folder.Path) == "/" + FolderName, "root or eager video links");
        var entry = items[0];
        Check(items.Count == 5 && items.Skip(3).All(i => i.IsImage && !i.IsPlayable && !i.IsVideo) &&
            items.Take(3).All(i => i.IsPlayable && i.IsVideo) &&
            entry.Title == VideoName && items[1].Name == "海岸 S01E03" &&
            entry.Size == 5987654321L && entry.Modified?.Day == 1 && entry.IsPlayable &&
            FileLibrary.Parent(entry.Path) == folder.Path && !entry.Path.Contains("sig="), "paging, order or stable keys");
        Check(entry.Subtitles.Count == 1 && entry.PosterPath != null && entry.Name == VideoName + ".mp4", "sidecars across pages");
        Check(items.Single(i => i.Name == PictureName).Poster?.Contains("photo-thumb") == true &&
            (await files.PikPakThumbnailAsync(drive, items[1].Path, ct))?.Address == "https://cdn.invalid/fresh?sig=two" &&
            fixture.ProbeLinks == 0 && fixture.PictureReads == 0, "thumbnail metadata, filtering or premature reads");
        var sub = await files.ResolveAsync(drive, entry.Subtitles[0], ct);
        Check(sub.Address.EndsWith("/subs") && sub.Headers.Count == 0, "subtitle target");
        var poster = await files.ReadFileAsync(await files.ResolveAsync(drive, entry.PosterPath!, ct), 128, ct);
        Check(poster.Length == 3, "poster by id");
        await ExpectAsync<InvalidDataException>(() => files.ResolveAsync(drive, "https://external.invalid/movie.mp4", ct));
        await ExpectAsync<InvalidDataException>(() => files.ResolveAsync(drive, "/..:name", ct));

        fixture.RepeatCursor = true;
        await ExpectAsync<InvalidDataException>(() => files.BrowseAsync(drive, folder.Path, ct));
        fixture.RepeatCursor = false;
        fixture.RejectAccess = true;
        fixture.HoldRefresh = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using (var cancel = new CancellationTokenSource())
        {
            var first = files.BrowseAsync(drive, ct: cancel.Token);
            var others = Enumerable.Range(0, 8).Select(_ => files.BrowseAsync(drive, ct: ct)).ToArray();
            Check(fixture.Refreshes == 1, "a simultaneous refresh used the old token");
            cancel.Cancel();
            await ExpectAsync<OperationCanceledException>(() => first);
            fixture.HoldRefresh.SetResult();
            await Task.WhenAll(others);
        }
        Check(drive.Secret == SecondRefresh && saves == 1 && fixture.Refreshes == 1, "rotation or cancelled reader");
        await VerifyPreviewAsync(files, drive, items[2], http, fixture, ct);
        var resource = await files.ResolveAsync(drive, entry.Path, ct);
        Check(resource.RequiresRelay && resource.Headers.Count == 0 && resource.Address.Contains("/invalid?sig="), "original content preference");
        await using (var relay = new MediaRelay(http))
        {
            string local = relay.RegisterFile(resource, "mp4");
            Check(new Uri(local).IsLoopback && !local.Contains("sig="), "signed URL exposed to the decoder");
            async Task CheckRange(int offset)
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, local);
                request.Headers.Range = new RangeHeaderValue(offset, offset + 47);
                using var reply = await browser.SendAsync(request, ct);
                var body = await reply.Content.ReadAsByteArrayAsync(ct);
                Check(reply.StatusCode == HttpStatusCode.PartialContent && reply.Content.Headers.ContentRange?.From == offset &&
                    body.SequenceEqual(video.Skip(offset).Take(48)), "renewal lost Range or bytes");
            }
            await Task.WhenAll(CheckRange(7), CheckRange(43), CheckRange(983));
            Check(fixture.LinkReads == 2 && fixture.FailedCdnReads > 0 && relay.LastError == null, "CDN renewal did not coalesce");

            await using var player = new MpvPlayer(0, new() { BufferMb = 16, Mute = true });
            await player.LoadAsync(local).WaitAsync(ct);
            while (!player.Snapshot.Started) await Task.Delay(20, ct);
            int before = fixture.ResumedReads;
            await player.CommandAsync("seek", "14.5", "absolute+exact");
            while (player.Snapshot.Position < 14.4 || player.Snapshot.Seeking) await Task.Delay(20, ct);
            Check(player.Snapshot.Seekable && fixture.ResumedReads > before && relay.MediaBytesReceived > 0, "libmpv seek not served");
            await player.StopAsync();

            fixture.DenyContent = true;
            int links = fixture.LinkReads;
            using var failure = await browser.GetAsync(local, ct);
            Check(failure.StatusCode == HttpStatusCode.Forbidden && fixture.LinkReads == links + 1, "CDN denial retry loop");
            fixture.DenyContent = false;
        }

        fixture.CustomLinks = """{"links":[{"kind":"media","media_id":"only","url":"https://cdn.invalid/video.m3u8"}]}""";
        var media = await files.ResolveAsync(drive, entry.Path, ct);
        Check(media.Address.EndsWith("video.m3u8"), "transcode fallback");
        await using (var relay = new MediaRelay(http))
        {
            string local = relay.RegisterFile(media, "mp4");
            fixture.CustomLinks = """
                {"links":[{"kind":"content","url":"https://cdn.invalid/renewed"},
                          {"kind":"media","media_id":"other","url":"https://cdn.invalid/renewed"}]}
                """;
            using var changed = await browser.GetAsync(local, ct);
            Check(changed.StatusCode == HttpStatusCode.BadGateway, "range retry switched renditions");
            fixture.CustomLinks = """{"links":[{"kind":"media","media_id":"only","url":"https://cdn.invalid/renewed"}]}""";
            Check((await browser.GetByteArrayAsync(local, ct)).SequenceEqual(new byte[] { 9, 8, 7 }), "renewal lost the original rendition");
            fixture.CustomLinks = """{"links":[{"kind":"media","url":"https://cdn.invalid/ambiguous"}]}""";
            string unnamed = relay.RegisterFile(await files.ResolveAsync(drive, entry.Path, ct), "mp4");
            fixture.CustomLinks = """{"links":[{"kind":"media","url":"https://cdn.invalid/renewed"}]}""";
            using var ambiguous = await browser.GetAsync(unnamed, ct);
            Check(ambiguous.StatusCode == HttpStatusCode.BadGateway, "range retry spliced unlabelled renditions");
        }
        fixture.CustomLinks = """{"file_id":"different-file","links":[{"kind":"content","url":"https://cdn.invalid/wrong"}]}""";
        await ExpectAsync<InvalidDataException>(() => files.ResolveAsync(drive, entry.Path, ct));
        foreach (var bad in new[] { "http://cdn.invalid/path", "https://localhost/path", "https://user:pass@cdn.invalid/file",
                     "https://cdn.invalid/?auth=ACCESS_FIXTURE", "https://cdn.invalid/?x=" + Uri.EscapeDataString(drive.Secret) })
        {
            fixture.CustomLinks = $$"""{"links":[{"kind":"content","url":"{{bad}}"}]}""";
            await ExpectAsync<InvalidDataException>(() => files.ResolveAsync(drive, entry.Path, ct));
        }
        fixture.CustomLinks = null;
        foreach (var status in new[] { HttpStatusCode.Forbidden, HttpStatusCode.NotFound, HttpStatusCode.Conflict, HttpStatusCode.TooManyRequests })
        {
            fixture.ApiError = status;
            var deniedFile = await ExpectAsync<ServiceException>(() => files.ResolveAsync(drive, entry.Path, ct));
            Check(deniedFile.Status == status && !deniedFile.Message.Contains("private-text") && fixture.Refreshes == 1,
                "service error leakage or retry");
        }
        fixture.ApiError = null;
        // A new library gets no bearer from disk. The saved refresh token and the opaque file ID suffice.
        var restored = JsonSerializer.Deserialize<LibrarySource>(JsonSerializer.Serialize(drive))!;
        var reopened = new FileLibrary(http);
        Check((await reopened.ResolveAsync(restored, entry.Path, ct)).Address.Contains("/original") &&
            fixture.Refreshes == 2 && restored.Secret == fixture.Refresh, "cold start failed");
        await reopened.DisconnectPikPakAsync(restored, true, ct);
        Check(restored.Secret == "" && fixture.Revokes == 1, "local removal/revocation");
        fixture.Refresh = drive.Secret;
        fixture.RejectAccess = fixture.RejectRefresh = true;
        var expired = await ExpectAsync<ServiceException>(() => files.BrowseAsync(drive, ct: ct));
        Check(expired.Unauthorized && drive.Secret == "" && saves == 2 && !expired.Message.Contains("private-text"), "invalid grant");
        await ExpectAsync<ServiceException>(() => files.BrowseAsync(drive, ct: ct));
        Check(fixture.Refreshes == 3, "retried a revoked refresh token");
        Console.WriteLine("PASS  PikPak OAuth callback, PKCE, token rotation, paged files, sidecars, signed Range renewal, libmpv seek and revocation.");
    }

    private static async Task VerifyIdentityAsync(byte[] video, CancellationToken ct)
    {
        using var server = new PikPakFixture(video) { OpaqueAccess = true, InvalidClient = true };
        using var http = new HttpClient(server);
        var files = new FileLibrary(http);
        async Task<LibrarySource> Connect(params LibrarySource[] known)
        {
            var pending = files.ConnectPikPakAsync(server.Browser, "", known, ct);
            if (pending.IsFaulted) await pending;
            await server.CallbackAsync();
            return await pending;
        }

        var rejected = await ExpectAsync<ServiceException>(() => Connect());
        Check(server.UserInfoReads == 0 && server.RootReads == 0 && !rejected.Message.Contains("private-text"),
            "accepted an invalid client or showed a raw authorization error");
        server.InvalidClient = false;
        server.TokenSubject = 12345678901234567890UL;
        var numeric = await Connect();
        Check(numeric.UserId == "12345678901234567890" && server.UserInfoReads == 0, "numeric account ID lost precision");
        server.TokenSubject = null;
        server.UserInfoJson = """{"sub":"12345678901234567890"}""";
        var same = await Connect(numeric);
        Check(same.Key == numeric.Key && server.UserInfoReads == 1, "stable account was not matched");

        server.UserInfoStatus = HttpStatusCode.Forbidden;
        var first = await Connect(numeric);
        Check(first.UserId.Length == 0 && first.Key != numeric.Key && (await files.BrowseAsync(first, ct: ct)).Count == 1,
            "unavailable userinfo blocked a valid file grant");
        server.RejectAccess = true;
        Check((await files.BrowseAsync(first, ct: ct)).Count == 1 && server.Refreshes == 1 && server.UserInfoReads == 2,
            "refresh required a new identity");
        server.UserInfoStatus = HttpStatusCode.OK;
        server.UserInfoJson = """{"email":"private@fixture.invalid","name":"same name"}""";
        var other = await Connect(first, numeric);
        Check(other.Key != first.Key && other.Key != numeric.Key && other.UserId.Length == 0,
            "merged accounts without a stable identifier");
        server.ApiError = HttpStatusCode.Forbidden;
        var error = await ExpectAsync<ServiceException>(() => files.BrowseAsync(other, ct: ct));
        Check(error.Status == HttpStatusCode.Forbidden && !error.Message.Contains("private-text"), "file admission was not enforced");
    }

    private static async Task VerifyPreviewAsync(FileLibrary files, LibrarySource source, LibraryEntry entry,
        HttpClient http, PikPakFixture server, CancellationToken ct)
    {
        var target = await files.ResolveAsync(source, entry.Path, ct);
        var budget = new VideoPreviewBudget();
        var input = await PreviewInput.OpenAsync(http, target, budget, ct);
        var preview = await PreviewFrame.ReadAsync(input, 480, ct);
        Check(input.Length > VideoPreviewBudget.Limit && preview.Width is > 0 and <= 480 && preview.Height is > 0 and <= 480 &&
            preview.Bgr32.Length == preview.Width * preview.Height * 4 && preview.Bgr32.Any(b => b != 0),
            "libmpv thumbnail extraction");
        int read = server.ProbeBytes;
        Check(read is > 0 and <= VideoPreviewBudget.Limit && (await input.ReadAsync(12, ct)).Count != 0 &&
            server.ProbeBytes == read, "duplicate preview range");

        // A fresh reader of the same revision must share the remainder, including a cancelled request.
        server.ProbeBytes = 0;
        budget = new();
        using (var scroll = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            server.HoldProbe = new(TaskCreationOptions.RunContinuationsAsynchronously);
            int before = server.ProbeRequests;
            var cancelled = PreviewInput.OpenAsync(http, target, budget, scroll.Token);
            Check(server.ProbeRequests == before + 1, "missing pending preview");
            scroll.Cancel();
            await ExpectAsync<OperationCanceledException>(() => cancelled);
            server.HoldProbe = null;
        }
        int reserved = VideoPreviewBudget.Limit - budget.Remaining;
        Check(reserved > 0, "abandoned request lost its reservation");
        input = await PreviewInput.OpenAsync(http, target, budget, ct);
        await input.ReadAsync(input.Length - 300000, ct);
        for (int block = 1; budget.Remaining != 0; block++) await input.ReadAsync(block * 1024 * 1024, ct);
        int requests = server.ProbeRequests;
        await ExpectAsync<EndOfStreamException>(() => input.ReadAsync(12 * 1024 * 1024, ct).AsTask());
        await ExpectAsync<EndOfStreamException>(() => PreviewInput.OpenAsync(http, target, budget, ct));
        Check(server.ProbeBytes + reserved == VideoPreviewBudget.Limit && requests == server.ProbeRequests,
            "aggregate video budget exceeded on seek or reload");

        server.IgnoreRange = true;
        await ExpectAsync<InvalidDataException>(() => PreviewInput.OpenAsync(http, target, new(), ct));
        server.IgnoreRange = false;
        server.WrongRange = true;
        await ExpectAsync<InvalidDataException>(() => PreviewInput.OpenAsync(http, target, new(), ct));
        server.WrongRange = false;
        requests = server.ProbeRequests;
        foreach (string bad in new[] { "https://cdn.invalid/manifest.m3u8", "https://127.0.0.1/media", "http://cdn.invalid/file" })
            await ExpectAsync<InvalidDataException>(() => PreviewInput.OpenAsync(http, new(bad), new(), ct));
        Check(requests == server.ProbeRequests, "unsafe preview opened");
        using var video = new MemoryStream();
        video.Write("YUV4MPEG2 W32 H16 F24:1 Ip A1:1 C420jpeg\n"u8);
        var pixels = new byte[32 * 16 * 3 / 2];
        pixels.AsSpan().Fill(128);
        for (int i = 0; i < 120; i++)
        {
            pixels.AsSpan(0, 512).Fill(i < 6 ? (byte)16 : (byte)176);
            video.Write("FRAME\n"u8);
            video.Write(pixels);
        }
        var faded = await PreviewFrame.ReadAsync(new(video.ToArray()), 480, ct);
        Check(faded is { Width: 32, Height: 16 } && faded.Bgr32[0] > 90, "black opening or enlarged thumbnail");
        Console.WriteLine($"PASS  PikPak preview decoded from {read:N0} bytes, seek and scroll budget, range refusal and cancellation.");
    }

    private static async Task<T> ExpectAsync<T>(Func<Task> action) where T : Exception
    {
        try { await action(); }
        catch (T error) { return error; }
        throw new InvalidOperationException($"PikPak: expected {typeof(T).Name}");
    }
}
