namespace LovisPlayer.Core;

// An ID belongs to exactly one service. Even identical IDs can refer to different
// shows on different servers. Keep the routing information separate from labels.
internal readonly record struct SourceItem<T>(int Index, T Item);

public sealed class DanmuChoice<T>
{
    internal SourceItem<T>[] Entries { get; }
    internal DanmuChoice(SourceItem<T>[] entries) => Entries = entries;
    public T Item => Entries[0].Item;
    public string Origin => Entries.Length > 1 ? $"{Entries.Length} 个来源" : $"来源 {Entries[0].Index + 1}";
}

public sealed record DanmuResults<T>(IReadOnlyList<DanmuChoice<T>> Items, int Failed);

public sealed record DanmuTrack(DanmuEpisode? Episode, IReadOnlyList<DanmakuComment> Comments,
    int Sources, int Failed, bool Limited)
{
    public string Label => Format.Join(Episode?.Label, Sources > 1 ? $"已聚合 {Sources} 个来源" : null,
        Failed > 0 ? $"{Failed} 个来源不可用" : null, Limited ? "已达 15 万条上限" : null);
}

/// <summary>One immutable selection of services per search dialog or playback request.</summary>
public sealed class DanmuSources
{
    private const int Concurrency = 4;
    private readonly DanmuApi[] _services;
    public int Count => _services.Length;

    public DanmuSources(HttpClient http, IEnumerable<string> addresses)
    {
        _services = DanmuApi.NormalizeAddresses(addresses).Select(s => new DanmuApi(http, s)).ToArray();
        if (Count == 0) throw new ArgumentException("请先添加弹幕服务。");
    }

    private SourceItem<T>[] All<T>(T item) =>
        Enumerable.Range(0, Count).Select(i => new SourceItem<T>(i, item)).ToArray();

    public Task<DanmuResults<DanmuProgram>> SearchAsync(string keyword, CancellationToken ct = default, int? source = null)
    {
        DanmuQuery.Validate(keyword);
        if (source < 0 || source >= Count) throw new ArgumentOutOfRangeException(nameof(source));
        SourceItem<string>[] requests = source.HasValue ? [new(source.Value, keyword)] : All(keyword);
        return ListAsync(requests, (api, word, token) => api.SearchAsync(word, token), program => program.Id,
            (_, program) => (program.Info.Name, program.Info.Year, program.Season ?? program.Info.Season,
                program.Description, program.Episodes,
                program.Info.Invalid || program.Season != null && program.Info.Season != null &&
                program.Season != program.Info.Season ? program.Title : ""), ct);
    }

    public Task<DanmuResults<DanmuEpisode>> EpisodesAsync(DanmuChoice<DanmuProgram> show, CancellationToken ct = default) =>
        ListAsync(show.Entries, (api, item, token) => api.EpisodesAsync(item, token), episode => episode.Id,
            EpisodeKey, ct);

    private readonly record struct Edition(string Name, int? Year, int? Season, int? Number,
        string ExplicitTitle, bool Movie, int? IsolatedSource);

    private static Edition EpisodeKey(int source, DanmuEpisode episode)
    {
        // A generic search result can open a different season (or even a
        // different show) on each service. Check the detail and the chapter.
        var show = episode.Series ?? DanmuTitle.Parse(episode.Title, service: true);
        var chapter = episode.Info;
        int? season = show.Season ?? episode.Season ?? chapter.Season;
        int? number = show.Episode ?? episode.Number ?? chapter.Episode;
        bool conflict = show.Name.Length == 0 || chapter.Invalid ||
            episode.Season != null && episode.Season != season || chapter.Season != null && chapter.Season != season ||
            episode.Number != null && episode.Number != number || chapter.Episode != null && chapter.Episode != number ||
            chapter.Year != null && show.Year != null && chapter.Year != show.Year ||
            (chapter.Season != null || chapter.Episode != null) && chapter.Name.Length > 0 &&
                !DanmuTitle.SameName(chapter.Name, show.Name);
        return new(show.Name, show.Year ?? chapter.Year, season, number, number == null ? episode.EpisodeTitle : "",
            episode.Movie, conflict ? source : null);
    }

    private async Task<DanmuResults<T>> ListAsync<TRequest, T, TKey>(SourceItem<TRequest>[] requests,
        Func<DanmuApi, TRequest, CancellationToken, Task<IReadOnlyList<T>>> fetch, Func<T, long> id,
        Func<int, T, TKey> key, CancellationToken ct) where TKey : notnull
    {
        var responses = await GatherAsync(requests, fetch, list => list.Count > 0, ct).ConfigureAwait(false);
        // Interleave rank 1 from each service, then rank 2, etc., so a long
        // catalog cannot push every other service off the first page.
        var rows = responses.Items.SelectMany(source => source.Item.DistinctBy(id)
            .Select((value, rank) => (rank, entry: new SourceItem<T>(source.Index, value))));
        var result = new List<DanmuChoice<T>>();
        foreach (var group in rows.OrderBy(x => x.rank).GroupBy(x => key(x.entry.Index, x.entry.Item), x => x.entry))
        {
            ct.ThrowIfCancellationRequested();
            var entries = group.ToArray();
            // Multiple editions on the same service need an explicit selection.
            if (entries.Length > 1 && entries.DistinctBy(e => e.Index).Count() != entries.Length)
                foreach (var item in entries) result.Add(new([item]));
            else result.Add(new(entries));
        }
        return new(result, responses.Failed);
    }

    public async Task<DanmuTrack> MatchAsync(DanmuQuery query, CancellationToken ct = default)
    {
        DanmuQuery.Validate(query.MatchName);
        var responses = await GatherAsync(All(query), async (api, target, token) =>
        {
            var episode = await api.MatchAsync(target, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (episode == null) return new Loaded(null, []);
            var data = await api.CommentsAsync(episode, token).ConfigureAwait(false);
            return new Loaded(episode, data);
        }, item => item.Comments.Count > 0, ct).ConfigureAwait(false);
        return Combine(responses, query, ct);
    }

    public async Task<DanmuTrack> CommentsAsync(DanmuChoice<DanmuEpisode> choice, CancellationToken ct = default)
    {
        var responses = await GatherAsync(choice.Entries, async (api, episode, token) =>
            new Loaded(episode, await api.CommentsAsync(episode, token).ConfigureAwait(false)),
            item => item.Comments.Count > 0, ct).ConfigureAwait(false);
        return Combine(responses, null, ct);
    }

    private sealed record Loaded(DanmuEpisode? Episode, IReadOnlyList<DanmakuComment> Comments);
    private sealed record Batch<T>(SourceItem<T>[] Items, int Failed);

    private async Task<Batch<T>> GatherAsync<TRequest, T>(SourceItem<TRequest>[] requests,
        Func<DanmuApi, TRequest, CancellationToken, Task<T>> fetch, Func<T, bool> useful, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var remaining = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        using var slots = new SemaphoreSlim(Concurrency);
        bool multiple = requests.Length > 1;
        if (multiple) deadline.CancelAfter(TimeSpan.FromSeconds(20));
        int ready = 0;
        async Task<(SourceItem<T> Value, Exception? Error)> RunAsync(SourceItem<TRequest> request)
        {
            try
            {
                await slots.WaitAsync(remaining.Token).ConfigureAwait(false);
                try
                {
                    // A blocked first wave must leave time for the queued mirrors.
                    using var wave = requests.Length > Concurrency
                        ? CancellationTokenSource.CreateLinkedTokenSource(remaining.Token) : null;
                    wave?.CancelAfter(TimeSpan.FromSeconds(10));
                    var token = wave?.Token ?? remaining.Token;
                    var result = await fetch(_services[request.Index], request.Item, token).ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                    // Once a usable result is available a stalled mirror should
                    // not keep the picker or playback waiting for a full timeout.
                    if (multiple && useful(result) && Interlocked.Exchange(ref ready, 1) == 0)
                        remaining.CancelAfter(TimeSpan.FromSeconds(4));
                    return (new(request.Index, result), null);
                }
                finally { slots.Release(); }
            }
            catch (Exception ex) when (ex is OperationCanceledException or TimeoutException or HttpRequestException
                or ServiceException or IOException or InvalidDataException or ArgumentException
                or System.Text.Json.JsonException or System.Xml.XmlException)
            {
                return (default, ex);
            }
        }

        var outcomes = await Task.WhenAll(requests.Select(RunAsync)).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        var values = outcomes.Where(o => o.Error == null).Select(o => o.Value).ToArray();
        if (values.Length == 0) throw outcomes[0].Error!;
        return new(values, outcomes.Length - values.Length);
    }

    private static DanmuTrack Combine(Batch<Loaded> response, DanmuQuery? query, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var tracks = response.Items.Select(item => item.Item).Where(t => t.Comments.Count > 0).ToArray();
        if (tracks.Length == 0)
            return new(response.Items.Select(x => x.Item.Episode).FirstOrDefault(e => e != null), [], 0, response.Failed, false);

        if (query != null && tracks.Length > 1)
        {
            // A single unnumbered match on a server may be a different movie
            // or a remake. Prefer the requested title/year and never mix cuts.
            var wanted = DanmuTitle.Parse(query.MatchName, service: true);
            var choices = tracks.Select(track => (track, show: DanmuTitle.Parse(track.Episode!.Title, service: true))).ToArray();
            var anchor = choices.OrderByDescending(item => DanmuTitle.SameName(query.Title, item.show.Name))
                .ThenByDescending(item => item.show.Year == wanted.Year).First();
            tracks = choices.Where(item => item.track == anchor.track ||
                DanmuTitle.SameName(item.show.Name, anchor.show.Name) && item.show.Year == anchor.show.Year)
                .Select(item => item.track).ToArray();
        }
        if (tracks.Length == 1) return new(tracks[0].Episode, tracks[0].Comments, 1, response.Failed, false);

        // The parser already time-sorts each response. A bounded k-way merge
        // avoids allocating and sorting a combined multi-million-entry array.
        var queue = new PriorityQueue<(int Source, int Position), (double Time, int Source)>();
        void Enqueue(int index, int position)
        {
            var list = tracks[index].Comments;
            if (position < list.Count) queue.Enqueue((index, position), (list[position].Seconds, index));
        }
        for (int i = 0; i < tracks.Length; i++) Enqueue(i, 0);
        var comments = new List<DanmakuComment>(Math.Min(DanmakuParser.MaxComments, tracks.Sum(t => t.Comments.Count)));
        var seen = new Dictionary<(string Text, DanmakuMode Mode), (double Time, int Source)>();
        while (comments.Count < DanmakuParser.MaxComments && queue.TryDequeue(out var next, out _))
        {
            ct.ThrowIfCancellationRequested();
            var comment = tracks[next.Source].Comments[next.Position];
            Enqueue(next.Source, next.Position + 1);
            var key = (comment.Text, comment.Mode);
            // Ignore mirror duplicates with minor timestamp or colour differences.
            // Preserve repeated reactions from the same original timeline.
            if (seen.TryGetValue(key, out var last) && last.Source != next.Source &&
                comment.Seconds - last.Time <= .25) continue;
            seen[key] = (comment.Seconds, next.Source);
            comments.Add(comment);
        }
        return new(tracks[0].Episode, comments.ToArray(), tracks.Length, response.Failed, queue.Count != 0);
    }
}
