using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace WinBar
{
    internal enum DockSide { Left, Right, Bottom }

    internal class LaunchGroup
    {
        public string Name { get; set; } = "";
        public List<string> Items { get; set; } = new();
        /// <summary>The group's desktop panel (x, y, width, height) within the free desktop; null = placed automatically.</summary>
        public double[]? Box { get; set; }
        /// <summary>The desktop panel is rolled up to its title bar (it unrolls while the pointer is on it).</summary>
        public bool Collapsed { get; set; }
        /// <summary>Kept in the launcher but not shown as a desktop panel.</summary>
        public bool HiddenOnDesktop { get; set; }
    }

    internal partial class Config
    {
        public List<string> Pinned { get; set; } = new();
        /// <summary>Dock always shown (floating over windows) instead of auto-hiding.</summary>
        public bool DockPinned { get; set; }
        public bool DockPreviews { get; set; } = true;
        /// <summary>Dock on the right screen edge instead of the left.</summary>
        public bool DockOnRight { get; set; } = true;
        /// <summary>Dock along the bottom screen edge (horizontal); overrides <see cref="DockOnRight"/>.</summary>
        public bool DockAtBottom { get; set; }
        [JsonIgnore]
        public DockSide Dock => DockAtBottom ? DockSide.Bottom : DockOnRight ? DockSide.Right : DockSide.Left;
        /// <summary>Top bar always shown (floating over windows) instead of auto-hiding.</summary>
        public bool TopPinned { get; set; }
        public bool LiveIsland { get; set; } = true;
        public bool IslandDownloads { get; set; } = true;
        public bool IslandCodex { get; set; } = true;
        public bool IslandFileOperations { get; set; } = true;
        public bool IslandDrives { get; set; } = true;
        public bool IslandAccessories { get; set; } = true;
        public bool IslandPower { get; set; } = true;
        public bool IslandTraining { get; set; } = true;
        public string? TrainingFolder { get; set; }
        public List<string> MoreTrainingFolders { get; set; } = new();
        public bool ResumeTraining { get; set; }
        internal IEnumerable<string> TrainingRoots() => new[] { TrainingFolder }.Concat(MoreTrainingFolders)
            .OfType<string>().Where(p => !string.IsNullOrWhiteSpace(p)).Distinct(StringComparer.OrdinalIgnoreCase).Take(4);
        public bool KeepIslandVisible { get; set; }
        public List<string> DownloadFolders { get; set; } = new();
        /// <summary>Launchpad tabs and their items (full paths or shell "::{CLSID}" names). Null until first seeded.</summary>
        public List<LaunchGroup>? LaunchGroups { get; set; }
        /// <summary>Group that collects desktop items not assigned to any group yet.</summary>
        public string LaunchInbox { get; set; } = "桌面";
        /// <summary>The to-do widget's desktop panel (position, rolled up, hidden); the items are in todos.json.</summary>
        public LaunchGroup TodoPanel { get; set; } = new() { Name = "待办" };
        /// <summary>Number of days after today in the default agenda view.</summary>
        public int TodoDaysAhead { get; set; } = 3;
        /// <summary>Optional tray application to wait for before starting automatic sync. File name only.</summary>
        public string? SyncTriggerApp { get; set; }
        /// <summary>Paired audio device containers to disconnect once when WinBar starts at sign-in.</summary>
        public HashSet<Guid> DisconnectAudioOnLogin { get; set; } = new();
        /// <summary>The notifications widget's desktop panel (position, rolled up, hidden).</summary>
        public LaunchGroup NotifyPanel { get; set; } = new() { Name = "通知" };
        public Dictionary<string, string> FolderCommands { get; set; } = new();
        public bool CacheQuota { get; set; }
        public bool HideCodexQuota { get; set; }
        public string? GeekPath { get; set; }
        public bool HideDesktopIcons { get; set; }
        /// <summary>Show the groups as iPhone-style glass folders on the desktop (in place of Explorer's own icons).</summary>
        public bool DesktopFences { get; set; } = true;
        public bool ShowTypingCat { get; set; }
        public bool TypingCatOnLeft { get; set; }
        public int TypingCatSize { get; set; } = 1;
        public bool PresentationPrivacy { get; set; }
        public bool PauseClipboard { get; set; }
        public bool ClipboardImages { get; set; } = true;
        public bool ClearClipboardOnLock { get; set; }
        public bool PauseSearchMemory { get; set; }
        public List<string> ExcludedHistoryFolders { get; set; } = new();
        public bool GroupNotifications { get; set; }
        public bool Quiet { get; set; }
        public bool QuietGames { get; set; } = true;
        public bool LayoutLocked { get; set; }
        public bool SortInbox { get; set; }
        internal LayoutHistory Layout { get; } = new();
        /// <summary>Video wallpaper file; null picks the newest video in the wallpaper folder.</summary>
        public string? WallpaperVideo { get; set; }
        public int RotationMinutes { get; set; }
        public bool WallpaperEnabled { get; set; } = true;
        /// <summary>Toggled by double-clicking the desktop.</summary>
        public bool WallpaperPaused { get; set; }
        /// <summary>Hold the video while a maximized or full-screen window covers the desktop.</summary>
        public bool WallpaperPauseWhenCovered { get; set; } = true;
        /// <summary>Hold the video while running on battery.</summary>
        public bool WallpaperPauseOnBattery { get; set; } = true;
        /// <summary>Playback speed per video file name (1 when absent); timelapse clips look calmer slowed down.</summary>
        public Dictionary<string, double> WallpaperSpeeds { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        /// <summary>Dock apps (pinned paths or exe paths) that stay on screen as a small floating icon while the dock is hidden.</summary>
        public List<string> KeepVisible { get; set; } = new();
        /// <summary>Windows taskbar pins already taken over into <see cref="Pinned"/>.</summary>
        public List<string> SeenTaskbarPins { get; set; } = new();
        /// <summary>Names the user gave to launcher items, by item path.</summary>
        public Dictionary<string, string> ItemNames { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        /// <summary>Release WinBar's hotkeys (Ctrl+Space) while a game is in front.</summary>
        public bool PauseHotkeysInGames { get; set; } = true;
        /// <summary>Exe names always treated as games, even windowed.</summary>
        public List<string> GameProcesses { get; set; } = new();
        /// <summary>Exe names never treated as games, even full screen (e.g. a browser playing video).</summary>
        public List<string> NonGameProcesses { get; set; } = new();
        /// <summary>WinBar's macOS-style volume / brightness indicator at the top right instead of Windows' one over the dock.</summary>
        public bool OwnVolumeHud { get; set; } = true;
        /// <summary>"auto" (follow Windows), "light" or "dark".</summary>
        public string Appearance { get; set; } = "auto";
        /// <summary>Keep the installed copy independent of development builds and packaged launchers.</summary>
        public static readonly string InstallDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "WinBar");
        internal static readonly string Dir = AppContext.GetData("WinBar.DataDirectory") as string
            ?? ResolveDirectory(AppContext.BaseDirectory, Directory.Exists(InstallDir));

        internal static string ResolveDirectory(string binaryDir, bool hasInstallation)
        {
            // A development build must never write the installed copy's settings or Google queue.
            if (Path.TrimEndingDirectorySeparator(binaryDir).Equals(InstallDir, StringComparison.OrdinalIgnoreCase))
                return Path.Combine(InstallDir, "data");
            if (hasInstallation) return Path.Combine(binaryDir, "data");
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "WinBar");
        }
        private static readonly string FilePath = Path.Combine(Dir, "config.json");
        public static string LogPath => Path.Combine(Dir, "winbar.log");
        private static readonly object LogLock = new();

        public static void Log(string msg)
        {
            lock (LogLock)
            {
                try
                {
                    Directory.CreateDirectory(Dir);
                    // Keep one previous log; the current one starts over past 1 MB.
                    var info = new FileInfo(LogPath);
                    if (info.Exists && info.Length > 1_000_000) File.Move(LogPath, LogPath + ".old", overwrite: true);
                    File.AppendAllText(LogPath, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] [{Environment.ProcessId}] {msg}\n");
                }
                catch { }
            }
        }
    }
}
