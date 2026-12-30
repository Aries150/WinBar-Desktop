using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace WinBar;

public partial class SideBar
{
    private void PinFolder_Click(object sender, RoutedEventArgs e) => PinFolder(this);

    internal void PinFolder(Window owner)
    {
        var picker = new Microsoft.Win32.OpenFolderDialog { Title = "固定文件夹到 Dock", AddToRecent = false };
        if (picker.ShowDialog(owner) == true) PinPath(picker.FolderName);
    }

    // A bounded, one-level snapshot on demand. Avoid reading all of a large drive
    // or loading file previews from cloud placeholders.
    internal static (FileSystemInfo[] Files, bool More) ReadStack(string directory)
    {
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = false, IgnoreInaccessible = false,
            AttributesToSkip = FileAttributes.Hidden | FileAttributes.System
        };
        var items = new DirectoryInfo(directory).EnumerateFileSystemInfos("*", options)
            .Take(512).OrderByDescending(f => f.LastWriteTimeUtc).ThenBy(f => f.Name, StringComparer.CurrentCultureIgnoreCase)
            .Take(13).ToArray();
        return (items.Take(12).ToArray(), items.Length > 12);
    }

    private async void ShowStack(AppEntry entry, Button anchor)
    {
        if (entry.LaunchPath is not { } path || Private) return;
        if (WindowsPopup.IsOpen && WindowsPopup.PlacementTarget == anchor) { WindowsPopup.IsOpen = false; return; }
        WindowsPanel.Children.Clear();
        WindowsPanel.Width = 372;
        var header = new DockPanel { Margin = new Thickness(9, 5, 4, 8) };
        var open = new Button
        {
            Style = (Style)FindResource("CcRow"), Padding = new Thickness(7, 4, 7, 4),
            Content = new TextBlock { Style = (Style)FindResource("Label"), Foreground = (Brush)FindResource("Accent"), Text = "打开文件夹" }
        };
        open.Click += (_, _) => { WindowsPopup.IsOpen = false; Launch(entry); };
        DockPanel.SetDock(open, Dock.Right);
        header.Children.Add(open);
        header.Children.Add(new TextBlock
        {
            Style = (Style)FindResource("LabelStrong"), Text = entry.Name, FontSize = 14,
            VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis
        });
        WindowsPanel.Children.Add(header);
        var grid = new WrapPanel { Width = 360, HorizontalAlignment = HorizontalAlignment.Center };
        WindowsPanel.Children.Add(grid);
        var hint = new TextBlock
        {
            Style = (Style)FindResource("Label"), FontSize = 11, Text = "正在读取…", Foreground = (Brush)FindResource("FgDim"),
            HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(4, 6, 4, 7)
        };
        WindowsPanel.Children.Add(hint);
        WindowsPopup.PlacementTarget = anchor;
        WindowsPopup.IsOpen = true;
        try
        {
            var (files, more) = await Task.Run(() => ReadStack(path));
            if (Private || !WindowsPopup.IsOpen || grid.Parent != WindowsPanel) return;
            hint.Text = files.Length == 0 ? "文件夹为空" : more ? "按修改时间显示 12 项，打开文件夹查看全部" : $"共 {files.Length} 项";
            foreach (var file in files)
            {
                string target = file.FullName;
                var icon = new Image { Width = 42, Height = 42, Margin = new Thickness(0, 0, 0, 6) };
                var body = new StackPanel { Width = 80 };
                body.Children.Add(icon);
                body.Children.Add(new TextBlock
                {
                    Style = (Style)FindResource("Label"), FontSize = 11.5, TextAlignment = TextAlignment.Center,
                    TextTrimming = TextTrimming.CharacterEllipsis, Text = file.Name
                });
                var btn = new Button
                {
                    Style = (Style)FindResource("BarButton"), Padding = new Thickness(4), Width = 90, Height = 84,
                    Content = body, ToolTip = file.Name
                };
                btn.Click += (_, _) =>
                {
                    WindowsPopup.IsOpen = false;
                    if (Private) return;
                    try
                    {
                        if (file is not DirectoryInfo || !Launchpad.OpenInFileManager(target)) AppLauncher.Open(target);
                    }
                    catch (Exception ex) { Config.Log("Stack: " + ex.GetType().Name); }
                };
                grid.Children.Add(btn);
                IconHelper.GetAsync(target, 64, source => { if (grid.Parent == WindowsPanel) icon.Source = source; });
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            hint.Text = "暂时无法读取此文件夹";
        }
    }
}
