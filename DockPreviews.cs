using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace WinBar;

public partial class SideBar
{
    private DockPreviewWindow? _preview;
    private Button? _previewAnchor;
    private readonly DispatcherTimer _hoverDelay = new() { Interval = TimeSpan.FromMilliseconds(360) };
    private readonly DispatcherTimer _leaveDelay = new() { Interval = TimeSpan.FromMilliseconds(270) };
    private static bool Private => TodoReminder.Locked || App.Config.PresentationPrivacy;
    private bool PreviewAllowed => App.Config.DockPreviews && !Private && !App.SafeMode && !_autoHide.Suppressed && Hotkeys.PausedFor == null &&
        !_dragging && _openMenus == 0 && !TrayPopup.IsOpen && !WindowsPopup.IsOpen && !OverflowPopup.IsOpen;

    private void InitPreviews()
    {
        _hoverDelay.Tick += (_, _) =>
        {
            _hoverDelay.Stop();
            if (_previewAnchor is not { IsMouseOver: true } button || !PreviewAllowed ||
                Mouse.LeftButton == MouseButtonState.Pressed || Mouse.RightButton == MouseButtonState.Pressed) return;
            if (_rendered.FirstOrDefault(b => b.button == button).entry is { } entry) TryPreview(entry, button);
        };
        _leaveDelay.Tick += (_, _) =>
        {
            _leaveDelay.Stop();
            if (_preview?.IsMouseOver != true && _previewAnchor?.IsMouseOver != true) ClosePreview();
        };
        _autoHide.StateChanged += () => { if (!_autoHide.Revealed) ClosePreview(); };
        Closed += (_, _) => ClosePreview();
        ExpandedPanel.ContextMenu.Opened += (_, _) => ClosePreview();
        WindowsPopup.Closed += (_, _) =>
        {
            WindowsPanel.Children.Clear();
            WindowsPopup.PlacementTarget = null;
        };
    }

    private void Hover(AppEntry entry, Button button)
    {
        if (_previewAnchor == button && _preview != null) { _leaveDelay.Stop(); return; }
        ClosePreview();
        ShowLabel(button, Private ? (entry.Windows.Count == 0 ? "已固定项目" : $"窗口 · {entry.Windows.Count}") :
            entry.Windows.Count switch
            {
                0 => entry.Name,
                1 => entry.Windows[0].Title,
                _ => $"{entry.Name}（{entry.Windows.Count} 个窗口）"
            });
        if (entry.Windows.Count == 0 || !PreviewAllowed) return;
        _previewAnchor = button;
        _hoverDelay.Start();
    }

    private void LeavePreview(Button? origin = null)
    {
        if (origin != null && _previewAnchor != origin) return;
        _hoverDelay.Stop();
        if (_preview != null) _leaveDelay.Start();
        else _previewAnchor = null;
    }

    internal void ClosePreview()
    {
        _hoverDelay.Stop();
        _leaveDelay.Stop();
        _previewAnchor = null;
        _preview?.Close();
        _preview = null;
        HideLabel();
    }

    internal void DismissDockDetails()
    {
        ClosePreview();
        WindowsPopup.IsOpen = false;
        OverflowPopup.IsOpen = false;
    }

    private bool TryPreview(AppEntry entry, Button button)
    {
        if (!PreviewAllowed || !button.IsVisible || entry.Windows.Count == 0 ||
            PresentationSource.FromVisual(button) == null) return false;
        ClosePreview();
        try
        {
            var windows = entry.Windows.Select(w =>
            {
                var handle = w.Handle;
                Native.GetWindowThreadProcessId(handle, out uint pid);
                return new DockPreviewWindow.Target(handle, pid,
                    string.IsNullOrWhiteSpace(w.Title) ? entry.Name : w.Title, w.Icon ?? entry.Icon, close =>
                    {
                        if (w.Handle != handle || Private) return;
                        if (close) w.Close(); else BringToFront(w);
                    });
            }).Where(x => x.Available).ToArray();
            if (windows.Length == 0) return false;
            var screen = SystemParameters.WorkArea;
            var view = new DockPreviewWindow(windows, screen.Width - (Horizontal ? 0 : ActualWidth + 26));
            var origin = PresentationSource.FromVisual(button)!.CompositionTarget.TransformFromDevice.Transform(button.PointToScreen(new Point()));
            var pos = DockPreviewWindow.Placement(screen, new Rect(origin, button.RenderSize), new Size(view.Width, view.Height), App.Config.Dock);
            view.Left = pos.X;
            view.Top = pos.Y;
            _preview = view;
            _previewAnchor = button;
            view.MouseEnter += (_, _) => _leaveDelay.Stop();
            view.MouseLeave += (_, _) => LeavePreview();
            view.Closed += (_, _) =>
            {
                if (_preview != view) return;
                _preview = null;
                _previewAnchor = null;
                _leaveDelay.Stop();
            };
            view.Show();
            return true;
        }
        catch (Exception ex)
        {
            ClosePreview();
            Config.Log("Dock preview: " + ex.GetType().Name);
            return false;
        }
    }

    private void CycleWindows(AppEntry entry, MouseWheelEventArgs e)
    {
        if (!PreviewAllowed || entry.Windows.Count < 2 || e.Delta == 0) return;
        int n = entry.Windows.Count, current = entry.Windows.FindIndex(w => w.Handle == App.LastForeground);
        int next = current < 0 ? 0 : (current + n + (e.Delta > 0 ? -1 : 1)) % n;
        ClosePreview();
        if (Native.IsWindowVisible(entry.Windows[next].Handle)) BringToFront(entry.Windows[next]);
        e.Handled = true;
    }
}
