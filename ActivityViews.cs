using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using static WinBar.RadioPanelStyle;

namespace WinBar;

// App identity lives on the left. A small, separate shape conveys state
// without tinting the brand icon or relying solely on colour.
internal sealed class ActivityMark : FrameworkElement
{
    internal static SolidColorBrush Paint(uint rgb)
    {
        var b = new SolidColorBrush(Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb));
        b.Freeze();
        return b;
    }
    private static readonly Brush Blue = Paint(0x64B5FF), Done = Paint(0x47DE80),
        Amber = Paint(0xFFD06B), Red = Paint(0xFF8079);
    internal static readonly Brush Secondary = Paint(0xABABB1), Raised = Paint(0x28282B);
    private LiveActivity? _item;
    internal static Brush Tint(LiveActivity item) => item.Phase switch
    {
        LivePhase.Complete or LivePhase.Connected => Done,
        LivePhase.Waiting or LivePhase.Attention => Amber,
        LivePhase.Error => Red,
        LivePhase.Paused or LivePhase.Stale or LivePhase.Stopped or LivePhase.Disconnected => Secondary,
        _ => Blue
    };

    internal void Clear() { _item = null; InvalidateVisual(); }

    internal void Set(LiveActivity item)
    {
        if (_item?.Phase == item.Phase && _item.Percent == item.Percent && _item.Source == item.Source) return;
        _item = item;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        if (_item is not { } a) return;
        var color = Tint(a);
        var pen = new Pen(color, 1.8) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round };
        dc.PushTransform(new ScaleTransform(RenderSize.Width / 20, RenderSize.Height / 20));
        var center = new Point(10, 10);
        void Line(double x, double y, double endX, double endY) => dc.DrawLine(pen, new(x, y), new(endX, endY));
        switch (a.Phase)
        {
            case LivePhase.Connected:
            case LivePhase.Complete:
                dc.DrawEllipse(color, null, center, 9, 9);
                pen.Brush = Brushes.Black;
                pen.Thickness = 2;
                Line(5.7, 10.2, 8.6, 13.2);
                Line(8.6, 13.2, 14.4, 6.8);
                break;
            case LivePhase.Attention:
            case LivePhase.Waiting:
                dc.DrawRoundedRectangle(color, null, new Rect(1, 2.5, 18, 13.6), 6.5, 6.5);
                var tail = new StreamGeometry();
                using (var t = tail.Open())
                {
                    t.BeginFigure(new Point(4.7, 13.2), true, true);
                    t.LineTo(new(3.3, 18.7), true, true);
                    t.LineTo(new(10, 15.4), true, true);
                }
                dc.DrawGeometry(color, null, tail);
                for (int i = 0; i < 3; ++i) dc.DrawEllipse(Brushes.Black, null, new(6 + i * 4, 9.3), 1.15, 1.15);
                break;
            case LivePhase.Disconnected:
                if (a.Source != LiveSource.Drive)
                {
                    dc.DrawEllipse(null, pen, center, 7.5, 7.5);
                    Line(6.8, 10, 13.2, 10);
                    break;
                }
                Line(3, 11, 10, 4); Line(10, 4, 17, 11); Line(3, 11, 17, 11);
                Line(3, 15.5, 17, 15.5);
                break;
            case LivePhase.Stopped: Line(6, 6, 14, 14); Line(6, 14, 14, 6); break;
            case LivePhase.Paused: Line(7.4, 5, 7.4, 15); Line(12.6, 5, 12.6, 15); break;
            case LivePhase.Error: Line(10, 4, 10, 11); dc.DrawEllipse(color, null, new(10, 15), 1.2, 1.2); break;
            case LivePhase.Stale:
                dc.DrawEllipse(null, pen, center, 8.4, 8.4);
                Line(10, 5, 10, 10);
                Line(10, 10, 13.5, 12);
                break;
            default:
                if (a.Percent is > 0 and < 100)
                {
                    dc.DrawEllipse(null, new Pen(Raised, 2), center, 8, 8);
                    double angle = 2 * Math.PI * a.Percent.Value / 100;
                    var arc = new StreamGeometry();
                    using (var c = arc.Open())
                    {
                        c.BeginFigure(new Point(10, 2), false, false);
                        c.ArcTo(new Point(10 + 8 * Math.Sin(angle), 10 - 8 * Math.Cos(angle)),
                            new Size(8, 8), 0, angle > Math.PI, SweepDirection.Clockwise, true, true);
                    }
                    dc.DrawGeometry(null, pen, arc);
                }
                else dc.DrawEllipse(color, null, center, 4.3, 4.3);
                break;
        }
        dc.Pop();
    }
}

internal sealed class ActivityCapsule : Button
{
    private const double FullWidth = 242;
    private readonly Border _face;
    private readonly Grid _labels = new();
    private readonly TrainingMeter _meter = new();
    internal TrainingProgress? MeterTarget => _meter.Target;
    internal bool MeterVisible => _meter.IsVisible && _meter.Target.HasValue;
    private LabelRow _current = new(), _previous = new();
    private bool _closing;
    private int _transition;
    private static readonly DependencyProperty RevealProperty = DependencyProperty.Register("Reveal", typeof(double),
        typeof(ActivityCapsule), new PropertyMetadata(1d, (d, e) => ((ActivityCapsule)d).Resize((double)e.NewValue)));
    internal event Action<double>? RevealChanged;
    private static readonly Brush Rim = ActivityMark.Paint(0x39393D);
    private ((LiveSource, string?), DateTimeOffset?)? _announced;

    // Two lightweight text layers let a new state replace the previous one
    // without rescaling glyphs, capturing a bitmap or moving the click target.
    private sealed class LabelRow
    {
        private readonly ActivityIcon _icon = new(22);
        private readonly ActivityMark _mark = new() { Width = 15, Height = 15, VerticalAlignment = VerticalAlignment.Center };
        private readonly TextBlock _name = Text("", 12, true), _status = Text("", 11.5, true), _more = Text("", 10.5, true);
        private readonly Border _badge;
        private readonly TextBlock _percent = Text("", 11, true);
        private readonly StackPanel _state;
        private readonly DockPanel _body;
        internal readonly DockPanel View;
        internal LiveActivity? Item { get; private set; }
        internal bool HasBadge => _badge.Visibility == Visibility.Visible;

        internal LabelRow()
        {
            _name.Foreground = _more.Foreground = Brushes.White;
            _name.Margin = new Thickness(7, 0, 5, 0);
            _more.TextAlignment = TextAlignment.Center;
            _badge = new Border
            {
                CornerRadius = new CornerRadius(9), Background = ActivityMark.Raised,
                Padding = new Thickness(5, 0, 5, 0), Height = 18, Margin = new Thickness(7, 0, 0, 0), Child = _more
            };
            _status.Margin = new Thickness(3, 0, 0, 0);
            _status.MinWidth = 35;
            _status.TextAlignment = TextAlignment.Center;
            _percent.Width = 36;
            _percent.Foreground = TrainingMeter.PercentTint;
            _percent.TextAlignment = TextAlignment.Right;
            _percent.Visibility = Visibility.Collapsed;
            Typography.SetNumeralAlignment(_percent, FontNumeralAlignment.Tabular);
            _state = new StackPanel { Orientation = Orientation.Horizontal, Children = { _mark, _status, _percent } };
            var right = new StackPanel { Orientation = Orientation.Horizontal, Children = { _state, _badge } };
            DockPanel.SetDock(right, Dock.Right);
            _body = new DockPanel { Children = { right, _name } };
            View = new DockPanel { Children = { _icon, _body } };
        }

        internal void Set(LiveActivity main, string status, int more)
        {
            Item = main;
            _name.Text = main.CompactTitle ?? main.Caption;
            _icon.Set(main);
            _mark.Set(main);
            bool measured = main.Progress.HasValue;
            bool counted = main.Progress?.Stage != null;
            _mark.Visibility = measured ? Visibility.Collapsed : Visibility.Visible;
            _name.Margin = counted ? new Thickness(5, 0, 2, 0) : new Thickness(7, 0, 5, 0);
            _badge.Margin = new Thickness(measured ? 5 : 7, 0, 0, 0);
            _badge.Background = measured ? TrainingMeter.Badge : ActivityMark.Raised;
            _status.Foreground = measured ? TrainingMeter.TextTint : ActivityMark.Tint(main);
            _status.FontSize = measured ? 11 : 11.5;
            _status.MaxWidth = measured ? 102 : double.PositiveInfinity;
            _status.Width = counted ? 98 : double.NaN;
            _status.Margin = new Thickness(measured ? 1 : 3, 0, 0, 0);
            _status.Text = main.Progress is { Stage: not null } batch ? batch.CompactLabel : status;
            _percent.Text = main.Progress?.PercentText ?? "";
            _percent.Visibility = measured ? Visibility.Visible : Visibility.Collapsed;
            _badge.Visibility = more > 0 ? Visibility.Visible : Visibility.Collapsed;
            _more.Text = more > 9 ? "9+" : $"+{more}";
        }

        internal void Reset(bool clear)
        {
            View.BeginAnimation(OpacityProperty, null);
            _body.BeginAnimation(OpacityProperty, null);
            _state.BeginAnimation(OpacityProperty, null);
            View.Opacity = _body.Opacity = _state.Opacity = 1;
            View.RenderTransform = _body.RenderTransform = _state.RenderTransform = Transform.Identity;
            _icon.Visibility = _name.Visibility = Visibility.Visible;
            View.Visibility = clear ? Visibility.Hidden : Visibility.Visible;
            if (!clear) return;
            Item = null;
            _name.Text = _status.Text = _percent.Text = _more.Text = "";
            _mark.Clear();
        }

        internal void Transition(bool incoming, bool sameIcon, bool statusOnly)
        {
            if (sameIcon && !incoming) _icon.Visibility = Visibility.Hidden;
            if (statusOnly && !incoming)
            {
                _name.Visibility = Visibility.Hidden;
                if (HasBadge) _badge.Visibility = Visibility.Hidden;
            }
            FrameworkElement part = statusOnly ? _state : sameIcon ? _body : View;
            var move = new TranslateTransform(0, incoming ? 4 : 0);
            part.RenderTransform = move;
            // Seed the starting values before the first dispatcher tick. Stagger
            // the two fades so titles never read as two superimposed lines.
            part.Opacity = incoming ? 0 : 1;
            var begin = TimeSpan.FromMilliseconds(incoming ? 80 : 0);
            var duration = TimeSpan.FromMilliseconds(incoming ? 150 : 105);
            var fade = new DoubleAnimation(part.Opacity, incoming ? 1 : 0, duration) { BeginTime = begin };
            fade.Completed += (_, _) =>
            {
                if (part.RenderTransform == move) Reset(!incoming);
            };
            part.BeginAnimation(OpacityProperty, fade);
            move.BeginAnimation(TranslateTransform.YProperty,
                new DoubleAnimation(move.Y, incoming ? 0 : -3, duration)
                { BeginTime = begin, EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut } });
        }
    }

    public ActivityCapsule()
    {
        Style = Res<Style>("DockItem");
        Padding = new Thickness(0);
        Cursor = Cursors.Hand;
        Height = 28;
        Width = FullWidth;
        _previous.Reset(true);
        _labels.Children.Add(_previous.View);
        _labels.Children.Add(_current.View);
        _labels.Margin = new Thickness(5, 0, 9, 0);
        _face = new Border
        {
            Height = Height, Background = Brushes.Black, CornerRadius = new CornerRadius(14),
            BorderBrush = Rim, BorderThickness = new Thickness(.75), ClipToBounds = true,
            Child = new Grid { Children = { _meter, _labels } }
        };
        Content = _face;
        ToolTipService.SetInitialShowDelay(this, 450);
    }

    internal void Clear()
    {
        _announced = null;
        _meter.Set(null);
        _previous.Reset(true);
        _current.Reset(true);
        ToolTip = null;
        AutomationProperties.SetName(this, "");
        _face.BorderBrush = Rim;
        _face.Background = Brushes.Black;
    }

    private void Resize(double progress)
    {
        Width = FullWidth * progress;
        _face.Opacity = Math.Clamp(progress * 4, 0, 1);
        _labels.Opacity = Math.Clamp((progress - .84) / .16, 0, 1);
        RevealChanged?.Invoke(progress);
    }

    internal void SetShown(bool show, bool animate)
    {
        animate &= SystemParameters.ClientAreaAnimation;
        bool visible = Visibility == Visibility.Visible;
        if ((!show && !visible) || (animate && show == (visible && !_closing))) return;
        double from = visible ? (double)GetValue(RevealProperty) : 0;
        double to = show ? 1 : 0;
        int transition = ++_transition;
        _closing = !show;
        IsHitTestVisible = show;
        if (show) Visibility = Visibility.Visible;
        SetValue(RevealProperty, from);
        BeginAnimation(RevealProperty, null);
        if (!animate || Math.Abs(from - to) < .001)
        {
            SetValue(RevealProperty, to);
            if (!show) { Visibility = Visibility.Collapsed; Clear(); }
            return;
        }
        // One timeline drives the capsule and both wings, including when
        // another turn starts partway through the closing animation.
        var time = TimeSpan.FromMilliseconds((show ? 390 : 340) * Math.Sqrt(Math.Abs(from - to)));
        var motion = new DoubleAnimationUsingKeyFrames();
        motion.KeyFrames.Add(new LinearDoubleKeyFrame(from, TimeSpan.Zero));
        motion.KeyFrames.Add(new SplineDoubleKeyFrame(to, time, show
            ? new KeySpline(.22, .75, .24, 1) : new KeySpline(.54, 0, .32, 1)));
        motion.Completed += (_, _) =>
        {
            if (transition != _transition) return;
            SetValue(RevealProperty, to);
            BeginAnimation(RevealProperty, null);
            if (!show) { Visibility = Visibility.Collapsed; Clear(); }
        };
        BeginAnimation(RevealProperty, motion);
    }

    private void ChangeRim(Brush target, bool animate)
    {
        if (animate && SystemParameters.ClientAreaAnimation && _face.BorderBrush is SolidColorBrush from &&
            target is SolidColorBrush to && from.Color != to.Color)
        {
            var edge = new SolidColorBrush(from.Color);
            _face.BorderBrush = edge;
            var tint = new ColorAnimation(to.Color, TimeSpan.FromMilliseconds(220));
            tint.Completed += (_, _) => { if (_face.BorderBrush == edge) _face.BorderBrush = target; };
            edge.BeginAnimation(SolidColorBrush.ColorProperty, tint);
        }
        else _face.BorderBrush = target;
    }

    private void Announce(LiveActivity? attention, bool animate)
    {
        if (attention == null)
        {
            if (_announced != null) ChangeRim(Rim, animate);
            _face.Background = Brushes.Black;
            _announced = null;
            return;
        }
        var key = (attention.Key, attention.AlertTime);
        if (_announced == key) return;
        _announced = key;
        ChangeRim(ActivityMark.Tint(attention), animate);
        _face.Background = Brushes.Black;
        if (!animate || !SystemParameters.ClientAreaAnimation) return;
        if (attention is { Source: LiveSource.Power, Phase: LivePhase.Connected })
        {
            // One pass, no permanent animation clock and no effect outside
            // the existing rounded capsule. The fixed text stays legible.
            var beam = new TranslateTransform(1, 0);
            _face.Background = ChargeBrush(beam, false);
            _face.BorderBrush = ChargeBrush(beam, true);
            var sweep = new DoubleAnimation(-1, 1, TimeSpan.FromMilliseconds(1350))
            {
                FillBehavior = FillBehavior.Stop, EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
            };
            beam.BeginAnimation(TranslateTransform.XProperty, sweep);
        }
    }

    internal static Brush ChargeBrush(TranslateTransform beam, bool edge)
    {
        var outside = edge ? Color.FromRgb(28, 109, 63) : Colors.Black;
        var middle = edge ? Color.FromRgb(112, 255, 173) : Color.FromRgb(4, 67, 36);
        return new LinearGradientBrush
        {
            StartPoint = new Point(0, .33), EndPoint = new Point(1, .67), RelativeTransform = beam,
            GradientStops = { new(outside, .11), new(middle, .5), new(outside, .89) }
        };
    }

    internal void Render(IReadOnlyList<LiveActivity> items, DateTimeOffset now, LiveActivity? attention = null, bool animate = true, LiveActivity? preferred = null)
    {
        if (items.Count == 0) { Clear(); return; }
        var main = attention ?? preferred ?? items[0];
        string status = main.Status;
        if (main.Source == LiveSource.Codex && main.Phase == LivePhase.Running && main.Started is { } start && now > start)
        {
            var d = now - start;
            status = d.TotalHours >= 1 ? $"{(int)d.TotalHours}h{d.Minutes:00}" : $"{(int)d.TotalMinutes}:{d.Seconds:00}";
        }
        int more = items.Sum(x => x.Count) - 1;
        if (_current.Item is { } old && (old.Key != main.Key || old.Phase != main.Phase || _current.HasBadge != (more > 0)))
        {
            (_previous, _current) = (_current, _previous);
            _previous.Reset(false);
            _current.Reset(false);
            if (animate && SystemParameters.ClientAreaAnimation)
            {
                bool sameIcon = old.Source == main.Source && main.Source != LiveSource.Power;
                bool statusOnly = sameIcon && old.Key == main.Key && old.Source == LiveSource.Codex &&
                    old.Caption == main.Caption && _previous.HasBadge == (more > 0);
                _previous.Transition(false, sameIcon, statusOnly);
                _current.Transition(true, sameIcon, statusOnly);
            }
            else _previous.Reset(true);
        }
        _current.View.Visibility = Visibility.Visible;
        _current.Set(main, status, more);
        _meter.Set(main, animate);
        var label = $"{main.Name} · {main.Caption}\n{main.DisplayStatus}" +
            (main.Progress is { Stage: null } progress ? $" · {progress.Label}" : "") + (more > 0 ? $"，另有 {more} 项" : "");
        if (!Equals(ToolTip, label))
        {
            ToolTip = label;
            AutomationProperties.SetName(this, label);
        }
        Announce(attention, animate);
    }
}

internal sealed class ActivitySheet : Border
{
    private readonly StackPanel _list = new();
    private readonly Dictionary<(LiveSource, string?), ActivityLine> _lines = new();
    private readonly ScrollViewer _scroll;
    internal event Action<LiveActivity>? ActivateSource;

    public ActivitySheet()
    {
        ApplyPanelStyle(this);
        Width = 392;
        CornerRadius = new CornerRadius(24);
        BorderBrush = ActivityMark.Paint(0x343437);
        BorderThickness = new Thickness(.75);
        Background = ActivityMark.Paint(0x0C0C0E);
        Padding = new Thickness(8, 7, 8, 7);
        Resources["Hover"] = new SolidColorBrush(Color.FromArgb(23, 255, 255, 255));
        Resources["Pressed"] = ActivityMark.Raised;
        Resources["Track"] = ActivityMark.Paint(0x58585E);
        Child = _scroll = new ScrollViewer
        {
            MaxHeight = 382, Content = _list, Focusable = false,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
    }

    internal void Render(IReadOnlyList<LiveActivity> items, DateTimeOffset now, Func<LiveActivity, bool> canSwitch)
    {
        // Keep each row tied to its own thread across reorder, expiry and clicks.
        // In particular, a change between mouse down and up must not open a neighbour.
        var keys = items.Select(i => i.Key).ToHashSet();
        foreach (var old in _lines.Keys.Where(k => !keys.Contains(k)).ToArray())
        {
            _list.Children.Remove(_lines[old]);
            _lines.Remove(old);
        }
        if (items.Count == 0) _scroll.ScrollToTop();
        for (int i = 0; i < items.Count; i++)
        {
            var item = items[i];
            if (!_lines.TryGetValue(item.Key, out var line))
            {
                _lines[item.Key] = line = new ActivityLine();
                line.Click += (_, _) => ActivateSource?.Invoke(line.Item);
            }
            if (i >= _list.Children.Count || _list.Children[i] != line)
            {
                _list.Children.Remove(line);
                _list.Children.Insert(i, line);
            }
            line.Update(item, now, canSwitch(item), i > 0);
        }
    }

    private sealed class ActivityLine : Button
    {
        private readonly ActivityIcon _icon = new(36) { Margin = new Thickness(0, 0, 11, 0) };
        private readonly ActivityMark _mark = new() { Width = 16, Height = 16, VerticalAlignment = VerticalAlignment.Center };
        private readonly TextBlock _title = Text("", 13.5, true), _detail = Text("", 11.5), _status = Text("", 12, true);
        private readonly Border _rule;
        private readonly TrainingMeter _meter = new(detail: true) { Margin = new Thickness(-6, 2, -8, 2), Opacity = .67 };
        internal LiveActivity Item { get; private set; } = null!;
        internal ActivityLine()
        {
            Style = Res<Style>("CcRow");
            HorizontalContentAlignment = HorizontalAlignment.Stretch;
            Padding = new Thickness(8, 0, 11, 0);
            _title.Foreground = Brushes.White;
            _title.FontWeight = FontWeights.SemiBold;
            _title.TextWrapping = TextWrapping.Wrap;
            _title.LineHeight = 18;
            _title.LineStackingStrategy = LineStackingStrategy.BlockLineHeight;
            _title.MaxHeight = 36;
            _title.Margin = new Thickness(0, 0, 9, 0);
            _detail.Foreground = ActivityMark.Secondary;
            _detail.Margin = new Thickness(0, 3, 8, 0);
            _status.Margin = new Thickness(4, 0, 0, 0);
            var state = new StackPanel { Orientation = Orientation.Horizontal, Children = { _mark, _status } };
            var body = Row(_icon, new StackPanel { VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 9, 0, 9), Children = { _title, _detail } }, state);
            _rule = new Border
            {
                VerticalAlignment = VerticalAlignment.Top, Background = ActivityMark.Raised, Height = .7, Margin = new Thickness(47, 0, 0, 0)
            };
            Content = new Grid { MinHeight = 61, Children = { _meter, body, _rule } };
            ToolTipService.SetInitialShowDelay(this, 350);
        }

        internal void Update(LiveActivity item, DateTimeOffset now, bool canSwitch, bool separator)
        {
            Item = item;
            _rule.Visibility = separator ? Visibility.Visible : Visibility.Hidden;
            _icon.Set(item);
            _mark.Set(item);
            _mark.Visibility = item.Progress.HasValue ? Visibility.Collapsed : Visibility.Visible;
            _meter.Set(item);
            _title.Text = item.Caption + (item.Count > 1 ? $" · {item.Count} 项" : "");
            _detail.Foreground = item.Progress.HasValue ? TrainingMeter.DetailTint : ActivityMark.Secondary;
            _status.Foreground = item.Progress.HasValue ? TrainingMeter.PercentTint : ActivityMark.Tint(item);
            _status.Text = item.Progress is { Stage: not null } batch ? batch.PercentText : item.DisplayStatus;
            string elapsed = item.Elapsed(now);
            string? detail = item.Source == LiveSource.Codex && now - item.Updated > TimeSpan.FromMinutes(1) ? null : item.Detail;
            if (item.Source == LiveSource.Codex)
            {
                string action = item.Phase switch
                {
                    LivePhase.Waiting => $"提问于 {(item.QuestionAt ?? item.Updated).LocalDateTime:HH:mm}",
                    LivePhase.Attention => "收到交互提醒",
                    LivePhase.Stale => "暂未收到新进展",
                    LivePhase.Complete => "本轮完成",
                    LivePhase.Stopped => "任务已中断",
                    _ => detail ?? "正在处理"
                };
                _detail.Text = elapsed.Length == 0 || item.Phase == LivePhase.Waiting ? action :
                    item.Ended ? $"用时 {elapsed}" : $"{action} · {elapsed}";
            }
            else if (item.Brief) _detail.Text = detail ?? item.Name;
            else if (item.Source == LiveSource.Training)
            {
                // The epoch is already visible on the right. Keep step and loss first.
                if (item.Progress is { Stage: null } steps && detail?.IndexOf(steps.Label, StringComparison.Ordinal) is >= 0 and var start)
                    detail = detail[start..];
                _detail.Text = detail ?? "等待训练更新";
            }
            else if (item.Source == LiveSource.Explorer)
                _detail.Text = item.Phase == LivePhase.Complete ? $"完成于 {item.Updated.LocalDateTime:HH:mm}" :
                    item.Percent.HasValue && item.Phase != LivePhase.Running ? $"已完成 {item.Percent}%" : "文件资源管理器";
            else _detail.Text = item.Phase == LivePhase.Paused && item.Percent.HasValue ? $"已下载 {item.Percent}%" :
                item.Phase == LivePhase.Complete ? $"完成于 {item.Updated.LocalDateTime:HH:mm}" :
                item.Percent is > 0 ? $"剩余 {100 - item.Percent}%" : detail ?? "下载任务";
            Cursor = canSwitch ? Cursors.Hand : Cursors.Arrow;
            IsHitTestVisible = canSwitch;
            ToolTip = $"{item.Name} · {item.Caption}" + (item.Insight == null ? "" : "\n" + item.Insight) + (canSwitch ? "\n点击打开" : "");
            AutomationProperties.SetName(this, $"{item.Name} {_title.Text} {_status.Text} {_detail.Text}");
        }
    }
}
