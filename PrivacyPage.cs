using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;

namespace WinBar;

internal sealed partial class SettingsWindow
{
    internal static void SetPrivacy(bool value)
    {
        App.Config.PresentationPrivacy = value;
        App.Config.Save();
        ClipboardHistory.CancelCapture();
        if (value) { TodoReminder.Silence(); Launchpad.ForgetQuery(); }
        App.TopBar?.PrivacyChanged();
        DesktopFences.Refresh();
        Launchpad.GroupsChanged();
        _open?.Reload();
    }

    private UIElement PrivacyPage()
    {
        var page = Page();
        var cfg = App.Config;
        void Forget(Func<string, bool> match)
        {
            if (!SearchMemory.Forget(match)) MessageBox.Show(this, "清理尚未写入磁盘，请检查数据目录。", "WinBar");
            Launchpad.GroupsChanged();
        }
        page.Children.Add(Card(
            Row("演示隐私保护", "隐藏桌面待办、通知和剪贴板预览，暂停两类历史记录与 WinBar 提醒",
                Switch(cfg.PresentationPrivacy, SetPrivacy)),
            Row("勿扰", "暂停 WinBar 待办与同步弹窗，关闭后检查当日提醒", Switch(cfg.Quiet, on =>
            {
                cfg.Quiet = on;
                cfg.Save();
                if (on) TodoReminder.Silence();
            })),
            Row("游戏时勿扰", "跟随游戏快捷键暂停状态", Switch(cfg.QuietGames, on => { cfg.QuietGames = on; cfg.Save(); })),
            Row("按应用折叠通知", "点应用名称展开或收起通知", Switch(cfg.GroupNotifications, on =>
            {
                cfg.GroupNotifications = on;
                cfg.Save();
                NotificationFeed.RefreshView();
            }))));
        page.Children.Add(Note("只影响 WinBar。系统通知、其他应用和屏幕共享设置仍由 Windows 管理。"));
        page.Children.Add(Heading("剪贴板"));
        page.Children.Add(Card(
            Row("暂停记录", "保留已有历史，退出 WinBar 后清空", Switch(cfg.PauseClipboard, on =>
            {
                cfg.PauseClipboard = on;
                ClipboardHistory.CancelCapture();
                cfg.Save();
            })),
            Row("锁屏后清空记录", "仅清空 WinBar 历史", Switch(cfg.ClearClipboardOnLock, on => { cfg.ClearClipboardOnLock = on; cfg.Save(); })),
            Row("本次会话", null, Buttons(("清空历史", ClipboardHistory.Clear)))));
        page.Children.Add(Heading("启动台"));
        page.Children.Add(Card(
            Row("暂停搜索记忆", "暂停记录和个性化排序，不清除历史", Switch(cfg.PauseSearchMemory, on =>
            {
                cfg.PauseSearchMemory = on;
                cfg.Save();
                Launchpad.GroupsChanged();
            })),
            Row("本机搜索记忆", "保存打开的路径和关联搜索词。也可右键单个搜索结果忘记记录。", Buttons(("清空", () =>
            {
                if (MessageBox.Show(this, "清空本机 WinBar 搜索记忆？", "WinBar", MessageBoxButton.OKCancel) == MessageBoxResult.OK)
                    Forget(_ => true);
            }))),
            Row("排除目录", "停止记录该目录下的项目，同时移除已有关联记录。文件仍可搜索。", Buttons(("添加目录", () =>
            {
                var picker = new Microsoft.Win32.OpenFolderDialog { Title = "排除目录并清除该目录的搜索记忆" };
                if (picker.ShowDialog(this) != true) return;
                string folder = picker.FolderName;
                if (!cfg.ExcludedHistoryFolders.Contains(folder, StringComparer.OrdinalIgnoreCase))
                    cfg.ExcludedHistoryFolders = [.. cfg.ExcludedHistoryFolders, folder];
                cfg.Save();
                Forget(path => SearchMemory.Under(path, folder));
                Reload();
            })))));
        foreach (var folder in cfg.ExcludedHistoryFolders)
            page.Children.Add(Card(Row(folder, null, Buttons(("移除", () =>
            {
                cfg.ExcludedHistoryFolders = cfg.ExcludedHistoryFolders.Where(x => x != folder).ToList();
                cfg.Save();
                Reload();
            })))));
        return page;
    }
}
