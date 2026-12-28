using System.Windows.Automation;

namespace LovisPlayer.Desktop;

/// <summary>One row for the edition, audio and captions of the current play action.</summary>
internal sealed class DetailPickers : Grid
{
    private readonly MainWindow.PageContent _page;
    private readonly DetailPlayback _playback;
    private readonly PlayerSettings _options;
    private readonly LibrarySource _server;
    private readonly Action _save;
    private readonly Action _claim;
    private CancellationTokenSource? _pending;

    public DetailPickers(MainWindow.PageContent page, DetailPlayback playback, PlayerSettings options, Action claim,
        LibrarySource server, Action save)
    {
        _page = page;
        _playback = playback;
        _options = options;
        _server = server;
        _save = save;
        _claim = claim;
        Visibility = Visibility.Collapsed;
    }

    public void SetTarget(MediaItem? target, EmbyClient? seriesClient, CancellationToken ct)
    {
        _pending?.Cancel();
        _playback.SetTarget(target);
        Children.Clear();
        ColumnDefinitions.Clear();
        Visibility = Visibility.Collapsed;
        if (target == null) return;
        // A season is intentionally fetched as summaries. Only the episode on
        // the play button needs file metadata. Keep quick play available meanwhile.
        static bool HasTracks(MediaTrack[]? list) => list?.Any(t => t?.Type is "Audio" or "Subtitle") == true;
        if (seriesClient != null && (target.MediaSources is not { Length: > 0 } ||
            !HasTracks(target.MediaStreams) && !target.MediaSources.Any(s => HasTracks(s?.MediaStreams))))
            _ = FetchTargetAsync(seriesClient, target, ct);
        else Bind(target);
    }

    private async Task FetchTargetAsync(EmbyClient client, MediaItem target, CancellationToken ct)
    {
        using var request = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _pending = request;
        try
        {
            var detail = await client.ItemAsync(target.Id, request.Token);
            if (!request.IsCancellationRequested && detail.Id == target.Id && detail.Id == _playback.TargetId)
                Bind(detail);
        }
        catch (Exception error) when (error is OperationCanceledException or HttpRequestException or ServiceException or InvalidDataException)
        {
            // A missing episode detail must not hide the play action or the shelf.
        }
        finally { if (_pending == request) _pending = null; }
    }

    private void Bind(MediaItem item)
    {
        var sources = (item.MediaSources ?? []).Where(s => !string.IsNullOrWhiteSpace(s?.Id)).DistinctBy(s => s.Id).ToArray();
        var saved = _page.PlaybackSelection.TargetId == item.Id ? _page.PlaybackSelection : default;
        int AutomaticIndex()
        {
            var preferred = MediaVersions.Preferred(item, sources, _options.VersionPreference, _options.VersionFor(_server, item));
            return preferred == null ? 0 : Array.IndexOf(sources, preferred);
        }

        int selected = Array.FindIndex(sources, source => source.Id == saved.VersionId);
        if (selected < 0)
        {
            if (saved.VersionId != null) saved = default;
            selected = AutomaticIndex();
        }
        if (sources.Length > 1)
        {
            bool restoring = false;
            var labels = VersionLabels(item, sources);
            var versions = Choices(labels.Select(v => v.Label), selected, i =>
            {
                if (!restoring)
                {
                    _claim();
                    _options.RememberVersion(_server, item, sources[i]);
                    _save();
                }
                // The same numeric index on a different file can be another language.
                ShowTracks(sources[i], !restoring, default);
            });
            versions.Loaded += (_, _) =>
            {
                if (_page.VersionId != null) return;
                restoring = true;
                try { versions.SelectedIndex = AutomaticIndex(); }
                finally { restoring = false; }
            };
            AddPicker(versions, "版本", "播放版本", i => labels[i].Summaries, version: true);
        }
        ShowTracks(sources.ElementAtOrDefault(selected), saved.Pinned, saved.Streams);

        void ShowTracks(MediaSource? source, bool pinned, StreamSelection streams)
        {
            int keep = sources.Length > 1 ? 1 : 0;
            while (Children.Count > keep)
            {
                Children.RemoveAt(keep);
                ColumnDefinitions.RemoveAt(keep);
            }
            var audio = EmbyTracks.For(item, source, "Audio").Where(EmbyTracks.Selectable).ToArray();
            var subtitles = EmbyTracks.For(item, source, "Subtitle").Where(EmbyTracks.Selectable).ToArray();
            if (!audio.Any(t => t.Index == streams.AudioIndex)) streams = streams with { AudioIndex = null };
            if (streams.SubtitleIndex >= 0 && !subtitles.Any(t => t.Index == streams.SubtitleIndex))
                streams = streams with { SubtitleIndex = null };
            var translation = _options.SubtitleTranslation;
            var translatable = subtitles.Where(t => translation.Configured && SubtitleCue.IsText(t.Codec)).ToArray();
            if (streams.TranslateSubtitle && !translatable.Any(t => t.Index == streams.SubtitleIndex))
                streams = streams with { TranslateSubtitle = false };

            void Apply(StreamSelection value, bool user = true)
            {
                if (user) _claim();
                _playback.Select(source, pinned, value);
                _page.PlaybackSelection = _playback.Selection;
            }
            Apply(streams, false);
            if (audio.Length > 0)
            {
                int current = Array.FindIndex(audio, t => t.Index == streams.AudioIndex) + 1;
                var options = Labels(audio, source?.DefaultAudioStreamIndex).Prepend("自动");
                var combo = Choices(options, current, i =>
                    Apply(_playback.Streams with { AudioIndex = i == 0 ? null : audio[i - 1].Index }));
                AddPicker(combo, "音频", "播放音频", i => i == 0 ? [] : MediaFileFacts.TrackSummaries(audio, i - 1));
            }
            if (subtitles.Length > 0 || audio.Length > 0 || source != null)
            {
                var labels = Labels(subtitles, source?.DefaultSubtitleStreamIndex).ToArray();
                var options = new List<(string Label, int? Index, bool Translate)> { ("自动", null, false), ("关闭", -1, false) };
                options.AddRange(subtitles.Select((t, i) => (labels[i], (int?)t.Index, false)));
                string target = SubtitleTranslationDialog.LanguageName(translation.Target(
                    SubtitleTranslationDialog.UiLanguage(Application.Current.MainWindow ?? (FrameworkElement)this)));
                foreach (var track in translatable)
                    options.Add(($"AI 翻译 · {labels[Array.IndexOf(subtitles, track)]} → {target}", track.Index, true));
                int current = options.FindIndex(o => o.Index == streams.SubtitleIndex && o.Translate == streams.TranslateSubtitle);
                var combo = Choices(options.Select(o => o.Label), current, i => Apply(_playback.Streams with
                {
                    SubtitleIndex = options[i].Index,
                    TranslateSubtitle = options[i].Translate
                }));
                AddPicker(combo, "字幕", "播放字幕", i =>
                {
                    if (i < 2) return [];
                    if (!options[i].Translate) return MediaFileFacts.TrackSummaries(subtitles, i - 2);
                    var track = translatable[i - 2 - subtitles.Length];
                    string from = MediaFileFacts.Language(track);
                    if (from.Length == 0 || translatable.Count(t => MediaFileFacts.Language(t) == from) > 1)
                        from = $"#{track.Index}";
                    return [$"AI · {from} → {target}", $"AI {from}→{target}", $"AI {from}", $"AI #{track.Index}"];
                });
            }
            Visibility = Children.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        }
    }

    internal static (string Label, string[] Summaries)[] VersionLabels(MediaItem item, MediaSource[] sources)
    {
        var files = sources.Select(source => MediaVersions.Describe(item, source)).ToArray();
        static string Line(MediaVersionInfo file, string rate, string range) =>
            string.Join(" ", new[] { file.Resolution, rate, range }.Where(s => s.Length > 0));
        static string ShortRate(string rate) => rate.Replace("约 ", "≈").Replace(" Mbps", "Mb/s").Replace(" kbps", "kb/s");

        // A suffix is only needed when two files would look identical in the
        // closed control. Keep the same suffix in the menu for easy matching.
        var duplicates = files.GroupBy(file => file.Quality).Where(group => group.Count() > 1)
            .Select(group => group.Key).ToHashSet();
        return files.Select((file, index) =>
        {
            string range = file.Range == "Dolby Vision" ? "DV" : file.Range;
            string quality = file.Quality;
            string suffix = duplicates.Contains(quality) ? $" #{index + 1}" : "";
            string rate = ShortRate(file.Bitrate);
            string[] summaries = quality.Length == 0
                ? [file.Name, Format.Join(file.Container, file.Size), "画质未知"]
                : [quality, Line(file, file.Bitrate, range), Line(file, rate, range),
                   Line(file, rate.Replace("Mb/s", "M").Replace("kb/s", "k"), range)];
            return (file.Label + suffix, summaries.Where(s => s.Length > 0).Select(s => s + suffix).ToArray());
        }).ToArray();
    }

    private static IEnumerable<string> Labels(MediaTrack[] tracks, int? defaultIndex)
    {
        var labels = tracks.Select(t => MediaFileFacts.TrackLabel(t, defaultIndex)).ToArray();
        var duplicates = labels.GroupBy(s => s).Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet();
        return labels.Select((label, i) => duplicates.Contains(label) ? $"{label}  ·  #{tracks[i].Index}" : label);
    }

    private void AddPicker(ComboBox combo, string label, string name, Func<int, IEnumerable<string>> summaries, bool version = false)
    {
        const double normalSize = 13, minimumSize = 11.5;
        int column = ColumnDefinitions.Count;
        var slot = new ColumnDefinition { Width = new GridLength(version ? 1.6 : 1, GridUnitType.Star) };
        ColumnDefinitions.Add(slot);
        combo.FontSize = normalSize;
        combo.MinHeight = 32;
        combo.Padding = new(10, 7, 10, 7);
        double chrome = combo.Padding.Left + combo.Padding.Right + 20;
        combo.ItemTemplate = (DataTemplate)Application.Current.FindResource("PlaybackChoice");
        combo.DropDownOpened += (_, _) => _claim();
        AutomationProperties.SetName(combo, name);
        // Keep the full string for the menu, keyboard search and accessibility.
        // Measure alternatives only on a choice/font change, not on every resize.
        var labels = new List<(string Text, double Width)>();
        void Fit()
        {
            if (labels.Count == 0) return;
            double available = combo.ActualWidth - chrome;
            var choice = labels.FirstOrDefault(x => x.Width <= available, labels[^1]);
            if (version && available > 0)
            {
                // Keep the exact rate, range and duplicate suffix even when
                // the most compact form still needs a little more room.
                combo.FontSize = choice.Width <= available ? normalSize :
                    Math.Max(minimumSize, Math.Floor(normalSize * available / choice.Width * 4) / 4);
            }
            AutomationProperties.SetItemStatus(combo, choice.Text);
        }
        void MeasureSelection()
        {
            if (combo.SelectedItem is not string full) return;
            labels.Clear();
            var probe = new TextBlock { FontFamily = combo.FontFamily, FontSize = normalSize };
            foreach (string text in summaries(combo.SelectedIndex).Prepend(full).Where(s => !string.IsNullOrWhiteSpace(s)).Distinct())
            {
                probe.Text = text;
                probe.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                labels.Add((text, probe.DesiredSize.Width));
            }
            AutomationProperties.SetHelpText(combo, full);
            Fit();
        }
        combo.Loaded += (_, _) =>
        {
            if (version)
            {
                // Reserve space for every version once, so selecting a twin
                // cannot shift the neighboring controls under the pointer.
                var probe = new TextBlock { FontFamily = combo.FontFamily, FontSize = minimumSize };
                double minimum = 0;
                for (int i = 0; i < combo.Items.Count; i++)
                {
                    probe.Text = summaries(i).Last();
                    probe.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                    minimum = Math.Max(minimum, probe.DesiredSize.Width);
                }
                // The smallest detail column is 412 DIP. Leave ≥ 106 per track.
                slot.MinWidth = Math.Min(200, Math.Ceiling(minimum) + chrome);
            }
            MeasureSelection();
        };
        combo.SelectionChanged += (_, _) => MeasureSelection();
        combo.SizeChanged += (_, _) => Fit();
        var cell = Column(Txt(label, 12, "Body").Space(bottom: 4), combo).Space(left: column == 0 ? 0 : 8);
        SetColumn(cell, column);
        Children.Add(cell);
    }
}
