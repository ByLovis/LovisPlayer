using System.Windows.Automation;

namespace LovisPlayer.Desktop;

internal sealed partial class PlayerWindow
{
    private CancellationTokenSource? _commentRequest;
    private TextBlock? _commentHint;
    private Button? _cancelMatch;
    private string _commentSource = "", _commentStatus = "";
    private bool _searchingComments;

    private bool HasApi => !string.IsNullOrWhiteSpace(Comments.ApiAddress) || Comments.AdditionalApiAddresses.Length > 0;
    private bool HasTemplate => !HasApi && Comments.UseUrlTemplate && !string.IsNullOrWhiteSpace(Comments.UrlTemplate);
    private bool CanRematch => (HasApi && _session?.CommentQuery(Comments.AllowFileNames) != null) ||
        (HasTemplate && _session is { Item.Source.Kind: SourceKind.Emby, Media: not null });

    private void ResetComments()
    {
        CancelMatch();
        _commentSource = "";
        _commentHint = null;
        _cancelMatch = null;
        _ui.Danmaku.Clear();
    }

    private void CancelMatch()
    {
        var previous = _commentRequest;
        _commentRequest = null;
        previous?.Cancel();
        _commentStatus = "";
        RefreshCommentStatus();
    }

    private void ToggleComments() => SetCommentVisibility(!Comments.Enabled);

    private void SetCommentVisibility(bool enabled)
    {
        if (enabled == Comments.Enabled) return;
        Comments.Enabled = enabled;
        if (_commentToggle != null) _commentToggle.IsChecked = Comments.Enabled;
        _ui.Danmaku.ApplyOptions(Comments);
        if (!Comments.Enabled) CancelMatch();
        else if (_ui.Danmaku.Count == 0 && !_loading && _session != null && _itemLife != null)
            _ = LoadCommentsAsync(_session, _itemLife.Token);
        RefreshCommentStatus();
        Message(!Comments.Enabled ? "已关闭弹幕" : !HasApi && !HasTemplate ?
            "已开启弹幕，请在弹幕菜单配置 danmu_api" : "已开启弹幕");
    }

    private void CommentOptions()
    {
        _commentToggle = ToggleSetting("显示弹幕", Comments.Enabled, SetCommentVisibility);
        ToggleSetting("自动匹配", Comments.AutoLoad, enabled =>
        {
            if (enabled == Comments.AutoLoad) return;
            Comments.AutoLoad = enabled;
            if (!enabled) CancelMatch();
            else if (!_loading && _session != null && _itemLife != null)
                _ = LoadCommentsAsync(_session, _itemLife.Token);
            RefreshCommentStatus();
        });
        _commentHint = Txt("", 12.5, "Muted", wrap: true);
        Add(_commentHint.Space(top: 6, bottom: 9));
        _cancelMatch = Option("停止匹配", false, CancelMatch, Glyph.Close);
        RefreshCommentStatus();
        if (!HasApi) Option("配置 danmu_api", false, () => ConfigureComments(), Glyph.Settings);
        Option("搜索弹幕", false, SearchComments, Glyph.Search);
        if (CanRematch)
            Option("重新匹配", false, () =>
            {
                if (_loading || _session == null || _itemLife == null) return;
                _ = LoadCommentsAsync(_session, _itemLife.Token, manual: true);
            }, Glyph.Refresh);
        if (HasApi) Option("danmu_api 与屏蔽词", false, () => ConfigureComments(), Glyph.Settings);
        Caption("位置与样式");
        void Repaint() => _ui.Danmaku.ApplyOptions(Comments);
        Adjust("垂直位置", 0, 100, Math.Round(Comments.Position * 100), 1, "%", n => { Comments.Position = n / 100; Repaint(); });
        Hint("从顶部到底部移动整块弹幕区域，50% 居中。");
        Adjust("显示区域", 10, 85, Math.Round(Comments.Area * 100), 5, "%", n => { Comments.Area = n / 100; Repaint(); });
        Adjust("不透明度", 10, 100, Math.Round(Comments.Opacity * 100), 1, "%", n => { Comments.Opacity = n / 100; Repaint(); });
        Adjust("字号", 12, 58, Comments.Size, 1, "px", n => { Comments.Size = n; Repaint(); });
        Adjust("滚动时长", 3, 20, Comments.Duration, .5, "秒", n => { Comments.Duration = n; Repaint(); });
        Adjust("弹幕延迟", -30, 30, _ui.Danmaku.DelaySeconds, .5, "秒", n => _ui.Danmaku.DelaySeconds = n);
    }

    private void RefreshCommentStatus()
    {
        // The icon reflects the switch even before a match or when a source has no comments.
        if (Comments.Enabled) _ui.Comments.Foreground = ColorOf("BrandAccent");
        else _ui.Comments.ClearValue(ForegroundProperty);
        AutomationProperties.SetItemStatus(_ui.Comments, Comments.Enabled ? "已开启" : "已关闭");
        if (_panel != "comments" || _commentHint == null || _cancelMatch == null) return;
        _cancelMatch.Visibility = _commentRequest == null ? Visibility.Collapsed : Visibility.Visible;
        string loaded = _ui.Danmaku.Count == 0 ? "" : Format.Join(_commentSource, $"{_ui.Danmaku.Count:N0} 条");
        _commentHint.Text = _commentStatus.Length != 0 ? Format.Join(_commentStatus, loaded) :
            loaded.Length != 0 ? loaded :
            !HasApi && !HasTemplate ? "请先配置自己的 danmu_api 服务，再搜索或自动匹配弹幕。" :
            !Comments.Enabled ? "弹幕已关闭，按 D 或点击开关开启。" :
            !Comments.AutoLoad && CanRematch ? "自动匹配已关闭，可手动搜索或重新匹配。" :
            MissingMatchHint();
    }

    private string MissingMatchHint()
    {
        if (_loading || _session == null) return "影片加载后即可匹配弹幕。";
        if (HasTemplate) return "兼容接口仅适用于 Emby。搜索弹幕需配置 danmu_api。";
        if (_session.Media is { IsEpisode: true, ParentIndexNumber: null }) return "缺少季号，请手动搜索并选择对应的剧集。";
        if (FileLibrary.IsStream(_session.Item.Path)) return "网络直链不会自动匹配，请手动搜索片名或剧名。";
        if (_session.Item.Source?.Kind != SourceKind.Emby && !Comments.AllowFileNames)
            return "未允许文件名匹配，请手动搜索片名或剧名。";
        return "暂无匹配，请手动搜索片名或剧名。";
    }

    // A hidden fallback or an unrelated file-name permission must not displace a manually chosen episode.
    internal static (string Api, string Template, bool FileMatch) CommentSource(MediaSession? session, DanmakuOptions options)
    {
        bool emby = session?.Item.Source?.Kind == SourceKind.Emby;
        // Compare the entire ordered set. Service roots cannot contain line breaks.
        if (options.ApiAddresses is { Length: > 0 } addresses)
            return (string.Join('\n', addresses), "", !emby && session?.CommentQuery(options.AllowFileNames) != null);
        return ("", emby && options.UseUrlTemplate ? options.UrlTemplate : "", false);
    }

    private bool ConfigureComments(bool loadAfterSave = true)
    {
        var before = CommentSource(_session, Comments);
        var dialog = DanmuSettingsDialog.Create(_ui, Comments, _app.Save);
        if (Prompt(dialog.ShowDialog) != true) return false;
        bool changed = before != CommentSource(_session, Comments);
        if (changed)
        {
            CancelMatch();
            _commentSource = "";
            _ui.Danmaku.SetComments([]);
        }
        _ui.Danmaku.ApplyOptions(Comments);
        if (_panel == "comments")
        {
            _ui.DrawerItems.Children.Clear();
            CommentOptions();
        }
        if (changed && loadAfterSave && !_loading && _session != null && _itemLife != null)
            _ = LoadCommentsAsync(_session, _itemLife.Token);
        return true;
    }

    private void SearchComments()
    {
        if (_loading || _session == null || _itemLife == null || _itemLife.IsCancellationRequested)
        {
            Message("影片加载后即可搜索弹幕");
            return;
        }
        if (!HasApi && (!ConfigureComments(loadAfterSave: false) || !HasApi)) return;
        CancelMatch();
        var session = _session;
        var ct = _itemLife.Token;
        _searchingComments = true;
        try
        {
            var query = session.CommentQuery(Comments.AllowFileNames);
            string title = query?.Title ?? (session.Item.Source?.Kind == SourceKind.Emby && session.Media is { } media
                ? DanmuQuery.SearchTitle(media) ?? "" : "");
            var api = new DanmuSources(_app.CommentsHttp, Comments.ApiAddresses);
            var picker = new DanmuPicker(_ui, api, title, query, ct);
            if (Prompt(picker.ShowDialog) == true && !ct.IsCancellationRequested && session == _session &&
                picker.Selection is { } selection)
            {
                CancelMatch();
                SetComments(selection.Comments, selection.Label, manual: true);
                ClosePanel();
            }
        }
        catch (Exception ex) { if (!ct.IsCancellationRequested) Message(DanmuApi.DescribeError(ex)); }
        finally { _searchingComments = false; }
    }

    // Started independently after FILE_LOADED. A later switch, manual choice or request always wins.
    private async Task LoadCommentsAsync(MediaSession session, CancellationToken ct, bool manual = false)
    {
        if (ct.IsCancellationRequested || session != _session || session.Item.IsTest ||
            (!manual && (!Comments.Enabled || !Comments.AutoLoad || _searchingComments ||
                _commentRequest != null || _ui.Danmaku.Count != 0))) return;
        CancelMatch();
        if (!HasApi && !HasTemplate) return;
        using var request = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _commentRequest = request;
        var token = request.Token;
        try
        {
            IReadOnlyList<DanmakuComment> data;
            string source;
            _commentStatus = "正在匹配弹幕…";
            RefreshCommentStatus();
            if (HasApi)
            {
                if (session.CommentQuery(Comments.AllowFileNames) is not { } query)
                {
                    _commentStatus = MissingMatchHint();
                    return;
                }
                var api = new DanmuSources(_app.CommentsHttp, Comments.ApiAddresses);
                _commentStatus = api.Count > 1 ? $"正在匹配并合并 {api.Count} 个弹幕来源…" : "正在匹配并加载弹幕…";
                RefreshCommentStatus();
                var track = await api.MatchAsync(query, token);
                token.ThrowIfCancellationRequested();
                if (track.Episode == null || track.Comments.Count == 0)
                {
                    _commentStatus = Format.Join(track.Episode == null ? "未找到唯一匹配，请手动搜索。" : "该版本暂无弹幕，请尝试其他版本。",
                        track.Failed > 0 ? $"{track.Failed} 个来源不可用" : null);
                    return;
                }
                data = track.Comments;
                source = track.Label;
            }
            else if (session.Item.Source?.Kind == SourceKind.Emby && session.Media is { } media)
            {
                var uri = DanmakuLoader.BuildUri(Comments.UrlTemplate, media);
                data = await DanmakuLoader.DownloadAsync(_app.CommentsHttp, uri, token);
                source = "兼容接口";
            }
            else { _commentStatus = MissingMatchHint(); return; }
            token.ThrowIfCancellationRequested();
            if (_commentRequest != request || session != _session) return;
            if (data.Count == 0) { _commentStatus = "该版本暂无弹幕，请尝试其他版本。"; return; }
            SetComments(data, source, manual);
        }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested && _commentRequest == request)
                _commentStatus = DanmuApi.DescribeError(ex);
        }
        finally
        {
            if (_commentRequest == request)
            {
                _commentRequest = null;
                RefreshCommentStatus();
            }
        }
    }

    private void SetComments(IReadOnlyList<DanmakuComment> data, string source, bool manual)
    {
        if (manual)
        {
            Comments.Enabled = true;
            if (_commentToggle != null) _commentToggle.IsChecked = true;
        }
        _commentStatus = "";
        _commentSource = source;
        _ui.Danmaku.SetComments(data);
        _ui.Danmaku.ApplyOptions(Comments);
        RefreshCommentStatus();
        if (manual) Message($"已载入 {data.Count:N0} 条弹幕");
    }
}
