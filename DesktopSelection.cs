using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace WinBar;

internal sealed partial class DesktopHome
{
    private Border? _anchor;
    private void Mark(Border tile)
    {
        _selected.Add(tile);
        tile.Background = SelectedBg;
    }

    private void SelectAll(Fence panel)
    {
        if (panel.Group.Collapsed && !panel.Unrolled) return;
        ClearSelection();
        foreach (var icon in panel.Icons.Values) Mark(icon.Tile);
        _anchor = panel.Icons.Values.FirstOrDefault().Tile;
    }

    private bool RangeSelect(Fence panel, Border tile, bool add)
    {
        var tiles = panel.Icons.Values.Select(i => i.Tile).ToList();
        int from = _anchor == null ? -1 : tiles.IndexOf(_anchor), to = tiles.IndexOf(tile);
        if (from < 0 || to < 0) return false;
        if (!add) ClearSelection();
        for (int i = Math.Min(from, to); i <= Math.Max(from, to); i++) Mark(tiles[i]);
        return true;
    }

    // Start only in unused panel space; the gaps between panels remain click-through.
    private void BeginBox(Fence panel, MouseButtonEventArgs down)
    {
        var host = panel.Body;
        var start = down.GetPosition(host);
        if (!Keyboard.Modifiers.HasFlag(ModifierKeys.Control)) ClearSelection();
        var keep = _selected.ToArray();
        if (!host.CaptureMouse()) return;
        down.Handled = true;
        var box = new Border { BorderBrush = DropEdge, BorderThickness = new Thickness(1),
            Background = SelectedBg, IsHitTestVisible = false, CornerRadius = new CornerRadius(3) };
        Panel.SetZIndex(box, 50);
        _canvas.Children.Add(box);
        void Move(object sender, MouseEventArgs e)
        {
            if (e.LeftButton != MouseButtonState.Pressed) { host.ReleaseMouseCapture(); return; }
            var r = new Rect(start, e.GetPosition(host));
            r.Intersect(new Rect(host.RenderSize));
            if (r.IsEmpty) return;
            var pos = host.TranslatePoint(r.TopLeft, _canvas);
            Canvas.SetLeft(box, pos.X); Canvas.SetTop(box, pos.Y);
            box.Width = r.Width; box.Height = r.Height;
            ClearSelection();
            foreach (var t in keep) Mark(t);
            foreach (var (_, tile) in panel.Icons.Values)
                if (r.IntersectsWith(new Rect(tile.TranslatePoint(new Point(), host), tile.RenderSize))) Mark(tile);
        }
        void Up(object sender, MouseButtonEventArgs e) { host.ReleaseMouseCapture(); e.Handled = true; }
        void End(object sender, MouseEventArgs e)
        {
            host.PreviewMouseMove -= Move;
            host.PreviewMouseLeftButtonUp -= Up;
            host.LostMouseCapture -= End;
            _canvas.Children.Remove(box);
        }
        host.PreviewMouseMove += Move;
        host.PreviewMouseLeftButtonUp += Up;
        host.LostMouseCapture += End;
    }
}
