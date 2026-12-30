using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace WinBar
{
    internal sealed class TodoWidget : StackPanel
    {
        private const string DragFormat = "WinBar.Todo";
        private readonly Action<int> _onCount;
        private readonly Action _takeKeyboard;
        private readonly TextBox _input;
        private readonly Button _date, _add;
        private Button? _retry;
        private readonly StackPanel _calendar = new(), _open = new(), _done = new();
        private readonly Button _doneHeader, _olderHeader;
        private readonly DispatcherTimer _clock = new() { Interval = TimeSpan.FromSeconds(30) };
        private DateOnly _today = DateOnly.FromDateTime(DateTime.Now);
        private DateOnly? _selected;
        private bool _month, _showDone, _showOlder, _editing;
        private DateOnly Anchor => _selected ?? _today;

        private static Brush Res(string key) => (Brush)Application.Current.FindResource(key);
        private static FontFamily Font(string key) => (FontFamily)Application.Current.FindResource(key);
        private static TextBlock Label(string text, string color = "Fg", double size = 13) => new()
        {
            Text = text, FontFamily = Font("UiFont"), FontSize = size, Foreground = Res(color),
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
        };
        private static Button Tap(object content, string tip, Action click)
        {
            var b = new Button
            {
                Content = content, ToolTip = tip, Style = (Style)Application.Current.FindResource("BarButton"),
                Cursor = Cursors.Hand, Padding = new Thickness(1, 0, 1, 0), FontSize = 12, MinHeight = 22
            };
            System.Windows.Automation.AutomationProperties.SetName(b, tip);
            b.Click += (_, _) => click();
            return b;
        }

        public TodoWidget(Action<int> onCount, Action takeKeyboard)
        {
            _onCount = onCount;
            _takeKeyboard = takeKeyboard;
            Margin = new Thickness(10, 0, 10, 8);
            Children.Add(_calendar);

            var editor = new DockPanel();
            _date = Tap("", "展开月历选择添加日期", () => { _month = !_month; Rebuild(); });
            _date.Foreground = Res("Accent");
            _date.MinWidth = 42;
            _add = Tap(Label("＋", "Accent", 17), "添加待办", Commit);
            _add.Width = 26;
            DockPanel.SetDock(_add, Dock.Right);
            editor.Children.Add(_add);
            editor.Children.Add(_date);
            var hint = Label("添加待办", "FgDim");
            hint.HorizontalAlignment = HorizontalAlignment.Left;
            hint.IsHitTestVisible = false;
            _input = new TextBox
            {
                Background = Brushes.Transparent, BorderThickness = new Thickness(0), Foreground = Res("Fg"),
                CaretBrush = Res("Accent"), FontFamily = Font("UiFont"), FontSize = 13,
                VerticalContentAlignment = VerticalAlignment.Center, MaxLength = 1024
            };
            _input.PreviewMouseLeftButtonDown += (_, _) => { if (!_input.IsKeyboardFocused) _takeKeyboard(); };
            _input.TextChanged += (_, _) => hint.Visibility = _input.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            _input.PreviewKeyDown += (_, e) =>
            {
                if (e.Key == Key.Enter) { e.Handled = true; Commit(); }
                if (e.Key == Key.Escape) { e.Handled = true; _input.Clear(); Keyboard.ClearFocus(); }
            };
            editor.Children.Add(new Grid { Margin = new Thickness(4, 0, 2, 0), Children = { hint, _input } });
            Children.Add(new Border { Background = Res("ControlBg"), CornerRadius = new CornerRadius(8),
                Height = 27, Child = editor, Margin = new Thickness(0, 3, 0, 3) });
            _olderHeader = Tap("", "查看更早的待办", () => { _showOlder = !_showOlder; Rebuild(); });
            _doneHeader = Tap("", "展开或收起已完成", () => { _showDone = !_showDone; Rebuild(); });
            Children.Add(_open);
            Children.Add(_doneHeader);
            Children.Add(_done);
            AllowDrop = true;
            _clock.Tick += (_, _) =>
            {
                var now = DateOnly.FromDateTime(DateTime.Now);
                if (_today == now) return;
                _today = now;
                Rebuild();
                GoogleAgenda.RefreshAutomatically();
            };
            SizeChanged += (_, e) =>
            {
                if (!_month && (e.PreviousSize.Width == 0 || e.PreviousSize.Width >= 263) != (e.NewSize.Width >= 263))
                    Rebuild();
            };
            Loaded += (_, _) =>
            {
                TodoStore.Changed += Rebuild;
                GoogleAgenda.Changed += OnSync;
                _clock.Start();
                Rebuild();
            };
            Unloaded += (_, _) =>
            {
                TodoStore.Changed -= Rebuild;
                GoogleAgenda.Changed -= OnSync;
                _clock.Stop();
            };
            Rebuild();
        }

        private void OnSync()
        {
            if (_retry != null)
            {
                _retry.IsEnabled = !GoogleAgenda.Busy;
                _retry.Content = GoogleAgenda.Busy ? Label("正在连接…", "FgDim", 11) : Label("同步失败 · 重新连接", "Danger", 11);
            }
            if (!_editing) Rebuild();
        }

        private void Commit()
        {
            string text = _input.Text.Trim();
            if (text.Length == 0) { _takeKeyboard(); _input.Focus(); return; }
            bool upload = GoogleAccount.Connected;
            if (!TodoStore.Add(text, Anchor, upload))
            {
                MessageBox.Show("无法保存待办，请检查数据目录。输入内容已保留。", "WinBar");
                return;
            }
            _input.Clear();
            if (upload) _ = GoogleAgenda.SendPending();
        }

        private void CheckSaved(bool saved)
        {
            if (saved) return;
            Rebuild();
            MessageBox.Show("未能保存更改，请检查数据目录后重试。", "WinBar");
        }

        // A click on a date changes the draft's date. Only Enter or + submits it.
        public void PointerDown()
        {
            if (_input.IsKeyboardFocused && !_input.IsMouseOver) OnOutsideClick();
        }
        public void OnOutsideClick()
        {
            if (_input.IsKeyboardFocused) Keyboard.ClearFocus();
        }

        private void SelectDay(DateOnly? date)
        {
            _selected = date == _today ? null : date;
            _month = false;
            Rebuild();
        }

        internal static DateOnly Monday(DateOnly day) => day.AddDays(-((int)day.DayOfWeek + 6) % 7);
        private static int DaysAhead => Math.Clamp(App.Config.TodoDaysAhead, 0, 30);
        internal static bool InRange(DateOnly? day, DateOnly today, DateOnly? selected, int daysAhead) =>
            selected.HasValue ? day == selected : day == null || (day >= today && day <= today.AddDays(daysAhead));

        private void RangeMenu()
        {
            var menu = new ContextMenu { Placement = PlacementMode.MousePoint };
            foreach (int days in new[] { 0, 1, 2, 3, 7, 14, 30 })
            {
                var option = new MenuItem
                {
                    Header = days == 0 ? "仅今天" : days == 1 ? "今天和明天" : $"今天和未来 {days} 天",
                    IsChecked = days == DaysAhead
                };
                option.Click += (_, _) =>
                {
                    App.Config.TodoDaysAhead = days;
                    App.Config.Save();
                    SelectDay(null);
                };
                menu.Items.Add(option);
            }
            menu.IsOpen = true;
        }

        private void BuildCalendar(HashSet<DateOnly> marked, int countOpen)
        {
            _calendar.Children.Clear();
            var head = new DockPanel();
            void Place(Button button, Dock side, double width)
            {
                button.Width = width;
                DockPanel.SetDock(button, side);
                head.Children.Add(button);
            }
            void Step(int sign)
            {
                _selected = _month ? Anchor.AddMonths(sign) : Anchor.AddDays(7 * sign);
                Rebuild();
            }
            Place(Tap(Label("›", "Fg", 18), _month ? "下个月" : "下一周", () => Step(1)), Dock.Right, 22);
            Place(Tap(Label("‹", "Fg", 18), _month ? "上个月" : "上一周", () => Step(-1)), Dock.Right, 22);
            if (_selected != null)
                Place(Tap(Label("近期", "Accent", 11), "回到默认日期范围", () => SelectDay(null)), Dock.Right, 32);
            else
                Place(Tap(Label(DaysAhead == 0 ? "仅今天" : $"今 + {DaysAhead} 天", "Accent", 11),
                    "调整待办和日程的显示范围", RangeMenu), Dock.Right, 56);
            var caption = Label(_month || _selected != null
                ? Anchor.ToString(Anchor.Year == _today.Year ? "M月" : "yy/M")
                : countOpen > 0 ? $"待办  {countOpen}" : "待办", "Fg", 13);
            caption.FontWeight = FontWeights.SemiBold;
            var arrow = Label(_month ? "\uE70E" : "\uE70D", "FgDim", 9);
            arrow.FontFamily = Font("IconFont");
            arrow.Margin = new Thickness(3, 1, 0, 0);
            var toggle = Tap(new StackPanel { Orientation = Orientation.Horizontal, Children = { caption, arrow } },
                _month ? "收起月历" : "展开月历", () => { _month = !_month; Rebuild(); });
            toggle.HorizontalAlignment = HorizontalAlignment.Left;
            toggle.Padding = new Thickness(3, 0, 0, 0);
            head.Children.Add(toggle);
            _calendar.Children.Add(head);

            const string weekdays = "一二三四五六日";
            bool inline = !_month && (ActualWidth == 0 || ActualWidth >= 263);
            if (!inline)
            {
                var week = new UniformGrid { Columns = 7 };
                foreach (char c in weekdays) week.Children.Add(Label(c.ToString(), "FgDim", 11));
                _calendar.Children.Add(week);
            }
            var days = new UniformGrid { Columns = 7 };
            var first = new DateOnly(Anchor.Year, Anchor.Month, 1);
            var start = Monday(_month ? first : Anchor);
            int count = _month ? ((first.AddMonths(1).DayNumber - start.DayNumber + 6) / 7) * 7 : 7;
            for (int i = 0; i < count; i++)
            {
                DateOnly d = start.AddDays(i);
                bool today = d == _today, selected = d == _selected, strong = today || selected;
                var number = Label(d.Day.ToString(), strong ? "OnAccent" : _month && d.Month != Anchor.Month ? "FgDim" : "Fg", 12);
                var disk = new Border
                {
                    Width = 20, Height = 20, CornerRadius = new CornerRadius(10), Child = number,
                    HorizontalAlignment = HorizontalAlignment.Center, Background = strong ? Res(today ? "Danger" : "Accent") : Brushes.Transparent
                };
                var dot = new Ellipse { Height = 3, Width = 3, Margin = new Thickness(0, 1, 0, 1),
                    Fill = marked.Contains(d) ? Res("Accent") : Brushes.Transparent };
                var date = new StackPanel { Children = { disk, dot } };
                FrameworkElement face = date;
                if (inline)
                {
                    var day = Label(weekdays[i].ToString(), "FgDim", 10.5);
                    day.Margin = new Thickness(0, 0, 2, 5);
                    face = new StackPanel { Orientation = Orientation.Horizontal, Children = { day, date } };
                }
                var cell = Tap(face, d.ToString("yyyy年M月d日"), () => SelectDay(d));
                cell.Padding = new Thickness(0);
                days.Children.Add(cell);
            }
            _calendar.Children.Add(days);
        }

        private (string Title, string Foreground, string Background) DateLabel(DateOnly? day) =>
            (day?.DayNumber - _today.DayNumber) switch
            {
                0 => ("今天", "OnAccent", "TodayBg"),
                1 => ("明天", "TomorrowFg", "TomorrowBg"),
                2 => ("后天", "DayAfterFg", "DayAfterBg"),
                _ => (day?.ToString("M/d") ?? "未定", "Fg", "ControlBg")
            };

        private FrameworkElement Stamp(DateOnly? day)
        {
            var (title, foreground, background) = DateLabel(day);
            var text = Label(title, foreground, 11);
            if (background == "ControlBg") text.Opacity = 0.78;
            else text.FontFamily = Font("UiFontMedium");
            return new Border
            {
                Width = 38, Height = 19, CornerRadius = new CornerRadius(6), VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, 0, 7, 0), Background = Res(background), Child = text,
                ToolTip = day?.ToString("yyyy年M月d日") ?? "没有日期"
            };
        }

        private void Rebuild()
        {
            // Refreshes and queue mutations must not detach an active editor or its draft.
            if (_editing) return;
            _open.Children.Clear();
            _done.Children.Clear();
            var all = TodoStore.Items.Concat(GoogleAgenda.Tasks).ToList();
            var pending = all.Where(i => !i.Done).ToList();
            var events = GoogleAgenda.Events;
            var open = pending.Where(i => InRange(i.Day, _today, _selected, DaysAhead)).ToList();
            BuildCalendar(pending.Where(i => i.Day.HasValue).Select(i => i.Day!.Value).Concat(events.Select(e => e.Day)).ToHashSet(), open.Count);
            _date.Content = DateLabel(Anchor).Title;
            _date.ToolTip = $"{Anchor:yyyy年M月d日} · 展开月历选择添加日期";
            _input.ToolTip = (GoogleAccount.Connected ? "保存到 Google Tasks 默认列表" : "保存在此电脑")
                + " · WinBar 当天 12:00 提醒";
            _retry = null;
            if (TodoStore.LoadError is { } loadError)
                _open.Children.Add(Tap(Label("本地待办已暂停 · 重新读取", "Danger", 11), loadError, TodoStore.RetryLoad));
            else if (TodoStore.Recovered)
                _open.Children.Add(Label("本地待办已从上次备份恢复", "Warning", 11));
            if (GoogleAgenda.PendingChanges > 0)
            {
                bool conflict = GoogleAgenda.Changes.Any(c => c.Conflict(GoogleAgenda.Remote(c.Id)));
                var count = GoogleAgenda.PendingChanges;
                var label = conflict ? $"改动有冲突 · 核对 {count} 项" : $"改动待同步 {count} 项 · 核对";
                _open.Children.Add(Tap(Label(label, conflict ? "Danger" : "Warning", 11),
                    "查看修改和删除操作，处理冲突或撤销未同步的更改", ReviewChanges));
            }
            if ((GoogleAgenda.QueueError ?? GoogleAgenda.Error) is { } error)
            {
                var warning = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Center };
                if (GoogleAccount.Connected)
                {
                    _retry = Tap(Label("同步失败 · 重新连接", "Danger", 11), error, () => _ = GoogleAgenda.Refresh());
                    warning.Children.Add(_retry);
                }
                warning.Children.Add(Tap(Label("账号设置", "FgDim", 11), error, () => SettingsWindow.ShowSettings("Google 日历")));
                _open.Children.Add(warning);
            }
            var visibleEvents = events.Where(e => InRange(e.Day, _today, _selected, DaysAhead)).ToList();
            var days = open.Select(i => i.Day).Concat(visibleEvents.Select(e => (DateOnly?)e.Day)).Distinct().OrderBy(d => d ?? DateOnly.MaxValue);
            foreach (var day in days)
            {
                foreach (var item in open.Where(i => i.Day == day)) _open.Children.Add(Row(item));
                foreach (var meeting in visibleEvents.Where(e => e.Day == day)) _open.Children.Add(MeetingRow(meeting));
            }
            if (GoogleAccount.Connected && (!GoogleAgenda.CalendarLoaded(Anchor) ||
                _selected == null && !GoogleAgenda.CalendarLoaded(_today.AddDays(DaysAhead))))
                _open.Children.Add(Label(_selected != null ? "该日的日历活动尚未加载" : "当前范围的日历活动尚未加载完整", "FgDim", 11));
            if (open.Count == 0 && visibleEvents.Count == 0 && TodoStore.LoadError == null)
                _open.Children.Add(Label(_selected == null ? "近期没有待办" : "这一天没有待办", "FgDim", 12));
            var older = pending.Where(i => i.Day < _today).OrderByDescending(i => i.Day).ToList();
            if (_selected == null && older.Count > 0)
            {
                _olderHeader.Content = $"更早的待办  {older.Count}  {(_showOlder ? "⌃" : "⌄")}";
                _open.Children.Add(_olderHeader);
                if (_showOlder) foreach (var i in older) _open.Children.Add(Row(i));
            }
            var done = all.Where(i => i.Done && (_selected == null || i.Day == _selected)).OrderByDescending(i => i.DoneAt).ToList();
            _doneHeader.Visibility = done.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            _doneHeader.Content = $"已完成  {done.Count}  {(_showDone ? "⌃" : "⌄")}";
            _doneHeader.Foreground = Res("FgDim");
            if (_showDone) foreach (var item in done) _done.Children.Add(Row(item));
            _onCount(open.Count);
        }

        private FrameworkElement MeetingRow(GoogleAgenda.Meeting e)
        {
            var row = new DockPanel { Margin = new Thickness(6, 5, 6, 5), Background = Brushes.Transparent, ToolTip = "Google 日历 · " + e.Title };
            row.Children.Add(Stamp(e.Day));
            row.Children.Add(new Border { Background = Res("Accent"), Width = 3, CornerRadius = new CornerRadius(2), Margin = new Thickness(7, 1, 16, 1) });
            var label = Label((e.Time ?? "全天") + "  " + e.Title);
            label.HorizontalAlignment = HorizontalAlignment.Left;
            label.TextWrapping = TextWrapping.Wrap;
            row.Children.Add(label);
            if (Uri.TryCreate(e.Link, UriKind.Absolute, out var link) && link.Scheme == "https" && link.Host.EndsWith(".google.com", StringComparison.OrdinalIgnoreCase))
            {
                row.Cursor = Cursors.Hand;
                row.MouseLeftButtonUp += (_, _) => AppLauncher.Open(link.AbsoluteUri);
            }
            return row;
        }

        #region Items
        private void ChangeDate(TodoStore.Item item, FrameworkElement target)
        {
            if (item.Pending && GoogleAgenda.Busy) return;
            var calendar = new Calendar
            {
                SelectedDate = item.Day?.ToDateTime(TimeOnly.MinValue),
                DisplayDate = (item.Day ?? _today).ToDateTime(TimeOnly.MinValue),
                FirstDayOfWeek = DayOfWeek.Monday
            };
            var popup = new Popup { PlacementTarget = target, Placement = PlacementMode.Bottom,
                AllowsTransparency = true, StaysOpen = false, Child = calendar };
            calendar.SelectedDatesChanged += (_, _) =>
            {
                if (calendar.SelectedDate is not DateTime value) return;
                popup.IsOpen = false;
                var day = DateOnly.FromDateTime(value);
                if (item.Day == day || item.Pending && GoogleAgenda.Busy) return;
                if (item.GoogleId != null) CheckSaved(GoogleAgenda.Update(item, day: day));
                else if (TodoStore.Items.Contains(item)) CheckSaved(TodoStore.Reschedule(item, day));
            };
            target.Unloaded += (_, _) => popup.IsOpen = false;
            popup.IsOpen = true;
        }

        private void ReviewChanges()
        {
            if (GoogleAgenda.Busy)
            {
                MessageBox.Show("同步正在进行，请稍后核对。", "WinBar");
                return;
            }
            var menu = new ContextMenu { Placement = PlacementMode.MousePoint };
            foreach (var change in GoogleAgenda.Changes)
            {
                var remote = GoogleAgenda.Remote(change.Id);
                bool conflict = change.Conflict(remote);
                var entry = new MenuItem { Header = (conflict ? "冲突 · " : "") +
                    (change.Desired == null ? "待删除 · " : "待修改 · ") + (change.Desired ?? change.Original).Text };
                entry.Click += (_, _) =>
                {
                    static string Describe(TodoStore.Item? item) => item == null ? "删除" :
                        $"{item.Text}  {item.Day:yyyy-MM-dd}  {(item.Done ? "已完成" : "未完成")}";
                    string detail = $"本机操作：{Describe(change.Desired)}\n云端记录：{(remote == null ? "未找到" : Describe(remote))}\n\n";
                    if (conflict && remote != null)
                    {
                        var choice = MessageBox.Show(detail + "是：在最新云端记录上应用本机操作。\n否：放弃本机改动。\n取消：稍后核对。",
                            "待办修改冲突", MessageBoxButton.YesNoCancel, MessageBoxImage.Question, MessageBoxResult.Cancel);
                        if (choice != MessageBoxResult.Cancel)
                            CheckSaved(GoogleAgenda.Resolve(change, choice == MessageBoxResult.Yes ? remote : null));
                    }
                    else if (MessageBox.Show(detail + "要放弃这条待同步的操作吗？已在云端生效的操作无法撤销。",
                        "核对待办", MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.Cancel) == MessageBoxResult.OK)
                        CheckSaved(GoogleAgenda.Resolve(change, null));
                };
                menu.Items.Add(entry);
            }
            menu.IsOpen = true;
        }

        private void Review(TodoStore.Item item)
        {
            if (GoogleAgenda.Busy || !TodoStore.Items.Contains(item)) return;
            var decision = MessageBox.Show("无法确认这条待办在 Google 中的对应记录。请先核对 Google Tasks。\n\n" +
                "是：作为独立的新任务上传，可能产生重复。\n否：仅保留在本机，停止上传。\n取消：稍后处理。\n\n" + item.Text,
                "核对待办", MessageBoxButton.YesNoCancel, MessageBoxImage.Question, MessageBoxResult.Cancel);
            if (decision == MessageBoxResult.Cancel || GoogleAgenda.Busy || !GoogleAccount.Connected ||
                item.State != TodoStore.Upload.Review || !TodoStore.Items.Contains(item)) return;
            try
            {
                TodoStore.SetStates(new() { [item] = decision == MessageBoxResult.Yes ? TodoStore.Upload.New : TodoStore.Upload.Local });
                if (decision == MessageBoxResult.Yes) _ = GoogleAgenda.SendPending();
            }
            catch (System.IO.IOException) { CheckSaved(false); }
        }

        private FrameworkElement Row(TodoStore.Item item)
        {
            // Round check button; filled blue with a white tick when done.
            var ring = new Ellipse { Width = 18, Height = 18, StrokeThickness = 1.5 };
            var tick = new Path
            {
                Data = Geometry.Parse("M 5,9.4 L 7.9,12.2 L 13.2,6.4"), Stroke = Brushes.White, StrokeThickness = 1.8,
                StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round, StrokeLineJoin = PenLineJoin.Round,
            };
            var check = new Grid { Width = 18, Height = 18, Background = Brushes.Transparent, Cursor = Cursors.Hand, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 1, 10, 0), Children = { ring, tick } };

            var text = new TextBlock
            {
                Text = item.Text, FontFamily = Font("UiFont"), FontSize = 13, TextWrapping = TextWrapping.Wrap,
                VerticalAlignment = VerticalAlignment.Center, LineHeight = 19,
            };
            var delete = new TextBlock
            {
                Style = (Style)Application.Current.FindResource("Glyph"), Text = "", FontSize = 10, Foreground = Res("FgDim"),
                VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(8, 4, 2, 0), Opacity = 0, Cursor = Cursors.Hand,
                ToolTip = "删除",
            };
            var grid = new Grid
            {
                ColumnDefinitions = { new ColumnDefinition { Width = GridLength.Auto }, new ColumnDefinition(), new ColumnDefinition { Width = GridLength.Auto } },
            };
            Grid.SetColumn(text, 1);
            Grid.SetColumn(delete, 2);
            grid.Children.Add(check);
            grid.Children.Add(text);
            grid.Children.Add(delete);
            bool cloud = item.GoogleId != null;
            bool queued = item.Pending || item.GoogleId is { } id && GoogleAgenda.Pending(id);
            bool review = item.State == TodoStore.Upload.Review;
            string status = cloud && queued ? "改动已存到本机，待同步到 Google Tasks"
                : cloud ? (GoogleAgenda.Error == null ? "已同步到 Google Tasks" : "Google Tasks 缓存 · 同步异常")
                : review ? "需要核对 Google Tasks，已暂停上传" : queued ? "待上传 · 同步时自动重试" : "仅此电脑";
            // Share the existing trailing space with the hover-only delete button.
            var sync = new TextBlock
            {
                Style = (Style)Application.Current.FindResource("Glyph"),
                Text = queued ? "\uE895" : cloud ? "\uE753" : "\uE7F8",
                FontSize = 12, Margin = new Thickness(6, 3, 1, 0), VerticalAlignment = VerticalAlignment.Top,
                Foreground = Res(queued ? "Warning" : cloud ? GoogleAgenda.Error == null ? "Accent" : "Warning" : "FgDim"),
                IsHitTestVisible = false
            };
            System.Windows.Automation.AutomationProperties.SetName(sync, status);
            Grid.SetColumn(sync, 2);
            grid.Children.Add(sync);
            var stamp = Stamp(item.Day);
            if (!item.Done)
            {
                stamp.ToolTip = $"{stamp.ToolTip} · 点击改期";
                stamp.Cursor = Cursors.Hand;
                stamp.MouseLeftButtonDown += (_, e) => e.Handled = true;
                stamp.MouseLeftButtonUp += (_, e) => { e.Handled = true; ChangeDate(item, stamp); };
            }
            var body = new DockPanel { Children = { stamp } };
            if (review && !item.Done)
            {
                var resolve = Tap(Label("核对", "Warning", 11), status, () => Review(item));
                DockPanel.SetDock(resolve, Dock.Right);
                body.Children.Add(resolve);
            }
            body.Children.Add(grid);
            var row = new Border { Padding = new Thickness(6, 3, 6, 3), CornerRadius = new CornerRadius(8), Background = Brushes.Transparent, Child = body, Tag = item,
                ToolTip = status };
            bool Uploading() => item.Pending && GoogleAgenda.Busy;

            void Paint(bool done)
            {
                ring.Stroke = done ? Res("Accent") : Res("FgFaint");
                ring.Fill = done ? Res("Accent") : Brushes.Transparent;
                tick.Visibility = done ? Visibility.Visible : Visibility.Collapsed;
                text.Foreground = done ? Res("FgDim") : Res("Fg");
                text.TextDecorations = done ? TextDecorations.Strikethrough : null;
            }
            Paint(item.Done);

            row.MouseEnter += (s, e) => { row.Background = Res("Hover"); delete.Opacity = 1; sync.Opacity = 0; };
            row.MouseLeave += (s, e) => { row.Background = Brushes.Transparent; delete.Opacity = 0; sync.Opacity = 1; };
            delete.MouseLeftButtonUp += (s, e) =>
            {
                e.Handled = true;
                if (Uploading()) return;
                if (!cloud) CheckSaved(TodoStore.Remove(item));
                else if (MessageBox.Show("同步时从 Google Tasks 和日历中删除这条待办？", "删除待办",
                    MessageBoxButton.OKCancel) == MessageBoxResult.OK) CheckSaved(GoogleAgenda.Update(item, delete: true));
            };

            // Ticking: shown done at once, then it fades and folds away (a second click in between undoes it).
            System.Windows.Threading.DispatcherTimer? pending = null;
            check.MouseLeftButtonDown += (s, e) => e.Handled = true;
            check.MouseLeftButtonUp += (s, e) =>
            {
                e.Handled = true;
                if (Uploading()) return;
                if (cloud)
                {
                    CheckSaved(GoogleAgenda.Update(item, done: !item.Done));
                    return;
                }
                if (item.Done || item.Pending) { CheckSaved(TodoStore.SetDone(item, !item.Done)); return; }
                if (pending != null) { pending.Stop(); pending = null; Paint(false); return; }
                Paint(true);
                pending = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(900) };
                pending.Tick += (s2, e2) =>
                {
                    pending!.Stop();
                    pending = null;
                    var fade = new DoubleAnimation(0, TimeSpan.FromMilliseconds(250));
                    fade.Completed += (s3, e3) => { if (TodoStore.Items.Contains(item)) CheckSaved(TodoStore.SetDone(item, true)); };
                    row.BeginAnimation(OpacityProperty, fade);
                };
                pending.Start();
            };

            // Double click edits the text in place.
            text.MouseLeftButtonDown += (s, e) =>
            {
                if (e.ClickCount < 2 || item.Done || Uploading()) return;
                e.Handled = true;
                Edit(row, grid, text, item);
            };

            if (!item.Done && !cloud) EnableReorder(row, item);
            return row;
        }

        private void Edit(Border row, Grid grid, TextBlock text, TodoStore.Item item)
        {
            if (_editing) return;
            _editing = item.Editing = true;
            var box = new TextBox
            {
                Text = item.Text, Background = Brushes.Transparent, BorderThickness = new Thickness(0), Foreground = Res("Fg"),
                CaretBrush = Res("Accent"), FontFamily = Font("UiFont"), FontSize = 13, TextWrapping = TextWrapping.Wrap,
                Padding = new Thickness(0), VerticalAlignment = VerticalAlignment.Center, MaxLength = 1024,
            };
            Grid.SetColumn(box, 1);
            text.Visibility = Visibility.Collapsed;
            grid.Children.Add(box);
            bool done = false;
            void Finish(bool save)
            {
                if (done) return;
                done = true;
                if (save && box.Text.Trim() is { Length: > 0 } value && value != item.Text)
                {
                    box.IsReadOnly = true;
                    bool ok = item.GoogleId == null ? TodoStore.Rename(item, value) : GoogleAgenda.Update(item, title: value);
                    if (!ok)
                    {
                        box.IsReadOnly = false;
                        MessageBox.Show("改名未保存，输入内容已保留。按回车重试，或按 Esc 放弃。", "WinBar");
                        _takeKeyboard();
                        box.Focus();
                        done = false;
                        return;
                    }
                }
                _editing = item.Editing = false;
                Rebuild();
                if (item.Pending) _ = GoogleAgenda.SendPending();
            }
            box.PreviewKeyDown += (s, e) =>
            {
                if (e.Key == Key.Enter) { e.Handled = true; Finish(true); }
                else if (e.Key == Key.Escape) { e.Handled = true; Finish(false); }
            };
            box.LostKeyboardFocus += (s, e) => Finish(true);
            _takeKeyboard();
            box.Focus();
            Keyboard.Focus(box);
            box.SelectAll();
        }

        /// <summary>Press and drag an open item up or down to reorder.</summary>
        private void EnableReorder(Border row, TodoStore.Item item)
        {
            Point down = default;
            bool pressed = false;
            row.MouseLeftButtonDown += (s, e) => { if (e.Handled) return; down = e.GetPosition(this); pressed = true; };
            row.MouseLeftButtonUp += (s, e) => pressed = false;
            row.MouseMove += (s, e) =>
            {
                if (!pressed || e.LeftButton != MouseButtonState.Pressed) return;
                if (Math.Abs(e.GetPosition(this).Y - down.Y) < 6) return;
                pressed = false;
                row.Opacity = 0.4;
                try { DragDrop.DoDragDrop(row, new DataObject(DragFormat, item), DragDropEffects.Move); }
                finally { row.Opacity = 1; }
            };
            row.AllowDrop = true;
            row.DragOver += (s, e) =>
            {
                e.Effects = e.Data.GetDataPresent(DragFormat) ? DragDropEffects.Move : DragDropEffects.None;
                e.Handled = true;
            };
            row.Drop += (s, e) =>
            {
                e.Handled = true;
                if (e.Data.GetData(DragFormat) is not TodoStore.Item moved || moved == item || moved.Day != item.Day) return;
                // Dropped on the lower half: after this item.
                bool after = e.GetPosition(row).Y > row.ActualHeight / 2;
                var open = TodoStore.Open.ToList();
                int i = open.IndexOf(item) + (after ? 1 : 0);
                CheckSaved(TodoStore.Move(moved, i < open.Count ? (open[i] == moved ? (i + 1 < open.Count ? open[i + 1] : null) : open[i]) : null));
            };
        }

        #endregion
    }
}
