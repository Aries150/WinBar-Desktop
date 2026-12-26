using System;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;

namespace WinBar;

internal sealed partial class SettingsWindow
{
    private void AddLayoutControls(StackPanel page)
    {
        var cfg = App.Config;
        void Change(Action action)
        {
            try { action(); DesktopFences.Refresh(); Launchpad.GroupsChanged(); Reload(); }
            catch (Exception ex) { MessageBox.Show(this, "布局操作失败：" + ex.Message, "WinBar"); }
        }
        page.Children.Add(Card(
            Row("固定组件位置和大小", "仍可整理图标和收起分组", Switch(cfg.LayoutLocked, value => { cfg.LayoutLocked = value; cfg.Save(); })),
            Row("自动整理收件组", "发现新桌面项目后，按文件类型和名称排列收件组", Switch(cfg.SortInbox, value => { cfg.SortInbox = value; cfg.Save(); })),
            Row("布局历史", $"本次可撤销 {cfg.Layout.Count} 步，最多保留 20 步", Buttons(
                ("撤销", cfg.Layout.Count > 0 ? () => Change(() => DesktopFences.Undo()) : null),
                ("重做", cfg.Layout.CanRedo ? () => Change(() => DesktopFences.Undo(true)) : null))),
            Row("手动快照", "保存在本机 layouts 目录，包含分组名称和项目路径", Buttons(
                ("保存快照", () => Change(() => LayoutHistory.SaveSnapshot(cfg)))))));
        page.Children.Add(Note("从组内空白处拖动框选，Shift 连选，Ctrl+A 全选本组。Ctrl+Z 撤销布局，Ctrl+Y 重做。增删文件后撤销记录会重置。"));
        try
        {
            foreach (var path in LayoutHistory.Snapshots())
            {
                page.Children.Add(Card(Row(File.GetLastWriteTime(path).ToString("yyyy-MM-dd HH:mm:ss"), "只调整分组，新增项目保留在收件组",
                    Buttons(("恢复布局", () =>
                    {
                        if (MessageBox.Show(this, "将按快照重新分组。不会移动、删除或恢复磁盘文件。继续吗？", "恢复布局",
                            MessageBoxButton.OKCancel) == MessageBoxResult.OK)
                            Change(() => LayoutHistory.RestoreSnapshot(cfg, path));
                    })))));
            }
        }
        catch (Exception) { page.Children.Add(Note("无法读取布局快照目录。")); }
    }
}
