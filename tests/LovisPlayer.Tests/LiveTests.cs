using System.Net.Http.Headers;
using System.Text;
using LovisPlayer.Core;
using LovisPlayer.Playback;

namespace LovisPlayer.Tests;

// Explicit, user-provided account only. No fixture credentials, media payloads, titles or tokens in test output.
internal static class LiveTests
{
    public static async Task RunAsync(string address, bool playbackProbe = false)
    {
        if (!address.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) throw new ArgumentException("Use HTTPS.");
        using var http = Endpoints.Client();
        string deviceId = Guid.NewGuid().ToString("N");
        Console.WriteLine("Enter account, then password. Input is hidden.");
        var source = await EmbyClient.LoginAsync(http, address, ReadSecret(), ReadSecret(), deviceId);
        var client = new EmbyClient(http, source, deviceId);
        try
        {
            Console.WriteLine("Authenticated.");
            await client.VerifyServerAsync();
            var views = await client.ViewsAsync();
            Console.WriteLine($"Views: {views.Count}");
            var resume = await client.ResumeAsync();
            Console.WriteLine($"Resume: {resume.Items.Count}");
            var movies = await client.ItemsAsync(new(Types: "Movie", Limit: 8));
            Console.WriteLine($"Movie page: {movies.Items.Count}; total: {movies.TotalRecordCount}");
            if (movies.Items.FirstOrDefault() is { } movie)
            {
                await VerifyItemAsync(client, movie, playbackProbe);
                var results = await client.ItemsAsync(new(Search: movie.Name, Limit: 4));
                Console.WriteLine($"Search: {results.Items.Count}");
                var similar = await client.SimilarAsync(movie.Id);
                Console.WriteLine($"Similar: {similar.Items.Count}");
            }
            var shows = await client.ItemsAsync(new(Types: "Series", Limit: 6));
            Console.WriteLine($"Shows: {shows.Items.Count}; total: {shows.TotalRecordCount}");
            if (shows.Items.FirstOrDefault() is { } show)
            {
                var seasons = await client.SeasonsAsync(show.Id);
                var episodes = await client.EpisodesAsync(show.Id, seasons.Items.FirstOrDefault()?.Id);
                Console.WriteLine($"Seasons: {seasons.Items.Count}; episodes: {episodes.Items.Count}");
                if (episodes.Items.FirstOrDefault() is { } episode)
                    await VerifyItemAsync(client, episode);
            }
            var fav = await client.ItemsAsync(new(Filter: "IsFavorite", Limit: 6));
            Console.WriteLine($"Favorites: {fav.Items.Count}");
            var next = await client.NextUpAsync(null);
            Console.WriteLine($"Next up: {next.Items.Count}");
        }
        finally
        {
            await client.LogoutAsync();
            Console.WriteLine("Temporary session logged out.");
        }
    }

    private static async Task VerifyItemAsync(EmbyClient client, MediaItem summary, bool playbackProbe = false)
    {
        var item = await client.ItemAsync(summary.Id);
        var poster = EmbyClient.Artwork(item, ArtworkType.Poster, 300);
        if (poster != null)
        {
            byte[] data = await client.ImageAsync(poster);
            Console.WriteLine($"Poster: {data.Length:N0} bytes");
        }
        var playback = await client.PrepareAsync(item);
        Console.WriteLine($"PlaybackInfo: {item.Type}, {playback.Source.Container}, {item.Video?.Resolution}, {item.Video?.Hdr}; " +
                          $"transcode={playback.Transcoding}, streamUrl={playback.Source.DirectStreamUrl != null}, " +
                          $"tracks={playback.Source.MediaStreams?.Length}, subtitles={playback.Subtitles.Count}, chapters={item.Chapters?.Length}");
        if (!playbackProbe || playback.Transcoding) return;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var relay = new MediaRelay();
        string address = relay.Register(playback.Media, playback.Source.Container);
        using var http = Endpoints.Client();
        using (var request = new HttpRequestMessage(HttpMethod.Get, address))
        {
            request.Headers.Range = new RangeHeaderValue(0, 4095);
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            Console.WriteLine($"Read-only stream check: {(int)response.StatusCode}, range={response.Content.Headers.ContentRange != null}, {response.Content.Headers.ContentType?.MediaType}");
            ServiceException.Check(response);
            using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
            var bytes = new byte[4096];
            await stream.ReadExactlyAsync(bytes, timeout.Token);
        }
        await using var player = new MpvPlayer(0, new PlaybackOptions { BufferMb = 16, Mute = true });
        try
        {
            await player.LoadAsync(address, 0, timeout.Token);
            while (player.Snapshot.Position < .35)
            {
                if (relay.BytesSent > 64 * 1024 * 1024 || !player.Snapshot.Loaded)
                    throw new InvalidDataException("Stream probe incomplete.");
                await Task.Delay(40, timeout.Token);
            }
            await player.SetAsync("pause", "yes");
            var state = player.Snapshot;
            Console.WriteLine($"Decoded: {state.Diagnostics.Codec}, {state.Diagnostics.Resolution}, {state.Diagnostics.InputColor}; tracks={state.Tracks.Count}, seekable={state.Seekable}, bytes={relay.BytesSent:N0}.");
            await player.StopAsync();
        }
        finally
        {
            if (relay.LastError is int code) Console.WriteLine($"Upstream status: {code}");
        }
    }

    // Explicit opt-in. This probe only negotiates a single episode and checks byte
    // ranges. It never opens mpv, submits a progress report or persists a library.
    internal static async Task PreloadAsync(string address)
    {
        if (!address.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) throw new ArgumentException("Use HTTPS.");
        using var http = Endpoints.Client();
        string deviceId = Guid.NewGuid().ToString("N");
        Console.WriteLine("Enter account, then password. Input is hidden.");
        var source = await EmbyClient.LoginAsync(http, address, ReadSecret(), ReadSecret(), deviceId);
        var client = new EmbyClient(http, source, deviceId);
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(70));
            var ct = timeout.Token;
            await client.VerifyServerAsync(ct);
            var shows = await client.ItemsAsync(new(Types: "Series", Limit: 3), ct);
            MediaItem? sample = null;
            foreach (var series in shows.Items)
            {
                var seasons = await client.SeasonsAsync(series.Id, ct);
                var first = seasons.Items.FirstOrDefault(s => s.IndexNumber > 0) ?? seasons.Items.FirstOrDefault();
                var episodes = await client.EpisodesAsync(series.Id, first?.Id, ct);
                sample = episodes.Items.Where(e => e.IsEpisode && e.SeriesId == series.Id).Skip(1).FirstOrDefault();
                if (sample != null) break;
            }
            if (sample == null) throw new InvalidDataException();
            var item = await client.ItemAsync(sample.Id, ct);
            var version = item.MediaSources?.FirstOrDefault(s => !string.IsNullOrWhiteSpace(s?.Id));
            var audio = EmbyTracks.For(item, version, "Audio").Where(EmbyTracks.Selectable).ToArray();
            var subs = EmbyTracks.For(item, version, "Subtitle").Where(EmbyTracks.Selectable).ToArray();
            Console.WriteLine($"Episode detail: versions={item.MediaSources?.Length ?? 0}, audio={audio.Length}, subtitles={subs.Length}.");
            var tracks = new StreamSelection(audio.FirstOrDefault()?.Index, subs.FirstOrDefault()?.Index ?? StreamSelection.SubtitlesOff);
            var ticket = await client.PrepareAsync(item, version?.Id, MediaVersionPreference.ServerOrder, ct, tracks);
            if (ticket.Transcoding || version != null && ticket.Source.Id != version.Id) throw new NotSupportedException();
            Console.WriteLine($"Original version accepted, negotiated audio={EmbyTracks.For(item, ticket.Source, "Audio").Length}, " +
                $"subtitles={EmbyTracks.For(item, ticket.Source, "Subtitle").Length}.");
            await using var relay = new MediaRelay();
            string url = relay.Register(ticket.Media, ticket.Source.Container);
            const int budget = 1024 * 1024;
            long read = await relay.PreloadAsync(url, budget, ct: ct);
            if (read != budget) throw new InvalidDataException();
            using var viewer = new HttpClient(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false });
            async Task SliceAsync(int start, int count)
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.Range = new RangeHeaderValue(start, start + count - 1);
                using var result = await viewer.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
                if (result.StatusCode != System.Net.HttpStatusCode.PartialContent ||
                    result.Content.Headers.ContentLength != count || result.Content.Headers.ContentRange?.From != start)
                    throw new InvalidDataException();
                using var content = await result.Content.ReadAsStreamAsync(ct);
                await content.ReadExactlyAsync(new byte[count], ct);
            }
            await SliceAsync(0, 4096);
            if (relay.MediaBytesReceived != 0) throw new InvalidDataException();
            await SliceAsync(budget - 8192, 16384);
            if (relay.MediaBytesReceived != 8192) throw new InvalidDataException();
            Console.WriteLine("PASS  Live Emby original stream, cached 1 MiB prefix and 8 KiB continuation. No play reports.");
        }
        finally
        {
            await client.LogoutAsync();
            Console.WriteLine("Temporary session logged out.");
        }
    }

    internal static string ReadSecret()
    {
        StringBuilder result = new();
        for (; ; )
        {
            var key = Console.ReadKey(true);
            if (key.Key == ConsoleKey.Enter) return result.ToString();
            if (key.Key == ConsoleKey.Backspace && result.Length > 0) result.Length--;
            else if (!char.IsControl(key.KeyChar)) result.Append(key.KeyChar);
        }
    }
}
