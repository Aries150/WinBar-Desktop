using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;

namespace WinBar;

// DWM composites the live window directly into our non-layered destination.
// No screenshots, polling of pixels or files. Each page owns at most four registrations.
internal sealed class DockPreviewWindow : Window
{
    internal sealed record Target(IntPtr Handle, uint Owner, string Title, ImageSource? Icon, Action<bool> Select)
    {
        internal bool Available
        {
            get
            {
                Native.GetWindowThreadProcessId(Handle, out uint pid);
                return Owner != 0 && pid == Owner && Native.IsWindowVisible(Handle);
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)] private struct NativeSize { public int W, H; }
    [StructLayout(LayoutKind.Sequential)] private struct NativeRect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)]
    private struct Properties
    {
        public uint Flags;
        public NativeRect Destination, Source;
        public byte Opacity;
        public int Visible, ClientOnly;
    }
    [DllImport("dwmapi.dll")] private static extern int DwmRegisterThumbnail(IntPtr destination, IntPtr source, out IntPtr thumbnail);
    [DllImport("dwmapi.dll")] private static extern int DwmQueryThumbnailSourceSize(IntPtr thumbnail, out NativeSize size);
    [DllImport("dwmapi.dll")] private static extern int DwmUpdateThumbnailProperties(IntPtr thumbnail, ref Properties properties);
    [DllImport("dwmapi.dll")] private static extern int DwmUnregisterThumbnail(IntPtr thumbnail);
    [DllImport("user32.dll")] private static extern bool GetWindowDisplayAffinity(IntPtr window, out uint affinity);

    private readonly List<IntPtr> _thumbnails = new();
    private readonly List<(Target Source, Grid Host, UIElement Fallback)> _frames = new();
    private readonly IReadOnlyList<Target> _windows;
    private readonly StackPanel _cards = new() { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center };
    private readonly TextBlock _count = new();
    private readonly int _perPage;
    private readonly double _cardWidth, _frameHeight;
    private int _page;
    private bool _ready;
    internal int Registrations => _thumbnails.Count;
    private int Pages => (_windows.Count + _perPage - 1) / _perPage;

    internal DockPreviewWindow(IReadOnlyList<Target> windows, double workWidth)
    {
        _windows = windows;
        ShowActivated = ShowInTaskbar = Focusable = false;
        Topmost = true;
        ResizeMode = ResizeMode.NoResize;
        WindowStyle = WindowStyle.None;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Background = Brushes.Transparent;
        UseLayoutRounding = true;
        _perPage = Math.Clamp((int)((workWidth - 32) / 232), 1, Math.Min(windows.Count, 4));
        _cardWidth = Math.Min(windows.Count == 1 ? 264 : 224, Math.Max(140, (workWidth - 32) / _perPage - 8));
        _frameHeight = Math.Round((_cardWidth - 12) * 9 / 16);
        Width = (_cardWidth + 8) * _perPage + 16;
        Height = _frameHeight + 56 + (Pages > 1 ? 30 : 0);
        var body = new StackPanel { Margin = new Thickness(8) };
        body.Children.Add(_cards);
        if (Pages > 1)
        {
            var nav = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center };
            _count.Style = (Style)FindResource("Label");
            _count.Foreground = (Brush)FindResource("FgDim");
            _count.FontSize = 11;
            _count.Margin = new Thickness(9, 0, 9, 0);
            _count.VerticalAlignment = VerticalAlignment.Center;
            nav.Children.Add(PageButton(-1));
            nav.Children.Add(_count);
            nav.Children.Add(PageButton(1));
            body.Children.Add(nav);
            PreviewMouseWheel += (_, e) => { Turn(e.Delta > 0 ? -1 : 1); e.Handled = true; };
        }
        Content = body;
        RenderPage();
        SourceInitialized += (_, _) =>
        {
            Native.MakeNoActivate(new WindowInteropHelper(this).Handle);
            Acrylic.Apply(this, Theme.SheetTint, round: true, light: !Theme.Dark);
        };
        Loaded += (_, _) => { _ready = true; RegisterFrames(); };
        DpiChanged += (_, _) => Dispatcher.BeginInvoke(RegisterFrames);
        Closed += (_, _) => { _ready = false; ReleaseFrames(); };
    }

    private Button PageButton(int direction)
    {
        var b = new Button
        {
            Style = (Style)FindResource("CcRow"), Padding = new Thickness(10, 4, 10, 4),
            ToolTip = direction < 0 ? "上一页" : "下一页",
            Content = new TextBlock { Style = (Style)FindResource("Glyph"), Text = direction < 0 ? "\uE76B" : "\uE76C", FontSize = 11 }
        };
        b.Click += (_, _) => Turn(direction);
        return b;
    }

    internal void Turn(int direction)
    {
        _page = (_page + direction + Pages) % Pages;
        RenderPage();
        RegisterFrames();
    }

    private void RenderPage()
    {
        ReleaseFrames();
        _frames.Clear();
        _cards.Children.Clear();
        _count.Text = $"{_page + 1} / {Pages}";
        foreach (var target in _windows.Skip(_page * _perPage).Take(_perPage))
        {
            var card = new StackPanel { Width = _cardWidth - 12 };
            var header = new DockPanel { Height = 26, Margin = new Thickness(2, 0, 2, 3) };
            header.Children.Add(new Image { Width = 16, Height = 16, Source = target.Icon, Margin = new Thickness(0, 0, 7, 0) });
            header.Children.Add(new TextBlock
            {
                Style = (Style)FindResource("Label"), FontSize = 12, Text = target.Title, VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            card.Children.Add(header);
            var fallback = new Image { Width = 42, Height = 42, Source = target.Icon };
            var host = new Grid { Height = _frameHeight, Children = { fallback } };
            card.Children.Add(new Border { Background = (Brush)FindResource("ControlBg"), CornerRadius = new CornerRadius(8), Child = host });
            _frames.Add((target, host, fallback));
            var btn = new Button
            {
                Style = (Style)FindResource("CcRow"), Width = _cardWidth, Padding = new Thickness(6, 3, 6, 6),
                Margin = new Thickness(4, 0, 4, 0), Content = card, ToolTip = target.Title + "\n点击切换 · 中键关闭此窗口"
            };
            ToolTipService.SetInitialShowDelay(btn, 1300);
            void Select(bool close)
            {
                Close();
                if (target.Available && !App.Config.PresentationPrivacy && !TodoReminder.Locked) target.Select(close);
            }
            btn.Click += (_, _) => Select(false);
            btn.PreviewMouseUp += (_, e) =>
            {
                if (e.ChangedButton == MouseButton.Middle) { e.Handled = true; Select(true); }
            };
            _cards.Children.Add(btn);
        }
    }

    private void ReleaseFrames()
    {
        foreach (var handle in _thumbnails) DwmUnregisterThumbnail(handle);
        _thumbnails.Clear();
    }

    internal static Rect Fit(Rect area, double w, double h)
    {
        double scale = Math.Min(area.Width / w, area.Height / h);
        double width = w * scale, height = h * scale;
        return new Rect(area.X + (area.Width - width) / 2, area.Y + (area.Height - height) / 2, width, height);
    }

    private void RegisterFrames()
    {
        if (!_ready || !IsVisible || App.Config.PresentationPrivacy || TodoReminder.Locked) return;
        ReleaseFrames();
        UpdateLayout();
        var hwnd = new WindowInteropHelper(this).Handle;
        var dpi = VisualTreeHelper.GetDpi(this);
        foreach (var (target, host, fallback) in _frames)
        {
            fallback.Visibility = Visibility.Visible;
            if (!target.Available || (GetWindowDisplayAffinity(target.Handle, out uint affinity) && affinity != 0) ||
                host.ActualWidth <= 0 || host.ActualHeight <= 0 ||
                DwmRegisterThumbnail(hwnd, target.Handle, out var handle) != 0) continue;
            if (DwmQueryThumbnailSourceSize(handle, out var source) == 0 && source.W > 0 && source.H > 0)
            {
                var point = host.TranslatePoint(new Point(), this);
                var rect = Fit(new Rect(point, host.RenderSize), source.W, source.H);
                var props = new Properties
                {
                    Flags = 1 | 4 | 8, Visible = 1, Opacity = 255,
                    Destination = new NativeRect
                    {
                        Left = (int)Math.Round(rect.Left * dpi.DpiScaleX), Top = (int)Math.Round(rect.Top * dpi.DpiScaleY),
                        Right = (int)Math.Round(rect.Right * dpi.DpiScaleX), Bottom = (int)Math.Round(rect.Bottom * dpi.DpiScaleY)
                    }
                };
                if (DwmUpdateThumbnailProperties(handle, ref props) == 0)
                {
                    fallback.Visibility = Visibility.Hidden;
                    _thumbnails.Add(handle);
                    continue;
                }
            }
            DwmUnregisterThumbnail(handle);
        }
    }

    internal static Point Placement(Rect work, Rect anchor, Size size, DockSide side)
    {
        double x = side switch
        {
            DockSide.Left => anchor.Right + 12,
            DockSide.Right => anchor.Left - size.Width - 12,
            _ => anchor.Left + (anchor.Width - size.Width) / 2
        };
        double y = side == DockSide.Bottom ? anchor.Top - size.Height - 12 : anchor.Top + (anchor.Height - size.Height) / 2;
        return new Point(Math.Clamp(x, work.Left + 6, Math.Max(work.Left + 6, work.Right - size.Width - 6)),
            Math.Clamp(y, work.Top + 6, Math.Max(work.Top + 6, work.Bottom - size.Height - 6)));
    }
}
