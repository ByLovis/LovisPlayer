namespace LovisPlayer.Desktop;

internal enum Section { Home, Gallery, Detail, Favorites, History, Sources, Folder, Search, Settings, Account }

internal sealed record Route(Section Kind, string Title, string? Id = null, LibraryQuery? Query = null,
    LibrarySource? Source = null, string Path = "/", string? Season = null, int PageIndex = 0,
    string? Keyword = null, bool AsList = false)
{
    public static readonly Route Home = new(Section.Home, "首页");
    public static readonly Route Sources = new(Section.Sources, "媒体源");
    public static readonly Route History = new(Section.History, "播放历史");
    public static readonly Route Settings = new(Section.Settings, "设置");
    public static Route Folder(LibrarySource source, string path = "/", string? label = null) =>
        new(Section.Folder, label ?? source.Name, Source: source, Path: path);
    public static Route Detail(MediaItem item) => new(Section.Detail, item.Title, item.Id);
    public static Route Favorites => new(Section.Favorites, "我的收藏", Query: new(Filter: "IsFavorite", Types: "Movie,Series,Episode,Video,BoxSet"));
    public static Route Gallery(string title, LibraryQuery query) => new(Section.Gallery, title, Query: query);
    public static Route Search(string keyword) => new(Section.Search, "搜索结果", Query: new(Search: keyword,
        Types: "Movie,Series,Episode,BoxSet,Video", Sort: "SortName", Ascending: true), Keyword: keyword);
}

internal sealed class NavigationHistory
{
    private readonly List<(Route Route, double Offset, long Id)> _entries = [];
    private long _nextId;
    private int _index = -1;

    public bool CanBack => _index > 0;
    public bool CanForward => _index + 1 < _entries.Count;
    public Route Current => _index < 0 ? Route.Home : _entries[_index].Route;
    public double Offset => _index < 0 ? 0 : _entries[_index].Offset;
    public long CurrentId => _index < 0 ? 0 : _entries[_index].Id;
    public bool Contains(long id) => _entries.Exists(entry => entry.Id == id);

    public void Push(Route route, double offset, bool replace = false)
    {
        if (_index >= 0 && (replace || route == Current))
        {
            _entries[_index] = (route, 0, ++_nextId);
            return;
        }
        Store(offset);
        if (CanForward) _entries.RemoveRange(_index + 1, _entries.Count - _index - 1);
        _entries.Add((route, 0, ++_nextId));
        if (_entries.Count > 60) _entries.RemoveAt(0);
        _index = _entries.Count - 1;
    }

    public void Clear()
    {
        _entries.Clear();
        _index = -1;
    }

    public void Move(int delta, double offset)
    {
        if (_index + delta < 0 || _index + delta >= _entries.Count) return;
        Store(offset);
        _index += delta;
    }

    public void SetSeason(string season)
    {
        if (_index < 0 || Current.Kind != Section.Detail) return;
        _entries[_index] = (Current with { Season = season }, Offset, CurrentId);
    }

    private void Store(double offset)
    {
        if (_index >= 0) _entries[_index] = (Current, offset, CurrentId);
    }
}
