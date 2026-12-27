namespace LovisPlayer.Desktop.Controls;

/// <summary>Only a deliberate click starts a search. Results are paged and no artwork or upstream URLs are fetched.</summary>
internal sealed class DanmuPicker
{
    private const int PageSize = 7;
    private readonly Sheet _dialog;
    private readonly DanmuSources _api;
    private readonly TextBox _keyword;
    private readonly TextBlock _status = Txt("", 13, "Muted", wrap: true);
    private readonly Button _stop;
    private readonly StackPanel _results = new();
    private readonly CancellationToken _itemLife;
    private readonly DanmuQuery? _current;
    private DanmuQuery? _target;
    private CancellationTokenSource? _pending;
    private DanmuResults<DanmuProgram> _programs = new([], 0);
    private int? _source;
    private int _programPage;

    public DanmuTrack? Selection { get; private set; }

    public DanmuPicker(Window owner, DanmuSources api, string title, DanmuQuery? current, CancellationToken itemLife)
    {
        _api = api;
        _itemLife = itemLife;
        _current = current;
        _dialog = new Sheet(owner, "搜索弹幕", 560);
        _keyword = Field(title, "片名或剧名");
        _keyword.MaxLength = 256;
        _keyword.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter || e.IsRepeat) return;
            e.Handled = true;
            Search();
        };
        void Reset()
        {
            _pending?.Cancel();
            _programs = new([], 0);
            _results.Children.Clear();
            Status("按 Enter 搜索作品，再选择对应的剧集或影片。");
        }
        _keyword.TextChanged += (_, _) => Reset();
        var search = Btn("搜索", Search, "Primary", Glyph.Search);
        _stop = Symbol(Glyph.Close, "停止请求", () => _pending?.Cancel());
        _stop.Visibility = Visibility.Collapsed;
        var actions = Row(search.Space(left: 10));
        if (_api.Count > 1)
        {
            var sources = Choices(["全部来源", .. Enumerable.Range(1, _api.Count).Select(i => $"来源 {i}")], 0, index =>
            {
                _source = index == 0 ? null : index - 1;
                Reset();
            }, 116);
            System.Windows.Automation.AutomationProperties.SetName(sources, "搜索来源");
            actions.Children.Insert(0, sources.Space(left: 10));
        }
        _dialog.Body.Children.Add(Sides(_keyword, actions).Space(top: 10));
        _dialog.Body.Children.Add(Sides(_status, _stop).Space(top: 12, bottom: 8));
        _dialog.Body.Children.Add(_results);
        Status(current?.HasEpisode == true ? $"当前为第 {current.Season} 季第 {current.Episode} 集，搜索后优先显示对应季。" :
            "仅将搜索框中的片名或剧名发送给已配置的 danmu_api。");
        _dialog.Loaded += (_, _) => { _keyword.Focus(); _keyword.SelectAll(); };
    }

    public bool? ShowDialog() => _dialog.ShowDialog();

    private void Status(string text, bool error = false)
    {
        _status.Foreground = ColorOf(error ? "Danger" : "Muted");
        _status.Text = text;
    }

    private void Search()
    {
        var keyword = _keyword.Text.Trim();
        if (keyword.Length == 0) { Status("请输入片名或剧名。", true); return; }
        _ = RequestAsync("正在搜索…", async ct =>
        {
            var target = DanmuQuery.ForSearch(keyword, _current);
            var programs = await _api.SearchAsync(target.Title, ct, _source);
            ct.ThrowIfCancellationRequested();
            _target = target;
            _programs = target.Season.HasValue
                ? programs with { Items = programs.Items.OrderByDescending(p => target.Matches(p.Item)).ToArray() }
                : programs;
            ShowPrograms(0);
        });
    }

    private string Origin<T>(DanmuChoice<T> choice) => _api.Count > 1 ? choice.Origin : "";

    private static string Availability(int failed) => failed > 0 ? $"{failed} 个来源不可用" : "";

    private void ShowPrograms(int page)
    {
        _programPage = page;
        _results.Children.Clear();
        int total = _programs.Items.Count;
        Status(Format.Join(total == 0 ? "没有找到作品，试试其他片名或剧名。" : $"找到 {total} 部作品，选择后查看剧集。",
            Availability(_programs.Failed)));
        foreach (var choice in _programs.Items.Skip(page * PageSize).Take(PageSize))
        {
            var program = choice.Item;
            string detail = Format.Join(Origin(choice), program.Description, program.Episodes is int count ? $"{count} 集" : null);
            AddResult(program.Title, detail, () => _ = RequestAsync("正在获取剧集…", async ct =>
            {
                var episodes = await _api.EpisodesAsync(choice, ct);
                ct.ThrowIfCancellationRequested();
                int start = 0;
                if (_target?.HasEpisode == true)
                    for (int i = 0; i < episodes.Items.Count; i++)
                        if (_target.Matches(episodes.Items[i].Item)) { start = i / PageSize; break; }
                ShowEpisodes(program, episodes, start);
            }), _target?.Matches(program) == true);
        }
        Pager(total, page, ShowPrograms);
    }

    private void ShowEpisodes(DanmuProgram program, DanmuResults<DanmuEpisode> episodes, int page)
    {
        _results.Children.Clear();
        Status(Format.Join(episodes.Items.Count == 0 ? "这部作品没有可用剧集，请返回尝试其他版本。" : $"{program.Title}  ·  选择一集加载弹幕",
            Availability(episodes.Failed)));
        var back = Btn("返回搜索结果", () => ShowPrograms(_programPage), "InlineAction", Glyph.Left);
        back.HorizontalAlignment = HorizontalAlignment.Left;
        _results.Children.Add(back.Space(bottom: 5));
        foreach (var choice in episodes.Items.Skip(page * PageSize).Take(PageSize))
        {
            var episode = choice.Item;
            string number = Format.Join(Origin(choice), episode.DisplayNumber is int n ? $"第 {n} 集" : "");
            string title = episode.EpisodeTitle.Length != 0 ? episode.EpisodeTitle : program.Title;
            if (_api.Count > 1 && episode.Title != program.Title)
                title = Format.Join(episode.Title, episode.EpisodeTitle);
            AddResult(title, number, () => _ = RequestAsync("正在下载弹幕…", async ct =>
            {
                var track = await _api.CommentsAsync(choice, ct);
                ct.ThrowIfCancellationRequested();
                if (track.Comments.Count == 0)
                {
                    Status(Format.Join("这集还没有弹幕，请试试其他版本。", Availability(track.Failed)));
                    return;
                }
                Selection = track;
                _dialog.DialogResult = true;
            }), _target?.Matches(episode) == true);
        }
        Pager(episodes.Items.Count, page, next => ShowEpisodes(program, episodes, next));
    }

    private void AddResult(string title, string detail, Action pick, bool highlight = false)
    {
        var button = Btn(Format.Join(title, detail), pick, "Quiet");
        button.ToolTip = Format.Join(title, detail);
        if (highlight) System.Windows.Automation.AutomationProperties.SetHelpText(button, "匹配当前季集");
        button.Padding = new(11, 10, 11, 10);
        button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        var name = Txt(title, 14, highlight ? "Accent" : "Text", highlight);
        var info = Txt(detail, 12, "Muted");
        info.MaxWidth = 148;
        button.Content = Sides(name, Row(info, Icon(Glyph.Right, 12, "Muted").Space(left: 10)).Space(left: 10));
        _results.Children.Add(button.Space(bottom: 3));
    }

    private void Pager(int count, int page, Action<int> navigate)
    {
        if (count <= PageSize) return;
        int pages = (count + PageSize - 1) / PageSize;
        var previous = Symbol(Glyph.Left, "上一页", () => navigate(page - 1));
        var next = Symbol(Glyph.Right, "下一页", () => navigate(page + 1));
        previous.IsEnabled = page > 0;
        next.IsEnabled = page + 1 < pages;
        var row = Row(previous, Txt($"{page + 1} / {pages}", 13, "Body").Space(14, 0, 14), next);
        row.HorizontalAlignment = HorizontalAlignment.Center;
        _results.Children.Add(row.Space(top: 6));
    }

    private async Task RequestAsync(string status, Func<CancellationToken, Task> run)
    {
        _pending?.Cancel();
        var lifetime = _dialog.Token;
        using var request = CancellationTokenSource.CreateLinkedTokenSource(lifetime, _itemLife);
        _pending = request;
        _results.IsEnabled = false;
        _stop.Visibility = Visibility.Visible;
        Status(status);
        try { await run(request.Token); }
        catch (Exception ex)
        {
            if (lifetime.IsCancellationRequested || _itemLife.IsCancellationRequested || _pending != request) return;
            if (request.IsCancellationRequested) Status("已取消。");
            else Status(DanmuApi.DescribeError(ex), true);
        }
        finally
        {
            if (_pending == request)
            {
                _pending = null;
                _results.IsEnabled = true;
                _stop.Visibility = Visibility.Collapsed;
            }
        }
    }
}
