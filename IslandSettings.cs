using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;

namespace WinBar;

internal sealed partial class SettingsWindow
{
    private void AddIslandSettings(StackPanel page)
    {
        var c = App.Config;
        void Save()
        {
            c.Save();
            App.TopBar?.ConfigureIsland();
        }

        page.Children.Add(Heading("灵动岛"));
        var toggles = new List<UIElement>
        {
            Row("显示灵动岛", "点击顶栏中间的胶囊，查看各个对话和下载进度", Switch(c.LiveIsland, on =>
            {
                c.LiveIsland = on;
                Save();
                Reload();
            }))
        };
        if (c.LiveIsland)
        {
            toggles.Add(Row("顶栏收起后仍显示", "关闭时，开始、需要回复或完成时短暂出现。勿扰、游戏和全屏时不弹出",
                Switch(c.KeepIslandVisible, on =>
                {
                    c.KeepIslandVisible = on;
                    c.Save();
                    App.TopBar?.UpdateIslandVisibility();
                })));
            toggles.Add(Row("Codex 对话与提醒", "在本机读取对话名、任务状态和提问标记。演示隐私保护时隐藏",
                Switch(c.IslandCodex, on => { c.IslandCodex = on; Save(); })));
            toggles.Add(Row("下载活动", "支持 Chrome、Edge、IDM、百度网盘。进度取自应用，临时文件变化只提示活动",
                Switch(c.IslandDownloads, on => { c.IslandDownloads = on; Save(); Reload(); })));
            toggles.Add(Row("文件操作", "显示资源管理器报告的复制、移动等进度，点击回到操作窗口",
                Switch(c.IslandFileOperations, on => { c.IslandFileOperations = on; Save(); })));
            toggles.Add(Row("磁盘插拔", "接入时显示盘符和可用空间，移除时短暂提醒",
                Switch(c.IslandDrives, on => { c.IslandDrives = on; Save(); })));
            toggles.Add(Row("耳机与手柄", "蓝牙耳机、DualSense 和 Xbox 手柄的连接状态。仅在设备上报时显示电量",
                Switch(c.IslandAccessories, on => { c.IslandAccessories = on; Save(); })));
            toggles.Add(Row("充电动画", "接通电源时闪过一道绿光，拔下电源或充满时短暂提示",
                Switch(c.IslandPower, on => { c.IslandPower = on; Save(); })));
            toggles.Add(Row("模型训练", "接收本机上报脚本和实验目录日志，显示进度、损失和结束状态",
                Switch(c.IslandTraining, on => { c.IslandTraining = on; Save(); Reload(); })));
        }
        page.Children.Add(Card(toggles.ToArray()));
        if (!c.LiveIsland) return;
        if (c.IslandTraining)
        {
            void PickTraining()
            {
                var picker = new Microsoft.Win32.OpenFolderDialog { Title = "选择存放训练日志的实验目录", AddToRecent = false };
                if (picker.ShowDialog(this) != true) return;
                if (!DownloadActivity.LocalFolder(picker.FolderName))
                {
                    MessageBox.Show(this, "请选择本地实验目录，避免选择整块磁盘、链接或网络共享。", "WinBar");
                    return;
                }
                string path = picker.FolderName;
                if (c.TrainingRoots().Any(r => SearchMemory.Under(path, r) || SearchMemory.Under(r, path)))
                {
                    MessageBox.Show(this, "这个目录与已有监听范围重叠，请选择独立目录。", "WinBar");
                    return;
                }
                if (c.TrainingFolder == null) c.TrainingFolder = path;
                else c.MoreTrainingFolders = [.. c.MoreTrainingFolders, path];
                Save();
                Reload();
            }
            var roots = c.TrainingRoots().ToArray();
            var rows = new List<UIElement>
            {
                Row("实验目录", "最多 4 个独立本地目录，点击训练活动定位实验", Buttons(("添加…", roots.Length < 4 ? PickTraining : null))),
                Row("重启后恢复", "在本机保存活跃训练的相对文件名和进度时间，最多恢复 6 小时内的任务", Switch(c.ResumeTraining, on =>
                {
                    c.ResumeTraining = on;
                    Save();
                    if (!on) foreach (string root in roots) TrainingActivity.Forget(root);
                }))
            };
            foreach (string root in roots)
                rows.Add(Row(c.PresentationPrivacy ? "已隐藏目录" : root, null, Buttons(("移除", () =>
                {
                    var remaining = roots.Where(r => r != root).ToArray();
                    c.TrainingFolder = remaining.FirstOrDefault();
                    c.MoreTrainingFolders = remaining.Skip(1).ToList();
                    Save();
                    TrainingActivity.Forget(root);
                    Reload();
                }))));
            page.Children.Add(Card(rows.ToArray()));
        }
        if (!c.IslandDownloads) return;

        void Pick()
        {
            var dialog = new Microsoft.Win32.OpenFolderDialog { Title = "选择额外的下载目录", AddToRecent = false };
            if (dialog.ShowDialog(this) != true) return;
            if (!DownloadActivity.LocalFolder(dialog.FolderName))
            {
                MessageBox.Show(this, "请选择本地下载文件夹，避免选择整块磁盘、链接或网络共享。", "WinBar");
                return;
            }
            if (c.DownloadFolders.Contains(dialog.FolderName, StringComparer.OrdinalIgnoreCase)) return;
            c.DownloadFolders.Add(dialog.FolderName);
            Save();
            Reload();
        }

        var folders = new List<UIElement>
        {
            Row("额外下载目录", "自动识别常用目录，也可以补充其他目录。仅观察该层的下载临时文件，最多 8 个目录",
                Buttons(("添加…", c.DownloadFolders.Count < 8 ? Pick : null)))
        };
        foreach (var path in c.DownloadFolders)
            folders.Add(Row(c.PresentationPrivacy ? "已隐藏目录" : path, null,
                Buttons(("移除", () => { c.DownloadFolders.Remove(path); Save(); Reload(); }))));
        page.Children.Add(Card(folders.ToArray()));
        page.Children.Add(Note("演示隐私保护或锁屏时暂停灵动岛。浏览器共用下载目录时，无法区分的任务会合并显示为“浏览器”。"));
    }
}
