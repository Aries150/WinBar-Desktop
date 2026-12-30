using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;

namespace WinBar
{
    /// <summary>
    /// macOS System Settings–style window: sections on the left, grouped rows on rounded cards on the
    /// right. Every switch does what the matching menu item does; the lists that used to live only in
    /// config.json (games, not games) can be edited here.
    /// </summary>
    internal sealed partial class SettingsWindow : Window
    {
        private static SettingsWindow? _open;

        /// <summary>Opens the settings (or brings the open window forward), optionally at a section.</summary>
        public static void ShowSettings(string? section = null)
        {
            if (_open == null)
            {
                _open = new SettingsWindow();
                _open.Closed += (s, e) => _open = null;
                _open.Show();
            }
            if (_open.WindowState == WindowState.Minimized) _open.WindowState = WindowState.Normal;
            _open.Activate();
            if (section != null) _open.Select(section);
        }

        private static Brush Res(string key) => (Brush)Application.Current.FindResource(key);

        private readonly StackPanel _nav = new() { Margin = new Thickness(10, 0, 10, 10) };
        private readonly ScrollViewer _scroll = new() { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new Thickness(0, 0, 6, 0) };
        private readonly TextBlock _heading = new() { FontSize = 20, Margin = new Thickness(24, 0, 24, 12) };
        private readonly Dictionary<string, (string Glyph, Func<UIElement> Build)> _sections = new();
        private readonly List<RadioButton> _navButtons = new();
        private string _current = "";

        private SettingsWindow()
        {
            Title = "WinBar 设置";
            Width = 760;
            Height = Math.Clamp(SystemParameters.WorkArea.Height - 36, 420, 620);
            MinWidth = 640;
            MinHeight = 420;
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.CanResize;
            Background = Brushes.Transparent;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            FontFamily = (FontFamily)Application.Current.FindResource("UiFont");
            FontSize = 13;
            Foreground = Res("Fg");
            TextOptions.SetTextRenderingMode(this, TextRenderingMode.Grayscale);
            System.Windows.Shell.WindowChrome.SetWindowChrome(this, new System.Windows.Shell.WindowChrome
            {
                CaptionHeight = 0, ResizeBorderThickness = new Thickness(6), GlassFrameThickness = new Thickness(0), UseAeroCaptionButtons = false,
            });
            SourceInitialized += (s, e) => Acrylic.Apply(this, Theme.SheetTint, round: true, light: !Theme.Dark);
            PreviewKeyDown += (s, e) => { if (e.Key == Key.Escape && Keyboard.FocusedElement is not TextBox) Close(); };

            _sections["通用"] = ("", General);
            _sections["Dock 与顶栏"] = ("", DockAndBar);
            _sections["任务中心"] = ("\uE8FD", TasksPage);
            _sections["桌面"] = ("", Desktop);
            _sections["Google 日历"] = ("\uE787", CalendarSettings);
            GoogleAgenda.Changed += CalendarChanged;
            Closed += (_, _) => GoogleAgenda.Changed -= CalendarChanged;
            _sections["动态壁纸"] = ("", Wallpaper);
            _sections["游戏"] = ("", Games);
            _sections["隐私与提醒"] = ("\uE72E", PrivacyPage);
            _sections["诊断"] = ("\uE9D9", DiagnosticsPage);
            _sections["关于"] = ("", About);

            // Left: window buttons and the section list on a slightly darker sidebar.
            var lights = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(16, 16, 0, 18) };
            lights.Children.Add(Light("#FF5F57", "关闭", Close));
            lights.Children.Add(Light("#FEBC2E", "最小化", () => WindowState = WindowState.Minimized));
            lights.Children.Add(Light("#4D808080", null, null));
            foreach (var (name, (glyph, _)) in _sections)
            {
                var b = NavButton(name, glyph);
                _navButtons.Add(b);
                _nav.Children.Add(b);
            }
            var side = new DockPanel { Background = Res("ControlBg") };
            DockPanel.SetDock(lights, Dock.Top);
            side.Children.Add(lights);
            side.Children.Add(new ScrollViewer { Content = _nav, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });

            var right = new DockPanel();
            var head = new Border { Height = 56, Background = Brushes.Transparent, Child = _heading };
            _heading.VerticalAlignment = VerticalAlignment.Bottom;
            _heading.FontFamily = (FontFamily)Application.Current.FindResource("UiFontMedium");
            _heading.FontWeight = FontWeights.SemiBold;
            _heading.Margin = new Thickness(24, 0, 24, 6);
            DockPanel.SetDock(head, Dock.Top);
            right.Children.Add(head);
            right.Children.Add(_scroll);

            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(190) });
            grid.ColumnDefinitions.Add(new ColumnDefinition());
            Grid.SetColumn(right, 1);
            grid.Children.Add(side);
            grid.Children.Add(right);
            // Empty space anywhere moves the window, as in macOS.
            grid.MouseLeftButtonDown += (s, e) =>
            {
                if (e.OriginalSource is FrameworkElement fe && (fe is Panel || fe is Border) && e.ButtonState == MouseButtonState.Pressed)
                    try { DragMove(); } catch (InvalidOperationException) { }
            };
            Content = new Border { Background = Res("ControlBg"), Child = grid };

            Select("通用");
        }

        private void Select(string name)
        {
            if (!_sections.TryGetValue(name, out var section)) return;
            _current = name;
            _heading.Text = name;
            foreach (var b in _navButtons) b.IsChecked = (string)b.Tag == name;
            var page = section.Build();
            _scroll.Content = page;
            _scroll.ScrollToTop();
            Motion.SlideIn(page, forward: true);
        }

        /// <summary>Rebuilds the open section (after a change elsewhere on it).</summary>
        private void Reload() => Select(_current);

        #region Sections

        private void CalendarChanged()
        {
            if (_current == "Google 日历") Reload();
        }

        private UIElement CalendarSettings()
        {
            var page = Page();
            bool connected = GoogleAccount.Connected;
            bool busy = GoogleAgenda.Busy;
            bool configured = GoogleAccount.Configured;
            void Import()
            {
                var picker = new Microsoft.Win32.OpenFileDialog
                {
                    Title = "选择 Google 桌面应用 OAuth 客户端", Filter = "Google OAuth (*.json)|*.json"
                };
                if (picker.ShowDialog(this) != true) return;
                try { GoogleAccount.Import(picker.FileName); Reload(); }
                catch (Exception) { MessageBox.Show(this, "请使用 Google Cloud 下载的桌面应用客户端 JSON，并检查数据目录是否可写。", "导入失败"); }
            }
            void Disconnect()
            {
                if (GoogleAgenda.QueueError != null || GoogleAgenda.PendingChanges > 0)
                {
                    MessageBox.Show(this, GoogleAgenda.QueueError != null
                        ? "尚未能读取待同步修改。请先检查本机数据目录并重试，避免断开后丢失修改。"
                        : "还有未同步的修改。请先点“立即同步”，并在待办面板处理需要核对的项目，再断开账号。", "暂时无法断开");
                    return;
                }
                if (MessageBox.Show(this, "将移除此电脑上的登录凭据和日历缓存。Google 中的任务和日程会保留。", "断开 Google 账号",
                    MessageBoxButton.OKCancel) != MessageBoxResult.OK) return;
                try { GoogleAgenda.Disconnect(); }
                catch (Exception) { MessageBox.Show(this, "无法清除本机缓存，请检查数据目录权限。", "WinBar"); }
            }
            var actions = busy ? Buttons(("取消", GoogleAgenda.Cancel))
                : connected ? Buttons(("立即同步", () => _ = GoogleAgenda.Refresh()), ("断开", Disconnect))
                : Buttons(("登录 Google", () => _ = GoogleAgenda.Connect()));
            actions.IsEnabled = busy || configured;
            page.Children.Add(Card(Row("Google 账号", GoogleAgenda.Status, actions)));
            if (connected && GoogleAgenda.LastSync is { } succeeded && GoogleAgenda.ShowSyncDetail)
                page.Children.Add(Note($"上次成功同步　{succeeded:yyyy-MM-dd HH:mm}"));
            void SetTrigger(string? fileName)
            {
                if (GoogleAgenda.Busy) return;
                App.Config.SyncTriggerApp = fileName;
                App.Config.Save();
                GoogleAgenda.ConfigureAutoSync();
                Reload();
            }
            void ChooseTrigger()
            {
                var dialog = new Microsoft.Win32.OpenFileDialog
                {
                    Title = "选择自动同步要等待的托盘程序", Filter = "应用程序 (*.exe)|*.exe",
                };
                if (dialog.ShowDialog(this) != true) return;
                var file = Path.GetFileName(dialog.FileName);
                if (SyncPrerequisite.ProcessStem(file) != null) SetTrigger(file);
            }
            bool waiting = SyncPrerequisite.ProcessStem(App.Config.SyncTriggerApp) != null;
            var trigger = Buttons(("选择程序", ChooseTrigger), ("清除", waiting ? () => SetTrigger(null) : null));
            trigger.IsEnabled = !busy;
            page.Children.Add(Card(Row("自动同步", waiting
                ? "等待 " + App.Config.SyncTriggerApp + " 启动满 10 秒。程序退出后暂停，仍可手动同步。"
                : "默认直接同步。可选择需要等待的托盘程序，只记住文件名，不会启动程序。", trigger)));
            page.Children.Add(Note("连接后，WinBar 与 Google Tasks 默认列表双向同步。点待办左侧日期可改期，双击标题可改名。在 Google 日历中勾选“任务”即可查看。"));
            int local = TodoStore.Open.Count(i => !i.Pending);
            int queued = TodoStore.Open.Count(i => i.Pending);
            void Upload()
            {
                if (GoogleAgenda.Busy || !GoogleAccount.Connected) return;
                int count = TodoStore.Open.Count(i => !i.Pending);
                if (count == 0) { Reload(); return; }
                if (MessageBox.Show(this, $"将 {count} 条本机未完成待办的标题和日期同步到当前 Google 账号的默认任务列表？同日同名且一一对应的任务会直接关联。有歧义时会保留本机副本，等你确认。", "同步本机待办",
                    MessageBoxButton.OKCancel) == MessageBoxResult.OK) _ = GoogleAgenda.UploadLocal();
            }
            if (connected)
                page.Children.Add(Card(Row("待办同步", $"未完成 {GoogleAgenda.Tasks.Count(t => !t.Done)} · 待上传 {queued} · 待同步修改 {GoogleAgenda.PendingChanges} · 仅本机 {local}",
                    Buttons(("同步本机待办", local > 0 && !busy ? Upload : null)))));
            page.Children.Add(Note("云朵表示已同步，橙色箭头表示待上传，电脑表示仅本机。离线新增和修改会先保存在本机，恢复连接后重试。标有“核对”的项目需要你确认。"));
            page.Children.Add(Note("有日期的待办由 WinBar 在当天 12:00 提醒。错过中午时，当天再次运行会补提醒。Google 日历中的日程沿用原有提醒。"));
            var manual = new StackPanel { Visibility = Visibility.Collapsed };
            if (!connected && !busy)
            {
                PasswordBox Field(string label)
                {
                    var box = new PasswordBox { Width = 230, Padding = new Thickness(6, 4, 6, 4), MaxLength = 256,
                        Background = Res("ControlBg"), Foreground = Res("Fg"), BorderBrush = Res("Stroke"),
                        CaretBrush = Res("Accent") };
                    System.Windows.Automation.AutomationProperties.SetName(box, label);
                    return box;
                }
                var id = Field("客户端 ID");
                var secret = Field("客户端密钥");
                void Save()
                {
                    try { GoogleAccount.ImportDesktopClient(id.Password, secret.Password); Reload(); }
                    catch (Exception) { MessageBox.Show(this, "请检查桌面客户端 ID、完整密钥和数据目录写入权限。", "导入失败"); }
                    finally { id.Clear(); secret.Clear(); }
                }
                manual.Children.Add(Card(Row("客户端 ID", null, id), Row("客户端密钥", null, secret),
                    Row("仅限桌面应用", "凭据将使用当前 Windows 账号加密保存。", Buttons(("取消", Reload), ("保存客户端", Save)))));
            }
            page.Children.Add(Card(
                Row("桌面应用 OAuth 客户端", configured ? "已导入 · 使用当前 Windows 账号加密保存" : "可导入 JSON 文件或手动输入",
                    Buttons(("手动输入", connected || busy ? null : () => manual.Visibility = Visibility.Visible),
                            (configured ? "重新导入" : "导入 JSON", connected || busy ? null : Import))),
                Row("Google Cloud", "在同一项目中启用 Calendar API 和 Tasks API，创建“桌面应用”客户端。",
                    Buttons(("打开控制台", () => AppLauncher.Open("https://console.cloud.google.com/auth/clients"))))));
            page.Children.Add(manual);
            page.Children.Add(Note("如果应用处于测试阶段，请把登录账号加入测试用户。在系统浏览器完成授权后，WinBar 每 5 分钟刷新任务和主日历。日程只读，最多预览未来 30 天。点组件顶部的天数即可调整范围。"));
            page.Children.Add(Card(Row("在浏览器查看", "可在 Google 账号中撤销授权。",
                Buttons(("打开日历", () => AppLauncher.Open("https://calendar.google.com/")),
                        ("管理授权", () => AppLauncher.Open("https://myaccount.google.com/connections"))))));
            return page;
        }

        private UIElement General()
        {
            var page = Page();
            var look = Segments(new[] { "跟随系统", "浅色", "深色" }, Theme.Appearance switch { "light" => 1, "dark" => 2, _ => 0 },
                i => Theme.Set(i switch { 1 => "light", 2 => "dark", _ => "auto" }));
            var autostart = Switch(false, null);
            autostart.IsEnabled = false;
            _ = LoadAutostart(autostart);
            page.Children.Add(Card(
                Row("外观", "浅色和深色切换后 WinBar 会重启一次", look),
                Row("音量和亮度提示", "在右上角显示音量、静音和屏幕亮度。游戏模式下也生效，关闭后使用系统提示", Switch(App.Config.OwnVolumeHud, on =>
                {
                    App.Config.OwnVolumeHud = on;
                    App.Config.Save();
                    if (on) VolumeHud.Start(); else VolumeHud.Stop();
                })),
                Row("开机自启动", Autostart.IsInstalled ? null : "只有安装在 " + Config.InstallDir + " 的 WinBar 能设置", autostart)));
            page.Children.Add(Note("Ctrl+空格打开启动台。输入 > 运行命令，@ 切换窗口，= 计算，+ 添加本地待办。文件搜索支持 D: 限定盘符、--fold 文件夹和 --doc 文档。"));
            if (!App.Config.PresentationPrivacy && !TodoReminder.Locked)
            {
                var commands = App.Config.FolderCommands;
                var alias = new TextBox { Width = 148, Style = TextBoxStyle(), Tag = "如  毕设" };
                void Pick()
                {
                    string key = alias.Text.Trim();
                    if (key.Length is 0 or > 30 || commands.Keys.Any(k => string.Equals(k, key, StringComparison.OrdinalIgnoreCase)))
                    { MessageBox.Show(this, "请输入不重复的名称，最多 30 个字。", "WinBar"); return; }
                    var picker = new Microsoft.Win32.OpenFolderDialog { Title = "选择命令打开的本地目录", AddToRecent = false };
                    if (picker.ShowDialog(this) != true || TodoReminder.Locked || App.Config.PresentationPrivacy) return;
                    if (QuickActions.NavigationPath(picker.FolderName) is not { } folder)
                    { MessageBox.Show(this, "请选择本地盘符下的目录。", "WinBar"); return; }
                    commands.Add(key, folder);
                    App.Config.Save();
                    Reload();
                }
                page.Children.Add(Heading("启动台快捷目录"));
                var editor = new StackPanel { Orientation = Orientation.Horizontal };
                editor.Children.Add(alias);
                editor.Children.Add(Buttons(("选目录", commands.Count < 32 ? Pick : null)));
                page.Children.Add(Card(Row("输入名称", "例如在启动台输入 >毕设 直达项目目录", editor)));
                if (commands.Count > 0) page.Children.Add(Card(commands.Select(pair =>
                    Row(">" + pair.Key, pair.Value, Buttons(("移除", () =>
                    {
                        commands.Remove(pair.Key);
                        App.Config.Save();
                        Reload();
                    })))).ToArray()));
            }
            return page;
        }

        private async System.Threading.Tasks.Task LoadAutostart(ToggleButton sw)
        {
            if (!Autostart.IsInstalled) return;
            try { sw.IsChecked = await Autostart.IsEnabledAsync(); }
            catch (Exception ex) { Config.Log("Autostart status: " + ex.Message); return; }
            sw.IsEnabled = true;
            sw.Click += async (s, e) =>
            {
                sw.IsEnabled = false;
                try { sw.IsChecked = await Autostart.SetEnabledAsync(sw.IsChecked == true); }
                catch (Exception ex)
                {
                    Config.Log("Autostart change: " + ex.Message);
                    MessageBox.Show(this, "无法更改开机自启动：" + ex.Message, "WinBar");
                    try { sw.IsChecked = await Autostart.IsEnabledAsync(); } catch { }
                }
                sw.IsEnabled = true;
            };
        }

        private UIElement DockAndBar()
        {
            var page = Page();
            var sides = new[] { DockSide.Left, DockSide.Right, DockSide.Bottom };
            page.Children.Add(Card(
                Row("Dock 位置", "更改后 WinBar 会重启一次", Segments(new[] { "左边", "右边", "下边" }, Array.IndexOf(sides, App.Config.Dock), i =>
                {
                    var side = sides[i];
                    if (side == App.Config.Dock) return;
                    App.Config.DockAtBottom = side == DockSide.Bottom;
                    if (side != DockSide.Bottom) App.Config.DockOnRight = side == DockSide.Right;
                    App.Config.Save();
                    ((App)Application.Current).Restart();
                })),
                Row("文件夹堆栈", "把目录拖到 Dock 也能固定，点击展开最近修改的项目", Buttons(("选择文件夹…", () => SideBar.Instance?.PinFolder(this)))),
                Row("窗口预览", "悬停查看，滚轮切换同一应用的窗口。中键点击预览可关闭该窗口", Switch(App.Config.DockPreviews, on =>
                {
                    App.Config.DockPreviews = on;
                    if (!on) SideBar.Instance?.ClosePreview();
                    App.Config.Save();
                })),
                Row("一直显示 Dock", "关闭时 Dock 自动隐藏，鼠标靠近屏幕边缘时出现", Switch(App.Config.DockPinned, on =>
                {
                    if (SideBar.Instance is { } dock) dock.Pinned = on;
                    else { App.Config.DockPinned = on; App.Config.Save(); }
                }))));
            page.Children.Add(Card(
                Row("一直显示顶栏", "关闭时顶栏自动隐藏，鼠标移到屏幕顶部中间时出现", Switch(App.Config.TopPinned, on =>
                {
                    if (App.TopBar is { } bar) bar.Pinned = on;
                    else { App.Config.TopPinned = on; App.Config.Save(); }
                }))));
            page.Children.Add(Note("全屏程序（游戏、视频）在前台时，Dock 和顶栏会让开。在屏幕边缘单击可以叫出来，玩游戏时按 Win 键也会显示一下。"));
            AddIslandSettings(page);
            return page;
        }

        private UIElement Desktop()
        {
            var page = Page();
            var hide = Switch(App.Config.HideDesktopIcons, on =>
            {
                App.Config.HideDesktopIcons = on;
                App.Config.Save();
                DesktopIcons.SetVisible(!App.Config.HideDesktopIcons && !App.Config.DesktopFences);
            });
            hide.IsEnabled = !App.Config.DesktopFences;
            page.Children.Add(Card(
                Row("桌面文件夹", "把桌面上的东西按分组放进小组件里，代替系统的桌面图标", Switch(App.Config.DesktopFences, on =>
                {
                    DesktopFences.SetEnabled(on);
                    Reload();
                })),
                Row("隐藏桌面图标", App.Config.DesktopFences ? "开着桌面文件夹时，系统的桌面图标总是隐藏" : null, hide)));
            page.Children.Add(Note("分组的增删改名在应用库（Ctrl+空格）的标签上右键；桌面上的文件夹可以拖动、拖边缘调大小、点标题收起。"));
            if (App.Config.ShowTypingCat) page.Children.Add(TypingCatSettings());
            if (App.Config.DesktopFences)
            {
                AddLayoutControls(page);
                // The normal restore menu disappears when the last folder is hidden.
                var rows = new List<UIElement>();
                void Hidden(string label, Action show) =>
                    rows.Add(Row(label, null, Buttons(("恢复显示", () => { show(); Reload(); }))));
                foreach (var group in App.Config.LaunchGroups ?? new())
                    if (group.HiddenOnDesktop) Hidden(group.Name, () => DesktopFences.SetShown(group.Name, true));
                if (App.Config.TodoPanel.HiddenOnDesktop) Hidden("待办组件", () => DesktopHome.SetTodoShown(true));
                if (App.Config.NotifyPanel.HiddenOnDesktop) Hidden("通知组件", () => DesktopHome.SetNotifyShown(true));
                if (rows.Count > 0)
                {
                    page.Children.Add(Heading("已隐藏"));
                    page.Children.Add(Card(rows.ToArray()));
                }
            }
            return page;
        }

        private ToggleButton? _catSwitch;

        internal static void SetTypingCat(bool on)
        {
            if (App.SafeMode || on == App.Config.ShowTypingCat) return;
            App.Config.ShowTypingCat = on;
            App.Config.Save();
            if (_open?._catSwitch is { } toggle) toggle.IsChecked = on;
            ((App)Application.Current).RefreshTypingCat();
        }

        private UIElement TypingCatSettings()
        {
            var cfg = App.Config;
            _catSwitch = Switch(cfg.ShowTypingCat, SetTypingCat);
            _catSwitch.IsEnabled = !App.SafeMode;
            System.Windows.Automation.AutomationProperties.SetName(_catSwitch, "显示键盘猫");
            var preview = new DockPanel();
            preview.Children.Add(new TypingCatView { Width = 70, Height = 51, Margin = new Thickness(12, 0, 0, 0) });
            preview.Children.Add(Row("键盘猫", App.SafeMode ? "安全模式下暂停显示" :
                "跟着你敲键盘，只感知按下动作，不记录按键内容。鼠标靠近时自动淡出。", _catSwitch));
            void Apply()
            {
                cfg.Save();
                ((App)Application.Current).RefreshTypingCat();
            }
            return Card(preview,
                Row("显示位置", "全屏、游戏和演示保护期间自动隐藏",
                    Segments(["左下角", "右下角"], cfg.TypingCatOnLeft ? 0 : 1, i => { cfg.TypingCatOnLeft = i == 0; Apply(); })),
                Row("大小", null, Segments(["小", "中", "大"], cfg.TypingCatSize, i => { cfg.TypingCatSize = i; Apply(); })));
        }

        private UIElement Wallpaper()
        {
            var page = Page();
            string? video = VideoWallpaper.FindVideo();
            page.Children.Add(Card(
                Row("动态壁纸", "双击桌面空白处暂停或继续", Switch(App.Config.WallpaperEnabled, on =>
                {
                    App.Config.WallpaperEnabled = on;
                    App.Config.Save();
                    App.StartWallpaper();
                })),
                Row("壁纸文件", video != null ? Path.GetFileName(video) + (App.Config.WallpaperVideo == null ? "（文件夹里最新的）" : "") : "没有找到视频",
                    Buttons(("下一个", WallpaperRotation.Videos().Length > 1 ? () => { WallpaperRotation.Next(); Reload(); } : null), ("选择…", PickVideo), ("最新的", App.Config.WallpaperVideo == null ? null : () =>
                    {
                        App.Config.WallpaperVideo = null;
                        App.Config.Save();
                        App.StartWallpaper();
                        Reload();
                    }), ("打开文件夹", () =>
                    {
                        Directory.CreateDirectory(VideoWallpaper.Folder);
                        if (!Launchpad.OpenInFileManager(VideoWallpaper.Folder)) Process.Start("explorer.exe", VideoWallpaper.Folder);
                    })))));
            page.Children.Add(Card(
                Row("窗口盖住桌面时暂停", "有最大化或全屏的窗口时不播放，省电", Switch(App.Config.WallpaperPauseWhenCovered, on =>
                {
                    App.Config.WallpaperPauseWhenCovered = on;
                    App.Config.Save();
                })),
                Row("用电池时暂停", null, Switch(App.Config.WallpaperPauseOnBattery, on =>
                {
                    App.Config.WallpaperPauseOnBattery = on;
                    App.Config.Save();
                }))));
            void Rotate(int minutes)
            {
                App.Config.RotationMinutes = minutes;
                App.Config.Save();
                WallpaperGuard.ResetRotation();
                Reload();
            }
            page.Children.Add(Card(Row("按文件名轮换", App.Config.RotationMinutes > 0 ? $"每 {App.Config.RotationMinutes} 分钟" : "手动",
                Buttons(("关闭", () => Rotate(0)), ("15 分", () => Rotate(15)), ("1 小时", () => Rotate(60)), ("每天", () => Rotate(1440))))));
            page.Children.Add(Note("支持静态图片和视频。长时间遮挡后保留静态画面并释放播放器。轮换目录 " + VideoWallpaper.Folder));
            return page;
        }

        private void PickVideo()
        {
            var dlg = new Microsoft.Win32.OpenFileDialog
            {
                Title = "选择壁纸",
                Filter = VideoWallpaper.Filter,
                InitialDirectory = Directory.Exists(VideoWallpaper.Folder) ? VideoWallpaper.Folder : null,
            };
            if (dlg.ShowDialog(this) != true) return;
            App.Config.WallpaperVideo = dlg.FileName;
            App.Config.WallpaperEnabled = true;
            App.Config.Save();
            App.StartWallpaper();
            Reload();
        }

        private UIElement Games()
        {
            var page = Page();
            string? recent = App.LastForeground != IntPtr.Zero && GameDetector.PathOf(App.LastForeground) is { } p ? Path.GetFileName(p) : null;
            page.Children.Add(Card(
                Row("玩游戏时暂停快捷键", "让 Ctrl+空格 等组合键交给游戏。全屏程序、游戏库（Steam、Epic、WeGame…）里的程序算游戏",
                    Switch(App.Config.PauseHotkeysInGames, on => { App.Config.PauseHotkeysInGames = on; App.Config.Save(); })),
                Row("现在", Hotkeys.PausedFor is { } g ? "因为 " + g + " 暂停中" : "快捷键可用", new FrameworkElement())));
            page.Children.Add(Heading("一直当作游戏"));
            page.Children.Add(ExeList(App.Config.GameProcesses, App.Config.NonGameProcesses, recent, "窗口模式玩的游戏可以加在这里"));
            page.Children.Add(Heading("从不当作游戏"));
            page.Children.Add(ExeList(App.Config.NonGameProcesses, App.Config.GameProcesses, recent, "会全屏但不是游戏的程序（截图工具、播放器、浏览器等已内置）"));
            return page;
        }

        /// <summary>An editable list of exe names; adding a name takes it off <paramref name="other"/>.</summary>
        private UIElement ExeList(List<string> list, List<string> other, string? recent, string hint)
        {
            var rows = new List<UIElement>();
            foreach (var exe in list.ToList())
                rows.Add(Row(exe, null, Buttons(("移除", () => { list.Remove(exe); App.Config.Save(); Reload(); }))));

            var box = new TextBox { Width = 200, Style = TextBoxStyle(), Tag = "程序名，如 game.exe" };
            void Add(string name)
            {
                name = name.Trim().Trim('"');
                if (name.Length == 0) return;
                if (name.Contains('\\') || name.Contains('/')) name = Path.GetFileName(name);
                if (!name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) name += ".exe";
                if (!list.Contains(name, StringComparer.OrdinalIgnoreCase)) list.Add(name);
                other.RemoveAll(x => x.Equals(name, StringComparison.OrdinalIgnoreCase));
                App.Config.Save();
                Reload();
            }
            box.KeyDown += (s, e) => { if (e.Key == Key.Enter) Add(box.Text); };
            var adders = new StackPanel { Orientation = Orientation.Horizontal };
            adders.Children.Add(box);
            adders.Children.Add(Buttons(("添加", () => Add(box.Text))));
            rows.Add(Row(list.Count == 0 ? "（空）" : "添加", hint, adders));
            bool builtIn = recent != null && list == App.Config.NonGameProcesses && GameDetector.NotGames.Contains(recent);
            if (recent != null && !builtIn && !list.Contains(recent, StringComparer.OrdinalIgnoreCase))
                rows.Add(Row("刚才用的程序", recent, Buttons(("加入", () => Add(recent)))));
            return Card(rows.ToArray());
        }

        private UIElement About()
        {
            var page = Page();
            var assembly = typeof(App).Assembly;
            string version = assembly.GetName().Version?.ToString(3) ?? "";
            string? rev = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+').ElementAtOrDefault(1);
            if (rev?.Length >= 7) version += " · 基线 " + rev[..7];
            version += " · 构建 " + assembly.ManifestModule.ModuleVersionId.ToString("N")[..8];
            page.Children.Add(Card(
                Row("WinBar", "版本 " + version, new FrameworkElement()),
                Row("设置和数据", Config.Dir, Buttons(("打开", () =>
                {
                    if (!Launchpad.OpenInFileManager(Config.Dir)) Process.Start("explorer.exe", Config.Dir);
                }))),
                Row("日志", Config.LogPath, Buttons(("打开", () =>
                {
                    try { Process.Start(new ProcessStartInfo(Config.LogPath) { UseShellExecute = true }); }
                    catch (Exception ex) { Config.Log("Open log: " + ex.Message); }
                })))));
            page.Children.Add(Card(
                Row("重启 WinBar", null, Buttons(("重启", () => ((App)Application.Current).Restart()))),
                Row("退出 WinBar", "恢复 Windows 自己的任务栏和桌面图标", Buttons(("退出", () => ((App)Application.Current).ExitWinBar())))));
            var status = Note("");
            async void RefreshStatus()
            {
                string queue = TodoStore.LoadError == null
                    ? $"待上传 {TodoStore.Open.Count(i => i.Pending)} · 待同步修改 {GoogleAgenda.PendingChanges}"
                    : "本地待办不可读";
                if (GoogleAgenda.QueueError != null) queue = "待同步修改不可读";
                string summary = $"Google  {GoogleAgenda.Status} · {queue}\n启动台快捷键  {Hotkeys.Status}\nEverything  ";
                status.Text = summary + "检查中…";
                try
                {
                    bool available = await EverythingSearch.IsIndexReadyAsync();
                    status.Text = summary + (available ? "索引就绪" : EverythingSearch.IsRunning ? "索引未就绪或未响应" : "未运行");
                }
                catch { status.Text = summary + "无法查询状态"; }
            }
            page.Children.Add(Card(Row("运行状态", null, Buttons(("刷新", RefreshStatus)))));
            page.Children.Add(status);
            RefreshStatus();
            return page;
        }

        #endregion

        #region Building blocks

        private static StackPanel Page() => new() { Margin = new Thickness(24, 4, 18, 24) };

        private static TextBlock Heading(string text) => new()
        {
            Text = text, FontSize = 12.5, Foreground = Res("FgDim"), Margin = new Thickness(6, 6, 0, 6),
            FontFamily = (FontFamily)Application.Current.FindResource("UiFontMedium"),
        };

        private static TextBlock Note(string text) => new()
        {
            Text = text, FontSize = 12, Foreground = Res("FgDim"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(6, 0, 6, 16),
        };

        /// <summary>A rounded card of rows with hairlines between them.</summary>
        private static Border Card(params UIElement[] rows)
        {
            var stack = new StackPanel();
            for (int i = 0; i < rows.Length; i++)
            {
                if (i > 0) stack.Children.Add(new Border { Height = 1, Background = Res("Stroke"), Margin = new Thickness(14, 0, 14, 0) });
                stack.Children.Add(rows[i]);
            }
            return new Border
            {
                CornerRadius = new CornerRadius(10), Background = Res("ControlBg"), BorderBrush = Res("Stroke"),
                BorderThickness = new Thickness(1), Margin = new Thickness(0, 0, 0, 12), Child = stack,
            };
        }

        /// <summary>Title (and a dim line under it) on the left, the control on the right.</summary>
        private static Grid Row(string title, string? sub, UIElement control)
        {
            var g = new Grid { MinHeight = 44, Margin = new Thickness(14, 6, 12, 6) };
            g.ColumnDefinitions.Add(new ColumnDefinition());
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 16, 0) };
            text.Children.Add(new TextBlock { Text = title, FontSize = 13, TextWrapping = TextWrapping.Wrap });
            if (!string.IsNullOrEmpty(sub))
                text.Children.Add(new TextBlock { Text = sub, FontSize = 11.5, Foreground = Res("FgDim"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 0) });
            g.Children.Add(text);
            if (control is FrameworkElement fe) fe.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(control, 1);
            g.Children.Add(control);
            return g;
        }

        private static ToggleButton Switch(bool on, Action<bool>? changed)
        {
            var t = new ToggleButton { Style = (Style)Application.Current.FindResource("Switch"), IsChecked = on, Width = 40, Height = 24, Cursor = Cursors.Hand };
            if (changed != null) t.Click += (s, e) => changed(t.IsChecked == true);
            return t;
        }

        private static int _segmentGroups;

        private static Border Segments(string[] labels, int selected, Action<int> chosen)
        {
            string group = "seg" + (++_segmentGroups);
            var panel = new StackPanel { Orientation = Orientation.Horizontal };
            for (int i = 0; i < labels.Length; i++)
            {
                int index = i;
                var r = new RadioButton { Style = (Style)Application.Current.FindResource("Segment"), Content = labels[i], GroupName = group, IsChecked = i == selected };
                r.Checked += (s, e) => { if (r.IsLoaded) chosen(index); };
                panel.Children.Add(r);
            }
            return new Border { CornerRadius = new CornerRadius(8), Background = Res("ControlBg"), BorderBrush = Res("Stroke"), BorderThickness = new Thickness(1), Child = panel };
        }

        /// <summary>A row of small push buttons; a null action leaves that button out.</summary>
        private static StackPanel Buttons(params (string Text, Action? Click)[] buttons)
        {
            var panel = new StackPanel { Orientation = Orientation.Horizontal };
            foreach (var (text, click) in buttons)
            {
                if (click == null) continue;
                var b = new Button { Content = text, Style = PushStyle(), Margin = new Thickness(6, 0, 0, 0) };
                b.Click += (s, e) => click();
                panel.Children.Add(b);
            }
            return panel;
        }

        private static Button Light(string color, string? tip, Action? click)
        {
            var b = new Button
            {
                Style = LightStyle(), Background = (Brush)new BrushConverter().ConvertFromString(color)!,
                ToolTip = tip, IsEnabled = click != null,
            };
            if (click != null) b.Click += (s, e) => click();
            return b;
        }

        private RadioButton NavButton(string name, string glyph)
        {
            var content = new StackPanel { Orientation = Orientation.Horizontal };
            content.Children.Add(new TextBlock { Style = (Style)Application.Current.FindResource("Glyph"), Text = glyph, FontSize = 14, Margin = new Thickness(0, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center });
            content.Children.Add(new TextBlock { Text = name, VerticalAlignment = VerticalAlignment.Center });
            var b = new RadioButton { Content = content, Tag = name, GroupName = "nav", Style = NavStyle() };
            b.Click += (s, e) => Select(name);
            return b;
        }

        private static Style? _push, _light, _navStyle, _textBox;

        private static Style Parse(string xaml) => (Style)XamlReader.Parse(
            "<Style xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml' " + xaml + "</Style>");

        private static Style PushStyle() => _push ??= Parse(@"TargetType='Button'>
  <Setter Property='Focusable' Value='False'/>
  <Setter Property='Cursor' Value='Hand'/>
  <Setter Property='Foreground' Value='{DynamicResource Fg}'/>
  <Setter Property='FontSize' Value='12.5'/>
  <Setter Property='Template'><Setter.Value><ControlTemplate TargetType='Button'>
    <Border x:Name='Bd' CornerRadius='6' Padding='12,4' Background='{DynamicResource SegmentOn}' BorderBrush='{DynamicResource Stroke}' BorderThickness='1'>
      <ContentPresenter HorizontalAlignment='Center' VerticalAlignment='Center'/>
    </Border>
    <ControlTemplate.Triggers>
      <Trigger Property='IsMouseOver' Value='True'><Setter TargetName='Bd' Property='Opacity' Value='0.85'/></Trigger>
      <Trigger Property='IsPressed' Value='True'><Setter TargetName='Bd' Property='Opacity' Value='0.65'/></Trigger>
    </ControlTemplate.Triggers>
  </ControlTemplate></Setter.Value></Setter>");

        private static Style LightStyle() => _light ??= Parse(@"TargetType='Button'>
  <Setter Property='Focusable' Value='False'/>
  <Setter Property='Width' Value='12'/>
  <Setter Property='Height' Value='12'/>
  <Setter Property='Margin' Value='0,0,8,0'/>
  <Setter Property='Template'><Setter.Value><ControlTemplate TargetType='Button'>
    <Ellipse x:Name='Dot' Fill='{TemplateBinding Background}' Opacity='0.9'/>
    <ControlTemplate.Triggers>
      <Trigger Property='IsMouseOver' Value='True'><Setter TargetName='Dot' Property='Opacity' Value='1'/></Trigger>
      <Trigger Property='IsPressed' Value='True'><Setter TargetName='Dot' Property='Opacity' Value='0.6'/></Trigger>
    </ControlTemplate.Triggers>
  </ControlTemplate></Setter.Value></Setter>");

        private static Style NavStyle() => _navStyle ??= Parse(@"TargetType='RadioButton'>
  <Setter Property='Focusable' Value='False'/>
  <Setter Property='Foreground' Value='{DynamicResource Fg}'/>
  <Setter Property='Template'><Setter.Value><ControlTemplate TargetType='RadioButton'>
    <Border x:Name='Bd' CornerRadius='6' Padding='10,7' Margin='0,1' Background='Transparent'>
      <ContentPresenter/>
    </Border>
    <ControlTemplate.Triggers>
      <Trigger Property='IsMouseOver' Value='True'><Setter TargetName='Bd' Property='Background' Value='{DynamicResource Hover}'/></Trigger>
      <Trigger Property='IsChecked' Value='True'>
        <Setter TargetName='Bd' Property='Background' Value='{DynamicResource Accent}'/>
        <Setter Property='Foreground' Value='{DynamicResource OnAccent}'/>
      </Trigger>
    </ControlTemplate.Triggers>
  </ControlTemplate></Setter.Value></Setter>");

        private static Style TextBoxStyle() => _textBox ??= Parse(@"TargetType='TextBox'>
  <Setter Property='Foreground' Value='{DynamicResource Fg}'/>
  <Setter Property='CaretBrush' Value='{DynamicResource Fg}'/>
  <Setter Property='FontSize' Value='12.5'/>
  <Setter Property='Template'><Setter.Value><ControlTemplate TargetType='TextBox'>
    <Border x:Name='Bd' CornerRadius='6' Padding='8,4' Background='{DynamicResource ControlBg}' BorderBrush='{DynamicResource Stroke}' BorderThickness='1'>
      <Grid>
        <TextBlock x:Name='Hint' Text='{TemplateBinding Tag}' Foreground='{DynamicResource FgFaint}' Visibility='Collapsed' Margin='2,0,0,0'/>
        <ScrollViewer x:Name='PART_ContentHost'/>
      </Grid>
    </Border>
    <ControlTemplate.Triggers>
      <Trigger Property='Text' Value=''><Setter TargetName='Hint' Property='Visibility' Value='Visible'/></Trigger>
      <Trigger Property='IsKeyboardFocused' Value='True'><Setter TargetName='Bd' Property='BorderBrush' Value='{DynamicResource Accent}'/></Trigger>
    </ControlTemplate.Triggers>
  </ControlTemplate></Setter.Value></Setter>");

        #endregion
    }
}
