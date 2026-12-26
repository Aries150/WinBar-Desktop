using System;
using System.IO;
using System.Linq;

namespace WinBar
{
    /// <summary>
    /// The videos in the wallpaper folder and moving between them by hand (the top bar's wallpaper
    /// button, the dock's wallpaper menu, the settings). The order is the folder's, by name.
    /// </summary>
    internal static class WallpaperRotation
    {
        /// <summary>The videos in the folder, by name.</summary>
        public static string[] Videos() =>
            Directory.Exists(VideoWallpaper.Folder)
                ? Directory.EnumerateFiles(VideoWallpaper.Folder)
                    .Where(VideoWallpaper.IsWallpaper)
                    .OrderBy(f => Path.GetFileName(f), StringComparer.OrdinalIgnoreCase).ToArray()
                : Array.Empty<string>();

        /// <summary>Plays the video after the current one (the first after the last).</summary>
        public static void Next()
        {
            var videos = Videos();
            if (videos.Length == 0) return;
            string? current = VideoWallpaper.FindVideo();
            int at = current == null ? -1 : Array.FindIndex(videos, v => v.Equals(current, StringComparison.OrdinalIgnoreCase));
            Use(videos[(at + 1) % videos.Length]);
        }

        /// <summary>Plays this video from now on (and turns the video wallpaper on).</summary>
        public static void Use(string video)
        {
            VideoWallpaper.CancelPendingSelection();
            App.Config.WallpaperVideo = video;
            App.Config.WallpaperEnabled = true;
            App.Config.Save();
            App.StartWallpaper();
            Changed?.Invoke();
        }

        public static event Action? Changed;

        /// <summary>A readable name: the file name without its extension and a trailing size such as "-2560x1440".</summary>
        public static string NameOf(string path)
        {
            string n = Path.GetFileNameWithoutExtension(path);
            n = System.Text.RegularExpressions.Regex.Replace(n, @"[-_ ]?\d{3,4}x\d{3,4}$", "");
            n = System.Text.RegularExpressions.Regex.Replace(n, @"[-_ ]?moewalls[-_.]com$", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            n = n.Replace('-', ' ').Replace('_', ' ').Trim();
            return n.Length > 0 ? char.ToUpperInvariant(n[0]) + n[1..] : Path.GetFileName(path);
        }
    }
}
