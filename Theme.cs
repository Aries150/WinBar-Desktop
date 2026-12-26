using System;
using System.IO;
using System.Windows;
using System.Windows.Media;
using Microsoft.Win32;

namespace WinBar
{
    /// <summary>
    /// macOS-style light and dark appearance. The brushes go into the application resources under the
    /// keys the XAML uses (Fg, FgDim, Accent, PopupBg, …) before any window is built; a change of
    /// appearance restarts WinBar so every window is rebuilt with the new set.
    /// </summary>
    internal static class Theme
    {
        /// <summary>"auto" follows the Windows mode for the taskbar and Start; "light" or "dark" fix it.</summary>
        public static string Appearance { get; private set; } = "auto";
        public static bool Dark { get; private set; } = true;

        // Acrylic tints (#AARRGGBB over the blur) for the windows that carry a live backdrop.
        /// <summary>The floating top bar.</summary>
        public static Color BarTint => Dark ? Color.FromArgb(0x60, 0x1C, 0x1D, 0x22) : Color.FromArgb(0xA0, 0xF6, 0xF6, 0xF8);
        /// <summary>The dock.</summary>
        public static Color DockTint => Dark ? Color.FromArgb(0x58, 0x1E, 0x1E, 0x22) : Color.FromArgb(0x38, 0xEE, 0xF0, 0xF5);
        /// <summary>Small floating panels with a backdrop (window previews).</summary>
        public static Color PanelTint => Dark ? Color.FromArgb(0x70, 0x1C, 0x1D, 0x22) : Color.FromArgb(0xB8, 0xF6, 0xF6, 0xF8);
        /// <summary>Large sheets: the app library and its dialogs.</summary>
        public static Color SheetTint => Dark ? Color.FromArgb(0xA8, 0x1C, 0x1D, 0x22) : Color.FromArgb(0xC8, 0xF2, 0xF2, 0xF5);

        private static bool SystemDark()
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
                return key?.GetValue("SystemUsesLightTheme") is int v ? v == 0 : true;
            }
            catch { return true; }
        }

        private static bool Resolve(string appearance) => appearance switch
        {
            "light" => false,
            "dark" => true,
            _ => SystemDark(),
        };

        /// <summary>Puts the colors and fonts for the configured appearance into the app's resources.</summary>
        public static void Load(Application app, string? appearance)
        {
            Appearance = appearance is "light" or "dark" ? appearance : "auto";
            Dark = Resolve(Appearance);
            var r = app.Resources;

            void Set(string key, uint argb)
            {
                var b = new SolidColorBrush(Color.FromArgb((byte)(argb >> 24), (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb));
                b.Freeze();
                r[key] = b;
            }

            if (Dark)
            {
                Set("Fg", 0xFFF5F5F7);
                Set("FgDim", 0x99EBEBF5);       // macOS secondaryLabel
                Set("FgFaint", 0x4DEBEBF5);     // tertiary: disabled
                Set("Stroke", 0x1FFFFFFF);
                Set("Hover", 0x1AFFFFFF);
                Set("Pressed", 0x2EFFFFFF);
                Set("Accent", 0xFF0A84FF);      // systemBlue (dark)
                Set("OnAccent", 0xFFFFFFFF);
                Set("PopupBg", 0xF62A2A2D);
                Set("PopupEdge", 0x33FFFFFF);
                Set("ControlBg", 0x14FFFFFF);
                Set("Track", 0x33FFFFFF);
                Set("SwitchOff", 0x3DFFFFFF);
                Set("SelectedBg", 0x4D0A84FF);
                Set("Danger", 0xFFFF453A);
                Set("Warning", 0xFFFF9F0A);
                Set("Caution", 0xFFFFD60A);
                Set("Success", 0xFF30D158);
                Set("PinOffBg", 0x26FFFFFF);
                Set("DockSep", 0x40FFFFFF);
                Set("SegmentOn", 0xFF5C5C61);    // the raised segment of a segmented control
                Set("WidgetBg", 0x8C1E1E22);     // desktop widgets over the wallpaper
                Set("WidgetHoverBg", 0xA61E1E22);
                Set("WidgetEdge", 0x26FFFFFF);
                Set("TodayBg", 0xFFCE3039);
                Set("TomorrowBg", 0xFF513316);
                Set("TomorrowFg", 0xFFFFBD68);
                Set("DayAfterBg", 0xFF14395D);
                Set("DayAfterFg", 0xFF8FCAFF);
                Set("BadgeBg", 0xD02A2B30);
            }
            else
            {
                Set("Fg", 0xFF1D1D1F);
                Set("FgDim", 0x993C3C43);
                Set("FgFaint", 0x4D3C3C43);
                Set("Stroke", 0x1A000000);
                Set("Hover", 0x0F000000);
                Set("Pressed", 0x1F000000);
                Set("Accent", 0xFF007AFF);      // systemBlue (light)
                Set("OnAccent", 0xFFFFFFFF);
                Set("PopupBg", 0xF8F6F6F7);
                Set("PopupEdge", 0x1F000000);
                Set("ControlBg", 0x0D000000);
                Set("Track", 0x1F000000);
                Set("SwitchOff", 0x29787880);
                Set("SelectedBg", 0x33007AFF);
                Set("Danger", 0xFFFF3B30);
                Set("Warning", 0xFFFF9500);
                Set("Caution", 0xFFD9A400);
                Set("Success", 0xFF34C759);
                Set("PinOffBg", 0x40FFFFFF);
                Set("DockSep", 0x26000000);
                Set("SegmentOn", 0xFFFFFFFF);
                Set("WidgetBg", 0xB8F5F5F7);
                Set("WidgetHoverBg", 0xD9F5F5F7);
                Set("WidgetEdge", 0x80FFFFFF);
                Set("TodayBg", 0xFFCC2835);
                Set("TomorrowBg", 0xFFFFE9CF);
                Set("TomorrowFg", 0xFF924500);
                Set("DayAfterBg", 0xFFDBECFF);
                Set("DayAfterFg", 0xFF0058B5);
                Set("BadgeBg", 0xE0FFFFFF);
            }

            // PingFang SC (installed for all users) for text, its Medium face for emphasis, as on a Mac.
            // Without it WPF falls through the list to Microsoft YaHei, so nothing breaks.
            r["UiFont"] = new FontFamily("PingFang SC, Microsoft YaHei UI, Segoe UI");
            string medium = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Fonts), "PingFang Medium.ttf");
            r["UiFontMedium"] = File.Exists(medium)
                ? new FontFamily(new Uri(medium).AbsoluteUri + "#PingFang SC, Microsoft YaHei UI, Segoe UI")
                : new FontFamily("PingFang SC, Microsoft YaHei UI, Segoe UI");
        }

        /// <summary>Switches the appearance by hand (saved, then WinBar restarts to rebuild its windows).</summary>
        public static void Set(string appearance)
        {
            if (appearance == Appearance) return;
            App.Config.Appearance = appearance;
            App.Config.Save();
            if (Resolve(appearance) != Dark) ((App)Application.Current).Restart();
            else Appearance = appearance;   // same look: nothing to rebuild
        }

        /// <summary>While following Windows, restart when the Windows mode flips.</summary>
        public static void Watch()
        {
            SystemEvents.UserPreferenceChanged += (s, e) =>
            {
                if (e.Category != UserPreferenceCategory.General || Appearance != "auto") return;
                if (SystemDark() == Dark) return;
                Application.Current.Dispatcher.BeginInvoke(() =>
                {
                    if (Appearance == "auto" && SystemDark() != Dark)
                    {
                        Config.Log("Windows appearance changed; restarting");
                        ((App)Application.Current).Restart();
                    }
                });
            };
        }
    }
}
