using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace WinBar
{
    // The same path may have an independent icon in several groups.
    internal readonly record struct DesktopItem(LaunchGroup Group, string Path);

    /// <summary>
    /// The launcher groups shown on the desktop as phone-style folders (in place of Explorer's own icons,
    /// which are switched off while this is on). New files saved to the
    /// desktop show up in the inbox group.
    /// </summary>
    internal static class DesktopFences
    {
        internal const string DragFormat = "WinBar.FenceItem";
        private const string AllAppsTab = "全部应用";   // reserved by the launcher
        private const double EdgeMargin = 18;

        private static DesktopHome? _home;
        private static readonly List<FileSystemWatcher> Watchers = new();
        private static readonly List<(string Old, string New)> Renames = new();
        private static DispatcherTimer? _rescan;
        private static bool _started, _pending;

        /// <summary>Own dialogs open: an open folder must not close when they take the focus.</summary>
        internal static int Busy;

        internal static bool Ready => _bound && _home?.IsVisible == true;
        internal static bool Failed { get; private set; }
        private static bool _bound;

        private static void Fail(Exception ex)
        {
            Failed = true;
            Config.Log("Desktop unavailable: " + ex);
            try { Stop(); } finally { DesktopIcons.SetVisible(true); }
        }

        public static void Start()
        {
            if (App.SafeMode) return;
            try { StartCore(); } catch (Exception ex) { Fail(ex); }
        }

        private static void StartCore()
        {
            Failed = false;
            if (_started || !App.Config.DesktopFences) return;
            _started = true;
            try { Launchpad.SeedGroups(); } catch (Exception ex) { Config.Log("Fences seed: " + ex.Message); }
            Watch();
            Microsoft.Win32.SystemEvents.DisplaySettingsChanged += OnDisplayChanged;
            App.ForegroundChanged += OnForegroundChanged;
            App.OutsideClick += OnOutsideClick;
            _zTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
            _zTimer.Tick += (s, e) => KeepAboveDesktop();
            _zTimer.Start();
            Refresh();
        }

        public static void Stop()
        {
            if (!_started) return;
            _started = false;
            _bound = false;
            foreach (var w in Watchers) w.Dispose();
            Watchers.Clear();
            _rescan?.Stop();
            Renames.Clear();
            Microsoft.Win32.SystemEvents.DisplaySettingsChanged -= OnDisplayChanged;
            App.ForegroundChanged -= OnForegroundChanged;
            App.OutsideClick -= OnOutsideClick;
            _zTimer?.Stop();
            _zTimer = null;
            var home = _home;
            _home = null;
            home?.Close();
            _home = null;
        }

        /// <summary>Turns the desktop folders on or off; Explorer's icons come back while they are off (unless hidden on their own).</summary>
        public static void SetEnabled(bool on)
        {
            App.Config.DesktopFences = on;
            App.Config.Save();
            if (on) Start();
            else { Stop(); DesktopIcons.SetVisible(!App.Config.HideDesktopIcons); }
        }

        private static void OnDisplayChanged(object? s, EventArgs e) => Application.Current?.Dispatcher.BeginInvoke(Refresh);

        private static void OnOutsideClick()
        {
            _home?.OnOutsideClick();
        }

        #region Layout

        /// <summary>Rebuilds the folders once the current burst of changes is over.</summary>
        public static void Refresh()
        {
            if (!_started || _pending) return;
            _pending = true;
            Application.Current.Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
            {
                _pending = false;
                try { Rebuild(); } catch (Exception ex) { Fail(ex); }
            });
        }

        private static void Rebuild()
        {
            if (!_started) return;
            var area = FreeArea();
            if (_home == null)
            {
                var home = new DesktopHome();
                App.KeepOpen(home, () => !_started);
                home.Closed += (s, e) => { if (_home == home) _home = null; };
                _home = home;
            }
            _home.Bind(App.Config.LaunchGroups ?? new List<LaunchGroup>(), area);
            _bound = true;
            KeepAboveDesktop();
        }

        /// <summary>The free desktop: the work area minus the dock's edge and the pinned top bar.</summary>
        private static Rect FreeArea()
        {
            var wa = SystemParameters.WorkArea;
            var side = App.Config.Dock;
            double left = wa.Left + EdgeMargin + (side == DockSide.Left ? LeftStrip.ReservedWidth : 0);
            double top = wa.Top + EdgeMargin + (App.Config.TopPinned ? TopStrip.StripHeight : 0);
            double rightEdge = wa.Right - EdgeMargin - (side == DockSide.Right ? LeftStrip.ReservedWidth : 0);
            double bottom = wa.Bottom - EdgeMargin - (side == DockSide.Bottom ? LeftStrip.ReservedWidth : 0);
            return new Rect(left, top, Math.Max(400, rightEdge - left), Math.Max(300, bottom - top));
        }

        /// <summary>The folders were dragged into a new order (group names, first to last).</summary>
        internal static void Reorder(List<string> names)
        {
            var groups = Groups;
            var sorted = names.Select(n => groups.FirstOrDefault(g => g.Name == n)).OfType<LaunchGroup>().ToList();
            sorted.AddRange(groups.Where(g => !sorted.Contains(g)));
            if (sorted.SequenceEqual(groups)) return;
            groups.Clear();
            groups.AddRange(sorted);
            App.Config.Save();
            Launchpad.GroupsChanged();
        }

        #endregion

        #region Z-order

        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindow(string? cls, string? title);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string? cls, string? title);
        [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr h, uint cmd);
        [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
        private delegate bool EnumProc(IntPtr h, IntPtr l);
        [DllImport("user32.dll")] private static extern bool EnumWindows(EnumProc p, IntPtr l);

        /// <summary>The top-level window that holds the desktop icons view (Progman, or a WorkerW on older builds).</summary>
        private static IntPtr DesktopRoot()
        {
            var progman = FindWindow("Progman", null);
            if (progman != IntPtr.Zero && FindWindowEx(progman, IntPtr.Zero, "SHELLDLL_DefView", null) != IntPtr.Zero) return progman;
            IntPtr found = IntPtr.Zero;
            EnumWindows((h, l) =>
            {
                if (FindWindowEx(h, IntPtr.Zero, "SHELLDLL_DefView", null) == IntPtr.Zero) return true;
                found = h;
                return false;
            }, IntPtr.Zero);
            return found != IntPtr.Zero ? found : progman;
        }

        /// <summary>
        /// Where <paramref name="self"/> goes in the z-order: right after the window just above the desktop,
        /// i.e. under everything else. Zero when it is already there.
        /// </summary>
        private static IntPtr InsertAfter(IntPtr self)
        {
            var root = DesktopRoot();
            if (root == IntPtr.Zero) return IntPtr.Zero;
            var above = GetWindow(root, 3 /*GW_HWNDPREV*/);
            return above == self || above == IntPtr.Zero ? IntPtr.Zero : above;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct WINDOWPOS { public IntPtr hwnd, hwndInsertAfter; public int x, y, cx, cy; public uint flags; }

        /// <summary>Keeps <paramref name="w"/> just above the desktop whatever asks to raise it (a click, Show).</summary>
        internal static void StayOnDesktop(Window w)
        {
            var hwnd = new WindowInteropHelper(w).Handle;
            HwndSource.FromHwnd(hwnd)?.AddHook((IntPtr h, int msg, IntPtr wp, IntPtr lp, ref bool handled) =>
            {
                if (msg != 0x0046 /*WM_WINDOWPOSCHANGING*/) return IntPtr.Zero;
                var pos = Marshal.PtrToStructure<WINDOWPOS>(lp);
                if ((pos.flags & 0x0004 /*SWP_NOZORDER*/) != 0) return IntPtr.Zero;
                var after = InsertAfter(hwnd);
                if (after == IntPtr.Zero) pos.flags |= 0x0004;
                else pos.hwndInsertAfter = after;
                Marshal.StructureToPtr(pos, lp, false);
                return IntPtr.Zero;
            });
        }

        /// <summary>
        /// Puts the desktop window back just above the desktop (after Show Desktop, Explorer restarts…).
        /// Until Explorer's desktop exists there is nothing to stack under, and a shown window would sit on
        /// top of everything (what happened right after sign-in), so the window waits hidden meanwhile.
        /// </summary>
        private static void KeepAboveDesktop()
        {
            if (!_bound || _home is not { } w) return;
            if (DesktopRoot() == IntPtr.Zero)
            {
                if (w.IsVisible) w.Hide();
                return;
            }
            if (!w.IsVisible || w.WindowState == WindowState.Minimized) { w.WindowState = WindowState.Normal; w.Show(); DesktopIcons.Enforce(); }
            var hwnd = new WindowInteropHelper(w).Handle;
            if (hwnd == IntPtr.Zero) return;
            var after = InsertAfter(hwnd);
            if (after != IntPtr.Zero)
                SetWindowPos(hwnd, after, 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010 /*NOSIZE|NOMOVE|NOACTIVATE*/);
        }

        // Any window coming to the front may have been slipped in under the panels (a window some app sends
        // to the bottom, one created while Explorer was still starting): check on every change and every
        // couple of seconds. Both are a handful of cheap user32 calls.
        private static void OnForegroundChanged() => KeepAboveDesktop();
        private static DispatcherTimer? _zTimer;

        #endregion

        #region Desktop folder

        internal static bool OnDesktop(string path)
        {
            if (!Path.IsPathFullyQualified(path) || Path.GetFileName(path) is "" or "." or "..") return false;
            string? dir = Path.GetDirectoryName(path);
            return dir != null && (dir.Equals(Launchpad.UserDesktop, StringComparison.OrdinalIgnoreCase)
                                   || dir.Equals(Launchpad.PublicDesktop, StringComparison.OrdinalIgnoreCase));
        }

        private static void Watch()
        {
            var timer = _rescan = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
            timer.Tick += (s, e) => { timer.Stop(); Rescan(manual: false); };
            foreach (var dir in new[] { Launchpad.UserDesktop, Launchpad.PublicDesktop })
            {
                if (!Directory.Exists(dir)) continue;
                try
                {
                    var w = new FileSystemWatcher(dir) { NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName, EnableRaisingEvents = true };
                    void ChangedFile(object sender, FileSystemEventArgs e) => Application.Current?.Dispatcher.BeginInvoke(() =>
                    {
                        if (!_started || !Watchers.Contains(w)) return;
                        Launchpad.ForgetExists(e.FullPath);
                        if (e is RenamedEventArgs renamed)
                        {
                            Launchpad.ForgetExists(renamed.OldFullPath);
                            Renames.Add((renamed.OldFullPath, renamed.FullPath));
                        }
                        timer.Stop();
                        timer.Start();
                    });
                    w.Created += ChangedFile;
                    w.Deleted += ChangedFile;
                    w.Renamed += ChangedFile;
                    w.Error += (_, _) => Application.Current?.Dispatcher.BeginInvoke(() =>
                    {
                        if (!_started || !Watchers.Contains(w)) return;
                        foreach (var watcher in Watchers) watcher.Dispose();
                        Watchers.Clear();
                        _rescan?.Stop();
                        Watch();
                        Rescan();
                    });
                    Watchers.Add(w);
                }
                catch (Exception ex) { Config.Log("Fences watch: " + ex.Message); }
            }
        }

        /// <summary>Picks up what changed on the desktop: renames keep their group, new items go to the inbox.</summary>
        internal static void Rescan(bool manual = true)
        {
            foreach (var (from, to) in Renames) ReplacePath(from, to);
            bool renamed = Renames.Count > 0;
            if (renamed) LaunchGroupStore.Normalize(App.Config);
            Renames.Clear();
            if (manual) Launchpad.ForgetExists();
            bool saved = false;
            try { saved = Launchpad.SeedGroups(); } catch (Exception ex) { Config.Log("Fences seed: " + ex.Message); }
            if (renamed && !saved) App.Config.Save();
            Refresh();
            Launchpad.GroupsChanged();
        }

        private static void ReplacePath(string from, string to)
        {
            foreach (var g in App.Config.LaunchGroups ?? new())
                for (int i = 0; i < g.Items.Count; i++)
                    if (g.Items[i].Equals(from, StringComparison.OrdinalIgnoreCase)) g.Items[i] = to;
            if (App.Config.ItemNames.Remove(from, out var name)) App.Config.ItemNames[to] = name;
        }

        #endregion

        #region Group edits (shared with the launcher)

        private static List<LaunchGroup> Groups => App.Config.LaunchGroups ??= new();
        private static LaunchGroup? Group(string name) => Groups.FirstOrDefault(g => g.Name == name);

        internal static void Undo(bool redo = false)
        {
            if (_recycling || Busy > 0 || !App.Config.Layout.Undo(App.Config, redo)) return;
            Refresh();
            Launchpad.GroupsChanged();
        }

        private static void Changed()
        {
            App.Config.Save();
            Refresh();
            Launchpad.GroupsChanged();
        }

        internal static void MoveItems(DesktopItem[] items, string group, string? before = null)
        {
            if (Group(group) is { } target && LaunchGroupStore.MoveItems(App.Config, items, target, before))
                Changed();
        }

        private static bool NameFree(string name) => name.Length > 0 && name != AllAppsTab && Group(name) == null;

        internal static string? NewGroup()
        {
            var name = Prompt("新建分组", "分组名称", "新分组")?.Trim();
            if (name == null || !NameFree(name)) return null;
            Groups.Add(new LaunchGroup { Name = name });
            Changed();
            return name;
        }

        internal static void RenameGroup(string old)
        {
            if (Group(old) is not { } g) return;
            var name = Prompt("重命名分组", "分组名称", old)?.Trim();
            if (name == null || name == old || !NameFree(name)) return;
            g.Name = name;
            if (App.Config.LaunchInbox == old) App.Config.LaunchInbox = name;
            Changed();
        }

        /// <summary>Shows or hides a group's desktop panel; the group itself stays in the launcher.</summary>
        internal static void SetShown(string name, bool shown)
        {
            if (Group(name) is not { } g || g.HiddenOnDesktop == !shown) return;
            g.HiddenOnDesktop = !shown;
            App.Config.Save();
            Refresh();
        }

        internal static void MoveGroup(string name, int delta)
        {
            int i = Groups.FindIndex(g => g.Name == name), j = i + delta;
            if (i < 0 || j < 0 || j >= Groups.Count) return;
            var g = Groups[i];
            Groups.RemoveAt(i);
            Groups.Insert(j, g);
            Changed();
        }

        internal static void DeleteGroup(string name)
        {
            if (Group(name) is not { } g || !LaunchGroupStore.Delete(App.Config, g)) return;
            Changed();
        }

        /// <summary>Desktop files are renamed on disk; anything else gets a display name, like in the launcher.</summary>
        internal static void RenameItem(string path)
        {
            bool file = OnDesktop(path) && Launchpad.IsFile(path);
            string current = file ? Path.GetFileName(path) : Launchpad.DisplayName(path);
            var name = Prompt("重命名", file ? "文件名" : "显示名称（留空恢复原名）", current)?.Trim();
            if (name == null || name == current) return;
            if (!file)
            {
                App.Config.ItemNames.Remove(path);
                if (name.Length > 0) App.Config.ItemNames[path] = name;
                Changed();
                return;
            }
            if (name.Length == 0 || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return;
            string to = Path.Combine(Path.GetDirectoryName(path)!, name);
            try
            {
                if (Directory.Exists(path)) Directory.Move(path, to); else File.Move(path, to);
            }
            catch (Exception ex) { Config.Log("Rename: " + ex.Message); Prompt("重命名", "重命名失败：" + ex.Message, name, readOnly: true); return; }
            // Done here rather than by the watcher, so it can't land in the inbox meanwhile.
            ReplacePath(path, to);
            LaunchGroupStore.Normalize(App.Config);
            Renames.RemoveAll(r => r.Old.Equals(path, StringComparison.OrdinalIgnoreCase));
            Launchpad.ForgetExists();
            Changed();
        }

        private static bool _recycling;

        // Never resolve a shortcut. Only an entry directly on either Windows desktop belongs in
        // the bin. Other files and Store apps are references, and shell icons are protected.
        internal static bool CanRemove(DesktopItem[] items) =>
            !_recycling && items.Length > 0 && items.All(i => !i.Path.StartsWith("::", StringComparison.Ordinal));

        internal static void RecycleItems(DesktopItem[] items)
        {
            if (!CanRemove(items) || items.Any(i => !Groups.Contains(i.Group) ||
                !i.Group.Items.Contains(i.Path, StringComparer.OrdinalIgnoreCase))) return;
            var files = items.Select(i => i.Path).Where(OnDesktop).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            void Finish(string[] recycled)
            {
                _recycling = false;
                if (App.Exiting) return;
                foreach (var path in recycled) Launchpad.ForgetExists(path);
                if (ApplyRemoval(Groups, items, recycled)) Changed();
                if (recycled.Length < files.Length && recycled.Length > 0)
                {
                    var skipped = files.Except(recycled, StringComparer.OrdinalIgnoreCase).ToArray();
                    MessageBox.Show($"有 {skipped.Length} 项未回收，可能已跳过或取消。\n" +
                        string.Join(Environment.NewLine, skipped.Take(8).Select(Path.GetFileName)), "WinBar");
                }
            }
            if (files.Length == 0) { Finish([]); return; }

            // Return from the OLE drop before waiting for Explorer's progress or permission dialogs.
            var dispatcher = Application.Current.Dispatcher;
            var thread = new System.Threading.Thread(() =>
            {
                var recycled = ShellPaste.Recycle(files);
                if (!dispatcher.HasShutdownStarted) dispatcher.BeginInvoke(() => Finish(recycled));
            }) { IsBackground = true, Name = "Shell recycle" };
            thread.SetApartmentState(System.Threading.ApartmentState.STA);
            _recycling = true;
            thread.Start();
        }

        internal static bool ApplyRemoval(List<LaunchGroup> groups, DesktopItem[] items, string[] recycled)
        {
            var done = new HashSet<string>(recycled, StringComparer.OrdinalIgnoreCase);
            bool changed = false;
            foreach (var group in groups) changed |= group.Items.RemoveAll(done.Contains) > 0;
            // Don't discard unrelated panel references when the user cancels or skips a file.
            if (items.Any(i => OnDesktop(i.Path) && !done.Contains(i.Path))) return changed;
            foreach (var (group, path) in items)
                if (!OnDesktop(path) && !path.StartsWith("::", StringComparison.Ordinal) && groups.Contains(group))
                    changed |= group.Items.RemoveAll(p => p.Equals(path, StringComparison.OrdinalIgnoreCase)) > 0;
            return changed;
        }

        /// <summary>Existing single-item Shift+Delete, always with Windows' confirmation.</summary>
        internal static void DeletePermanently(string path)
        {
            if (!OnDesktop(path) || !Launchpad.IsFile(path) || _recycling) return;
            const Microsoft.VisualBasic.FileIO.UIOption ui = Microsoft.VisualBasic.FileIO.UIOption.AllDialogs;
            const Microsoft.VisualBasic.FileIO.RecycleOption bin = Microsoft.VisualBasic.FileIO.RecycleOption.DeletePermanently;
            Busy++;
            try
            {
                if (Directory.Exists(path)) Microsoft.VisualBasic.FileIO.FileSystem.DeleteDirectory(path, ui, bin);
                else Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(path, ui, bin);
            }
            catch (OperationCanceledException) { return; }
            catch (Exception ex) { Config.Log("Delete: " + ex.Message); return; }
            finally { Busy--; }
            foreach (var g in Groups) g.Items.RemoveAll(p => p.Equals(path, StringComparison.OrdinalIgnoreCase));
            Launchpad.ForgetExists();
            Changed();
        }

        /// <summary>Route only the successful destinations of this paste to the selected panel.</summary>
        internal static void Paste(string? group)
        {
            if (!Clipboard.ContainsFileDropList()) return;
            var target = group != null ? Group(group) : null;
            Launchpad.PasteInto(Launchpad.UserDesktop, async completed =>
            {
                if (target == null) return;
                // Use the same visibility rules as the desktop scanner. A file may also have been
                // removed or renamed while the rest of the batch was still copying.
                var visible = await System.Threading.Tasks.Task.Run(() => completed.Where(VisiblePasteItem).ToList());
                if (App.Exiting || !LaunchGroupStore.AssignPasted(App.Config, target, visible)) return;
                foreach (var path in visible) Launchpad.ForgetExists(path);
                Changed();
            });
        }

        internal static bool VisiblePasteItem(string path)
        {
            if (Path.GetFileName(path).Equals("desktop.ini", StringComparison.OrdinalIgnoreCase)) return false;
            try { return (File.GetAttributes(path) & (FileAttributes.Hidden | FileAttributes.System)) == 0; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
        }

        /// <summary>New folder or text file on the desktop, placed in <paramref name="group"/>.</summary>
        internal static void CreateNew(string group, bool folder)
        {
            var name = Prompt("新建", "名称", folder ? "新建文件夹" : "新建文本文档.txt")?.Trim();
            if (string.IsNullOrEmpty(name) || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return;
            string path = Path.Combine(Launchpad.UserDesktop, name);
            if (File.Exists(path) || Directory.Exists(path)) { Prompt("新建", "已存在同名项目", name, readOnly: true); return; }
            try
            {
                if (folder) Directory.CreateDirectory(path); else File.Open(path, FileMode.CreateNew, FileAccess.Write, FileShare.None).Dispose();
            }
            catch (Exception ex) { Config.Log("Create: " + ex.Message); return; }
            foreach (var g in Groups) g.Items.RemoveAll(p => p.Equals(path, StringComparison.OrdinalIgnoreCase));
            (Group(group) ?? Launchpad.Inbox()).Items.Add(path);
            Launchpad.ForgetExists();
            Changed();
        }

        #endregion

        /// <summary>Small acrylic text prompt; returns null when cancelled.</summary>
        private static string? Prompt(string title, string label, string value, bool readOnly = false)
        {
            var app = Application.Current;
            var box = new TextBox
            {
                Text = value, Height = 32, MinWidth = 300, IsReadOnly = readOnly, VerticalContentAlignment = VerticalAlignment.Center,
                Foreground = (Brush)app.FindResource("Fg"), CaretBrush = (Brush)app.FindResource("Fg"),
                Background = (Brush)app.FindResource("ControlBg"), BorderBrush = (Brush)app.FindResource("Accent"),
                Padding = new Thickness(8, 0, 8, 0), FontFamily = (FontFamily)app.FindResource("UiFont"), FontSize = 13,
            };
            Button MakeButton(string text, bool primary) => new()
            {
                Style = (Style)app.FindResource("BarButton"), Height = 30, Padding = new Thickness(18, 0, 18, 0), Margin = new Thickness(8, 0, 0, 0),
                Background = primary ? (Brush)app.FindResource("SelectedBg") : Brushes.Transparent,
                Content = new TextBlock { Style = (Style)app.FindResource("Label"), Text = text },
            };
            var ok = MakeButton("确定", true);
            var cancel = MakeButton("取消", false);
            var panel = new StackPanel { Margin = new Thickness(20, 16, 20, 16) };
            panel.Children.Add(new TextBlock { Style = (Style)app.FindResource("Label"), Text = label, Margin = new Thickness(0, 0, 0, 8), Foreground = (Brush)app.FindResource("FgDim") });
            panel.Children.Add(box);
            panel.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 14, 0, 0), Children = { cancel, ok } });

            var win = new Window
            {
                Title = title, WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false, Topmost = true,
                SizeToContent = SizeToContent.WidthAndHeight, WindowStartupLocation = WindowStartupLocation.CenterScreen,
                Background = Brushes.Transparent, Content = new Border { Background = new SolidColorBrush(Color.FromArgb(0x0A, 255, 255, 255)), Child = panel },
            };
            win.SourceInitialized += (s, e) => Acrylic.Apply(win, Theme.SheetTint, round: true, light: !Theme.Dark);
            ok.Click += (s, e) => win.DialogResult = true;
            cancel.Click += (s, e) => win.DialogResult = false;
            box.KeyDown += (s, e) => { if (e.Key == Key.Enter) win.DialogResult = true; else if (e.Key == Key.Escape) win.DialogResult = false; };
            win.Loaded += (s, e) =>
            {
                Native.ForceForeground(new WindowInteropHelper(win).Handle);
                win.Activate();
                box.Focus();
                int dot = value.LastIndexOf('.');
                box.Select(0, dot > 0 ? dot : value.Length);
            };
            Busy++;
            try { return win.ShowDialog() == true && !readOnly ? box.Text : null; }
            finally { Busy--; }
        }
    }
}
