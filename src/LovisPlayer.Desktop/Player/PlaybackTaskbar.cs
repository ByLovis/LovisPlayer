using System.Windows.Shell;

namespace LovisPlayer.Desktop;

/// <summary>Shell-only presentation state. All mutations belong to the owning window's dispatcher.</summary>
internal sealed class PlaybackTaskbar
{
    private readonly TransportCommand _previous;
    private readonly TransportCommand _toggle;
    private readonly TransportCommand _next;
    private readonly ThumbButtonInfo _play;
    private readonly ThumbButtonInfo _pause;
    private readonly ThumbButtonInfo _waiting;
    private readonly ThumbButtonInfo _failed;
    private long _lastPublishedAt;
    private double _lastPosition;
    private double _lastDuration;

    internal TaskbarItemInfo Info { get; }

    internal PlaybackTaskbar(Action previous, Action playPause, Action next)
    {
        _previous = new(previous);
        _toggle = new(playPause);
        _next = new(next);
        _play = Button("播放", Icons.Play, _toggle);
        _pause = Button("暂停", Icons.Pause, _toggle);
        _waiting = Button("正在加载", Icons.Play);
        _failed = Button("播放失败", Icons.Play);
        Info = new TaskbarItemInfo
        {
            Description = "LovisPlayer",
            ThumbButtonInfos = new ThumbButtonInfoCollection
            {
                Button("上一项", Icons.Previous, _previous),
                _waiting,
                Button("下一项", Icons.Next, _next)
            }
        };
    }

    internal void Update(double position, double duration, bool paused, bool busy, bool failed,
        bool previousAvailable, bool nextAvailable)
    {
        _previous.SetEnabled(previousAvailable);
        _next.SetEnabled(nextAvailable);
        var middle = failed ? _failed : busy ? _waiting : paused ? _play : _pause;
        if (!ReferenceEquals(Info.ThumbButtonInfos[1], middle))
            Info.ThumbButtonInfos[1] = middle;
        _toggle.SetEnabled(!busy && !failed);

        bool known = double.IsFinite(duration) && duration > 0 && double.IsFinite(position);
        var state = failed ? TaskbarItemProgressState.Error :
            busy ? TaskbarItemProgressState.Indeterminate :
            !known ? TaskbarItemProgressState.None :
            paused ? TaskbarItemProgressState.Paused : TaskbarItemProgressState.Normal;
        double progress = known ? Math.Clamp(position / duration, 0, 1) : 0;
        // Make an error before the first frame visible, and clear stale progress on a live stream.
        if (failed && progress == 0) progress = 1;
        if (state == TaskbarItemProgressState.Indeterminate) progress = 0;

        // WPF forwards dependency-property changes to Explorer. Publish ordinary playback at
        // most once a second, but reflect seeks, state transitions and endpoints immediately.
        bool changed = Info.ProgressState != state;
        bool jump = known && (Math.Abs(position - _lastPosition) >= 2 || Math.Abs(duration - _lastDuration) >= 1);
        _lastPosition = known ? position : 0;
        _lastDuration = known ? duration : 0;
        long now = Environment.TickCount64;
        if (Info.ProgressValue != progress &&
            (changed || jump || progress is 0 or 1 || now - _lastPublishedAt >= 1000))
        {
            Info.ProgressValue = progress;
            _lastPublishedAt = now;
        }
        if (changed) Info.ProgressState = state;
    }

    private static ThumbButtonInfo Button(string label, DrawingImage image, ICommand? command = null) => new()
    {
        Description = label,
        ImageSource = image,
        Command = command,
        IsEnabled = command != null,
        DismissWhenClicked = false
    };

    private sealed class TransportCommand(Action execute) : ICommand
    {
        private bool _enabled;
        public event EventHandler? CanExecuteChanged;

        public void SetEnabled(bool enabled)
        {
            if (enabled == _enabled) return;
            _enabled = enabled;
            CanExecuteChanged?.Invoke(this, EventArgs.Empty);
        }

        public bool CanExecute(object? parameter) => _enabled;
        public void Execute(object? parameter)
        {
            if (_enabled) execute();
        }
    }

    private static class Icons
    {
        internal static readonly DrawingImage Previous = Draw("M3,5 H6 V19 H3 Z M20,5 L9,12 L20,19 Z");
        internal static readonly DrawingImage Next = Draw("M21,5 H18 V19 H21 Z M4,5 L15,12 L4,19 Z");
        internal static readonly DrawingImage Play = Draw("M6,3.5 L20.5,12 L6,20.5 Z", true);
        internal static readonly DrawingImage Pause = Draw("M5,4 H10 V20 H5 Z M14,4 H19 V20 H14 Z", true);

        private static DrawingImage Draw(string path, bool accent = false)
        {
            // A dark outer stroke keeps the light glyph legible on both taskbar themes.
            var shape = Geometry.Parse(path);
            var fill = accent ? Brushes.White : new SolidColorBrush(Color.FromArgb(208, 255, 255, 255));
            var outline = new Pen(new SolidColorBrush(Color.FromRgb(14, 15, 17)), 2.8) { LineJoin = PenLineJoin.Round };
            var group = new DrawingGroup();
            using (var context = group.Open())
            {
                context.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, 24, 24));
                context.DrawGeometry(null, outline, shape);
                context.DrawGeometry(fill, null, shape);
            }
            var icon = new DrawingImage(group);
            icon.Freeze();
            return icon;
        }
    }
}
