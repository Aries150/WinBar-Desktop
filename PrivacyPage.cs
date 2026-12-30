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
        ((App)Application.Current).RefreshTypingCat();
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
            Row("演示隐私保护", "隐藏窗口预览、灵动岛、桌面待办、通知和剪贴板，暂停历史记录与 WinBar 提醒",
                Switch(cfg.PresentationPrivacy, SetPrivacy)),
            Row("勿扰", "暂停 WinBar 待办与同步弹窗，关闭后检查当日提醒", Switch(cfg.Quiet, on =>
            {
                cfg.Quiet = on;
                cfg.Save();
                if (on) TodoReminder.Silence();
                App.TopBar?.UpdateIslandVisibility();
            })),
            Row("游戏时勿扰", "跟随游戏快捷键暂停状态", Switch(cfg.QuietGames, on =>
            {
                cfg.QuietGames = on;
                cfg.Save();
                App.TopBar?.UpdateIslandVisibility();
            })),
            Row("按应用折叠通知", "点应用名称展开或收起通知", Switch(cfg.GroupNotifications, on =>
            {
                cfg.GroupNotifications = on;
                cfg.Save();
                NotificationFeed.RefreshView();
            }))));
        page.Children.Add(Note("只影响 WinBar。系统通知、其他应用和屏幕共享设置仍由 Windows 管理。"));
        page.Children.Add(Heading("Codex 统计"));
        async void ClearQuota()
        {
            if (!await CodexQuotaReader.Shared.ClearIndexAsync())
                MessageBox.Show(this, "未能清除统计索引，请检查数据目录权限。", "WinBar");
        }
        page.Children.Add(Card(Row("加速下次读取", "在本机保存数值、时间、文件位置与去重摘要。关闭时删除索引，不保存聊天正文、路径或密钥。",
            Switch(cfg.CacheQuota, on =>
            {
                cfg.CacheQuota = on;
                cfg.Save();
                if (!on) ClearQuota();
            })), Row("本地索引", "清除后仍保留原始会话，启用时会重新生成", Buttons(("清除", ClearQuota)))));
        page.Children.Add(Heading("剪贴板"));
        page.Children.Add(Card(
            Row("暂停记录", "保留已有历史，退出 WinBar 后清空", Switch(cfg.PauseClipboard, on =>
            {
                cfg.PauseClipboard = on;
                ClipboardHistory.CancelCapture();
                cfg.Save();
            })),
            Row("记录图片", "仅在内存保留最近 6 张，合计最多 48 MiB。关闭即清空图片", Switch(cfg.ClipboardImages, on =>
            {
                cfg.ClipboardImages = on;
                if (!on) ClipboardHistory.ClearImages();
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
