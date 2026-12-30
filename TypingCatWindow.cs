using System;
using System.ComponentModel;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Microsoft.Win32;

namespace WinBar;

internal sealed class TypingCatWindow : Window
{
    private readonly TypingCatView _cat = new();
    private readonly CatMotion _motion = new();
    private long _nextBlink = Environment.TickCount64 + 3200, _nextTap;
    private bool _rendering, _near;

    internal static bool ShouldShow(Config config, bool safeMode, bool locked, bool fullScreen, bool game) =>
        config.ShowTypingCat && !safeMode && !locked && !fullScreen && !game && !config.PresentationPrivacy;

    internal TypingCatWindow()
    {
        Title = "WinBar 键盘猫";
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowActivated = ShowInTaskbar = Focusable = IsHitTestVisible = false;
        Content = _cat;
        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            Native.MakeNoActivate(hwnd);
            long style = Native.GetWindowLongPtr(hwnd, Native.GWL_EXSTYLE).ToInt64();
            Native.SetWindowLongPtr(hwnd, Native.GWL_EXSTYLE, new IntPtr(style | 0x20 /* WS_EX_TRANSPARENT */));
        };
        Place();
        DpiChanged += (_, _) => Dispatcher.BeginInvoke(Place);
        IsVisibleChanged += (_, _) =>
        {
            WinKeyPeek.WatchTyping(IsVisible);
            if (!IsVisible) StopRendering();
        };
        SystemParameters.StaticPropertyChanged += WorkAreaChanged;
        SystemEvents.DisplaySettingsChanged += DisplayChanged;
        Closed += (_, _) =>
        {
            WinKeyPeek.WatchTyping(false);
            StopRendering();
            SystemParameters.StaticPropertyChanged -= WorkAreaChanged;
            SystemEvents.DisplaySettingsChanged -= DisplayChanged;
        };
    }

    private void WorkAreaChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SystemParameters.WorkArea)) Dispatcher.BeginInvoke(Place);
    }

    private void DisplayChanged(object? sender, EventArgs e) => Dispatcher.BeginInvoke(Place);

    internal static Rect Bounds(Rect work, Config config)
    {
        double width = config.TypingCatSize switch { 0 => 116, 2 => 196, _ => 154 };
        double height = width * 144 / 200;
        double x = config.TypingCatOnLeft
            ? work.Left + 14 + (config.Dock == DockSide.Left ? LeftStrip.ReservedWidth : 0)
            : work.Right - width - 14 - (config.Dock == DockSide.Right ? LeftStrip.ReservedWidth : 0);
        double y = work.Bottom - height - 8 - (config.Dock == DockSide.Bottom ? LeftStrip.ReservedWidth : 0);
        return new Rect(Math.Clamp(x, work.Left, Math.Max(work.Left, work.Right - width)),
            Math.Max(work.Top, y), width, height);
    }

    internal void Place()
    {
        var bounds = Bounds(SystemParameters.WorkArea, App.Config);
        Width = bounds.Width;
        Height = bounds.Height;
        Left = bounds.X;
        Top = bounds.Y;
    }

    // Shares the pointer sample with the bars. Render frames only during a tap or blink.
    internal void Poll()
    {
        if (!IsVisible) return;
        if (EdgeAutoHide.Pointer(out var cursor))
        {
            var dpi = VisualTreeHelper.GetDpi(this);
            double x = cursor.X / dpi.DpiScaleX - Left, y = cursor.Y / dpi.DpiScaleY - Top;
            bool near = x >= -6 && x <= Width + 6 && y >= -6 && y <= Height + 6;
            if (_near != near)
            {
                _near = near;
                BeginAnimation(OpacityProperty, new DoubleAnimation(near ? 0.1 : 1, TimeSpan.FromMilliseconds(125)));
            }
        }

        long now = Environment.TickCount64;
        if (now >= _nextTap && WinKeyPeek.TakeTypingTap())
        {
            _motion.Tap(now);
            _nextTap = now + 55;
        }
        else if (now >= _nextBlink)
        {
            _motion.Blink(now);
            _nextBlink = now + Random.Shared.Next(3600, 6700);
        }
        else return;
        if (_rendering) return;
        _rendering = true;
        CompositionTarget.Rendering += Animate;
    }

    private void Animate(object? sender, EventArgs e)
    {
        long now = Environment.TickCount64;
        _cat.Draw(_motion.At(now));
        if (!_motion.Moving(now)) StopRendering();
    }

    private void StopRendering()
    {
        if (!_rendering) return;
        CompositionTarget.Rendering -= Animate;
        _rendering = false;
    }
}
