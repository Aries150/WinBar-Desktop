using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Microsoft.Win32;

namespace WinBar;

internal partial class CodexQuotaWidget : Grid
{
    internal const double PanelHeight = 150;
    private readonly CodexQuotaReader _reader;
    private readonly DispatcherTimer _timer = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMinutes(1) };
    private readonly DispatcherTimer _feedback = new(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(5) };
    private CancellationTokenSource? _session;
    private QuotaSnapshot _snapshot = QuotaSnapshot.Initial;
    private bool _expanded, _week = true, _narrow;
    internal event Action<QuotaSnapshot, DateTimeOffset>? SummaryChanged;
    private bool _daily, _month, _pendingTokenRead, _pendingManual;
    private object? _request;

    public CodexQuotaWidget() : this(CodexQuotaReader.Shared) { }

    internal CodexQuotaWidget(CodexQuotaReader reader)
    {
        _reader = reader;
        InitializeComponent();
        Height = PanelHeight;
        _timer.Tick += (_, _) => _ = RefreshAsync();
        _feedback.Tick += (_, _) => ClearFeedback();
        Chart.SelectionChanged += ShowReading;
        Badge.SizeChanged += (_, _) => PositionReading();
        Inspector.SizeChanged += (_, _) => PositionReading();
        Loaded += (_, _) =>
        {
            SystemEvents.SessionSwitch += SessionChanged;
            Sync();
        };
        Unloaded += (_, _) =>
        {
            SystemEvents.SessionSwitch -= SessionChanged;
            Stop();
        };
        IsVisibleChanged += (_, _) => Sync();
        SizeChanged += (_, _) => LayoutForWidth();
        ShowSnapshot(QuotaSnapshot.Initial, DateTimeOffset.UtcNow);
    }

    internal void SetExpanded(bool expanded)
    {
        _expanded = expanded;
        Sync();
    }

    private void SessionChanged(object sender, SessionSwitchEventArgs e)
    {
        if (e.Reason is SessionSwitchReason.SessionLock or SessionSwitchReason.SessionUnlock)
            Dispatcher.InvokeAsync(Sync, DispatcherPriority.Background);
    }

    private void Sync()
    {
        if (!_expanded || !IsLoaded || !IsVisible || TodoReminder.Locked || App.Config.PresentationPrivacy ||
            App.Config.HideCodexQuota || App.Exiting)
        {
            Stop();
            return;
        }
        if (_session != null) return;
        _session = new();
        ShowSnapshot(_snapshot, DateTimeOffset.UtcNow);
        _timer.Start();
        _ = RefreshAsync();
    }

    private void Stop()
    {
        _pendingTokenRead = _pendingManual = false;
        ClearFeedback();
        Chart.ClearSelection();
        _timer.Stop();
        _request = null;
        var session = _session;
        _session = null;
        session?.Cancel();
        session?.Dispose();
    }

    internal bool Polling => _timer.IsEnabled;
    internal TimeSpan Interval => _timer.Interval;
    internal bool Refreshing => _request != null;

    private void RefreshClick(object sender, RoutedEventArgs e)
    {
        if (_session == null || !RefreshButton.IsEnabled) return;
        ClearFeedback();
        RefreshButton.IsEnabled = false;
        RefreshButton.ToolTip = "正在刷新…";
        AutomationProperties.SetItemStatus(RefreshButton, "正在刷新");
        if (SystemParameters.ClientAreaAnimation)
            RefreshRotation.BeginAnimation(RotateTransform.AngleProperty,
                new DoubleAnimation(0, 360, TimeSpan.FromMilliseconds(800)) { RepeatBehavior = RepeatBehavior.Forever });
        if (Refreshing) _pendingManual = true;
        else _ = RefreshAsync(manual: true);
    }

    private void ClearFeedback()
    {
        _feedback.Stop();
        RefreshRotation.BeginAnimation(RotateTransform.AngleProperty, null);
        RefreshButton.IsEnabled = true;
        RefreshButton.ToolTip = "立即刷新本地记录";
        AutomationProperties.SetItemStatus(RefreshButton, "");
        RefreshArrow.Visibility = Visibility.Visible;
        RefreshCheck.Visibility = RefreshWarning.Visibility = FreshDot.Visibility = RefreshNote.Visibility = Visibility.Collapsed;
        FreshDot.BeginAnimation(OpacityProperty, null);
    }

    private void Feedback(bool success, bool changed, DateTimeOffset now)
    {
        ClearFeedback();
        string note = !success ? "读取不完整" : changed ? "已刷新" : "无新记录";
        RefreshArrow.Visibility = Visibility.Collapsed;
        if (success) RefreshCheck.Visibility = Visibility.Visible;
        else RefreshWarning.Visibility = Visibility.Visible;
        RefreshButton.ToolTip = $"{now.LocalDateTime:HH:mm:ss}　{note}\n点击重新读取本地记录";
        AutomationProperties.SetItemStatus(RefreshButton, note);
        RefreshNote.Text = note;
        RefreshNote.Foreground = (Brush)FindResource(success ? "FgDim" : "Warning");
        if (ActualWidth >= 278) RefreshNote.Visibility = Visibility.Visible;
        if (success)
        {
            FreshDot.Visibility = Visibility.Visible;
            if (SystemParameters.ClientAreaAnimation)
                FreshDot.BeginAnimation(OpacityProperty, new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(600))
                    { BeginTime = TimeSpan.FromMilliseconds(4400) });
        }
        _feedback.Start();
    }

    internal async Task RefreshAsync(bool manual = false)
    {
        if (_session == null || _request != null) return;
        var request = _request = new object();
        var before = _snapshot;
        var token = _session.Token;
        var ui = Dispatcher;
        void Preview(QuotaSnapshot partial) => ui.InvokeAsync(() =>
        {
            if (_request == request && !token.IsCancellationRequested)
                ShowSnapshot(partial, DateTimeOffset.UtcNow);
        }, DispatcherPriority.Background);
        QuotaSnapshot result;
        try
        {
            result = await _reader.ReadAsync(DateTimeOffset.UtcNow, Preview, token, includeArchived: _daily,
                includeMonth: _daily && _month, forceDiscovery: manual).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
        catch (Exception)
        {
            // A broken log or unavailable directory must not take down the desktop or the notification feed.
            result = new([], Unavailable: true);
        }
        if (token.IsCancellationRequested || ui.HasShutdownStarted) return;
        await ui.InvokeAsync(() =>
        {
            if (_request != request || token.IsCancellationRequested) return;
            _request = null;
            var now = DateTimeOffset.UtcNow;
            ShowSnapshot(result, now);
            bool follow = _pendingTokenRead && NeedsTokens(result);
            _pendingTokenRead = false;
            if (_pendingManual || follow)
            {
                bool force = _pendingManual || manual;
                _pendingManual = false;
                _ = RefreshAsync(force);
                return;
            }
            bool ok = !result.Missing && !result.Unavailable && (!_daily || !result.ArchiveUnavailable);
            bool changed = _daily ? !before.Days.SequenceEqual(result.Days) : before.Latest != result.Latest;
            if (manual || ok && changed && !before.Loading && (!_daily || before.Days.Length == result.Days.Length))
                Feedback(ok, changed, now);
        }, DispatcherPriority.Background);
    }

    private void DayClick(object sender, RoutedEventArgs e) => SelectRange(false);
    private void WeekClick(object sender, RoutedEventArgs e) => SelectRange(true);
    private void QuotaClick(object sender, RoutedEventArgs e) => SelectMode(false);
    private void TokenClick(object sender, RoutedEventArgs e) => SelectMode(true);
    private void TokenWeekClick(object sender, RoutedEventArgs e) => SelectTokenRange(false);
    private void TokenMonthClick(object sender, RoutedEventArgs e) => SelectTokenRange(true);

    private bool NeedsTokens(QuotaSnapshot snapshot) => _daily &&
        (!snapshot.ArchiveIncluded || snapshot.Days.Length < (_month ? TokenDay.Month : TokenDay.Week));

    private void SelectTokenRange(bool month)
    {
        if (month == _month) return;
        _month = month;
        PresentMode();
    }

    private void SelectMode(bool daily)
    {
        if (_daily == daily) return;
        _daily = daily;
        Chart.ClearSelection();
        PresentMode();
    }

    private void PresentMode()
    {
        ShowSnapshot(_snapshot, _displayTime);
        if (!NeedsTokens(_snapshot)) return;
        if (Refreshing) _pendingTokenRead = true;
        else _ = RefreshAsync();
    }

    private void SelectRange(bool week)
    {
        if (_week == week) return;
        _week = week;
        Chart.ClearSelection();
        ShowSnapshot(_snapshot, DateTimeOffset.UtcNow);
    }

    private void LayoutForWidth()
    {
        ShowLegend();
        RefreshNote.Visibility = _feedback.IsEnabled && ActualWidth >= 278 ? Visibility.Visible : Visibility.Collapsed;
        bool narrow = ActualWidth < 249;
        if (_narrow == narrow) return;
        _narrow = narrow;
        TimeRow.Height = new GridLength(narrow ? 36 : 25);
        Stamp.VerticalAlignment = narrow ? VerticalAlignment.Top : VerticalAlignment.Center;
        Reset.VerticalAlignment = narrow ? VerticalAlignment.Bottom : VerticalAlignment.Center;
        Reset.HorizontalAlignment = narrow ? HorizontalAlignment.Left : HorizontalAlignment.Right;
        Day.Content = narrow ? "24h" : "24 小时";
        Week.Content = narrow ? "7天" : "7 天";
        TokenWeek.Content = narrow ? "7天" : "7 天";
        TokenMonth.Content = narrow ? "30天" : "30 天";
        Day.Padding = Week.Padding = TokenWeek.Padding = TokenMonth.Padding =
            new Thickness(narrow ? 3 : 7, 0, narrow ? 3 : 7, 0);
        Caption.Text = narrow ? "额度" : "Codex 额度";
        TokenTab.Content = narrow ? "Token" : "每日 Token";
        QuotaTab.Padding = TokenTab.Padding = new Thickness(narrow ? 4 : 7, 0, narrow ? 4 : 7, 0);
        RefreshButton.Width = narrow ? 19 : 24;
        RefreshButton.Margin = new Thickness(narrow ? 2 : 5, 0, 0, 0);
        Swatch.Width = narrow ? 6 : 12;
        Used.FontSize = narrow ? 11 : 12;
        DisplayLabels(_snapshot.Status(_displayTime));
        ShortBalance.Visibility = !narrow && ShortBalance.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private DateTimeOffset _displayTime;

    private void ShowReading()
    {
        if (_daily || Chart.Selection is not { } reading)
        {
            Inspector.Visibility = Visibility.Collapsed;
            Balance.Visibility = _daily ? Visibility.Collapsed : Visibility.Visible;
            return;
        }
        Balance.Visibility = Visibility.Hidden;
        Inspector.Visibility = Visibility.Visible;
        ProbeDot.Fill = (Brush)FindResource(reading.Detail == null ? "Accent" : "Success");
        ProbeTime.Text = $"{reading.Time.LocalDateTime:M/d HH:mm}";
        ProbeLabel.Text = reading.Label;
        ProbeValue.Text = reading.Value;
        Present.Text = $"当前 {Remaining.Text}";
        PositionReading();
    }

    private void PositionReading()
    {
        if (Chart.Selection is not { } reading || Inspector.ActualWidth < 1) return;
        double room = Math.Max(0, Inspector.ActualWidth - Badge.ActualWidth);
        double left = Math.Clamp(reading.X - Badge.ActualWidth / 2, 0, room);
        BadgeOffset.X = left;
        Present.HorizontalAlignment = left > room / 2 ? HorizontalAlignment.Left : HorizontalAlignment.Right;
        Present.Visibility = Math.Max(left, room - left) >= 78 && Remaining.Text != "—" ? Visibility.Visible : Visibility.Hidden;
    }

    private void ShowLegend()
    {
        // On compact cards preserve the large balance and the used percentage.
        ResetLegend.Visibility = ActualWidth >= 270 && Chart.Legend.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        ResetLegend.ToolTip = Chart.LegendDetail;
        ResetCount.Text = Chart.Legend;
    }

    private void DisplayLabels(QuotaStatus status)
    {
        bool stale = status == QuotaStatus.Stale;
        Meaning.Text = status switch
        {
            QuotaStatus.Expired => _narrow ? "已过期" : "剩余 · 已过期",
            QuotaStatus.Stale when !_narrow => "剩余 · 旧快照",
            _ => _narrow ? "剩余" : "本周剩余"
        };
        Meaning.Foreground = (Brush)FindResource(status is QuotaStatus.Stale or QuotaStatus.Expired ? "Warning" : "FgDim");
        string update = stale && _narrow ? "旧快照" : "更新";
        Updated.Text = _snapshot.Latest is { } p ? $"{update} {p.Time.LocalDateTime:M/d HH:mm}" : "更新 —";
        Updated.Foreground = (Brush)FindResource(stale && _narrow ? "Warning" : "FgDim");
    }

    internal void ShowSnapshot(QuotaSnapshot snapshot, DateTimeOffset now)
    {
        _snapshot = snapshot;
        _displayTime = now;
        Tokens.Visibility = TokenRanges.Visibility = _daily ? Visibility.Visible : Visibility.Collapsed;
        Balance.Visibility = Times.Visibility = Chart.Visibility = Ranges.Visibility = _daily ? Visibility.Collapsed : Visibility.Visible;
        QuotaTab.Background = _daily ? Brushes.Transparent : (Brush)FindResource("SegmentOn");
        TokenTab.Background = _daily ? (Brush)FindResource("SegmentOn") : Brushes.Transparent;
        QuotaTab.Foreground = (Brush)FindResource(_daily ? "FgDim" : "Fg");
        TokenTab.Foreground = (Brush)FindResource(_daily ? "Fg" : "FgDim");
        Caption.FontWeight = _daily ? FontWeights.Normal : FontWeights.SemiBold;
        TokenTab.FontWeight = _daily ? FontWeights.SemiBold : FontWeights.Normal;
        AutomationProperties.SetItemStatus(QuotaTab, _daily ? "" : "已选中");
        AutomationProperties.SetItemStatus(TokenTab, _daily ? "已选中" : "");
        if (_daily) Tokens.Update(snapshot, now, _month);
        TokenWeek.Background = _month ? Brushes.Transparent : (Brush)FindResource("SegmentOn");
        TokenMonth.Background = _month ? (Brush)FindResource("SegmentOn") : Brushes.Transparent;
        TokenWeek.Foreground = (Brush)FindResource(_month ? "FgDim" : "Fg");
        TokenMonth.Foreground = (Brush)FindResource(_month ? "Fg" : "FgDim");
        AutomationProperties.SetItemStatus(TokenWeek, _month ? "" : "已选中");
        AutomationProperties.SetItemStatus(TokenMonth, _month ? "已选中" : "");
        Day.Background = _week ? Brushes.Transparent : (Brush)FindResource("SegmentOn");
        Week.Background = _week ? (Brush)FindResource("SegmentOn") : Brushes.Transparent;
        Day.Foreground = (Brush)FindResource(_week ? "FgDim" : "Fg");
        Week.Foreground = (Brush)FindResource(_week ? "Fg" : "FgDim");
        AutomationProperties.SetItemStatus(Day, _week ? "" : "已选中");
        AutomationProperties.SetItemStatus(Week, _week ? "已选中" : "");
        var status = snapshot.Status(now);
        var point = snapshot.Latest;
        bool usable = status is QuotaStatus.Ready or QuotaStatus.Stale;
        Remaining.Text = usable ? $"{point!.Value.Remaining:0.##}%" : "—";
        Used.Text = usable ? $"已用 {point!.Value.Used:0.##}%" : "已用 —";
        DisplayLabels(status);
        var five = snapshot.FiveHour;
        bool fiveValid = five is { } sample && sample.Time <= now && now - sample.Time < TimeSpan.FromHours(5) &&
            !(sample.Reset <= now);
        ShortBalance.Visibility = fiveValid && !_narrow ? Visibility.Visible : Visibility.Collapsed;
        ShortBalance.Text = fiveValid ? $"5h 剩 {five!.Value.Remaining:0.#}%" : "";
        ShortBalance.ToolTip = fiveValid ? QuotaSummary.Describe(five!.Value, now) : null;
        ShortBalance.Foreground = (Brush)FindResource(fiveValid && now - five!.Value.Time >= TimeSpan.FromMinutes(15) ? "Warning" : "FgDim");
        Remaining.ToolTip = QuotaSummary.Weekly(snapshot, now);
        SummaryChanged?.Invoke(snapshot, now);
        Updated.ToolTip = point is { } s ? $"本地记录时间  {s.Time.LocalDateTime:yyyy/M/d HH:mm:ss}\n不代表实时用量" : null;
        Reset.Text = status == QuotaStatus.Expired ? "等待新额度记录" :
            point?.Reset is { } reset && reset > now ? $"重置 {reset.LocalDateTime:M/d HH:mm}" : "重置时间未知";
        Reset.ToolTip = point is { } samplePoint ? QuotaSummary.Describe(samplePoint, now) : null;
        // At rollover invalidate the old balance immediately, even when no new event has arrived.
        double delay = point?.Reset is { } boundary && boundary > now
            ? Math.Clamp((boundary - now).TotalSeconds, 1, 60) : 60;
        if (five?.Reset is { } shortEnd && shortEnd > now) delay = Math.Min(delay, Math.Max(1, (shortEnd - now).TotalSeconds));
        var interval = TimeSpan.FromSeconds(delay);
        if (_timer.Interval != interval) _timer.Interval = interval;
        string? message = status switch
        {
            QuotaStatus.Loading => "正在读取本地额度…",
            QuotaStatus.Missing => "未找到 Codex 会话目录",
            QuotaStatus.Unavailable => "暂时无法读取额度",
            QuotaStatus.Empty => "近 7 天无周额度记录",
            _ => null
        };
        Chart.Update(snapshot.Points, now, _week, message);
        ShowLegend();
    }
}
