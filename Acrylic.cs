using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace WinBar
{
    /// <summary>
    /// Gives a (non-layered) window a live acrylic blur backdrop. The accent API is used instead of
    /// DWMWA_SYSTEMBACKDROP_TYPE because the system backdrop falls back to a flat color for inactive
    /// windows, and WinBar's windows are never activated.
    /// </summary>
    internal static class Acrylic
    {
        [StructLayout(LayoutKind.Sequential)] private struct AccentPolicy { public int AccentState, AccentFlags; public uint GradientColor; public int AnimationId; }
        [StructLayout(LayoutKind.Sequential)] private struct CompositionData { public int Attribute; public IntPtr Data; public int SizeOfData; }
        [StructLayout(LayoutKind.Sequential)] private struct MARGINS { public int Left, Right, Top, Bottom; }

        [DllImport("user32.dll")] private static extern int SetWindowCompositionAttribute(IntPtr hwnd, ref CompositionData data);
        [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);
        [DllImport("dwmapi.dll")] private static extern int DwmExtendFrameIntoClientArea(IntPtr hwnd, ref MARGINS margins);

        private const int ACCENT_ENABLE_GRADIENT = 1, ACCENT_ENABLE_ACRYLICBLURBEHIND = 4;
        private const int WCA_ACCENT_POLICY = 19;
        private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
        private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
        private const int DWMWA_BORDER_COLOR = 34;

        /// <param name="tint">Tint over the blur, as #AARRGGBB.</param>
        /// <param name="round">Use the Windows 11 rounded window corners: the only thing that clips the acrylic (a window region does not).</param>
        /// <param name="light">Light frame and edge, for a light tint.</param>
        /// <param name="noBorder">Leave out the DWM window edge, so the glass ends cleanly at the corners.</param>
        public static void Apply(Window window, Color tint, bool round, bool light = false, bool noBorder = false)
        {
            var hwnd = new WindowInteropHelper(window).Handle;
            if (HwndSource.FromHwnd(hwnd) is { } src) src.CompositionTarget.BackgroundColor = Colors.Transparent;

            var margins = new MARGINS { Left = -1, Right = -1, Top = -1, Bottom = -1 };
            DwmExtendFrameIntoClientArea(hwnd, ref margins);

            int dark = light ? 0 : 1;
            DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int));
            int corner = round ? 2 /*DWMWCP_ROUND*/ : 1 /*DWMWCP_DONOTROUND*/;
            DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref corner, sizeof(int));
            int border = noBorder ? unchecked((int)0xFFFFFFFE) /*DWMWA_COLOR_NONE*/
                       : light ? 0x00DCDCDC : 0x00403C3A; // COLORREF 0x00BBGGRR: subtle edge
            DwmSetWindowAttribute(hwnd, DWMWA_BORDER_COLOR, ref border, sizeof(int));

            SetAccent(window, tint, blur: true);
        }

        /// <summary>
        /// Acrylic blur, or a flat color: a blurred window is slow to compose while it moves, so bars
        /// that follow a dragged window go flat for the drag.
        /// </summary>
        public static void SetAccent(Window window, Color tint, bool blur)
        {
            var hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd == IntPtr.Zero) return;
            var accent = new AccentPolicy
            {
                AccentState = blur ? ACCENT_ENABLE_ACRYLICBLURBEHIND : ACCENT_ENABLE_GRADIENT,
                GradientColor = (uint)(tint.A << 24 | tint.B << 16 | tint.G << 8 | tint.R), // AABBGGRR
            };
            int size = Marshal.SizeOf<AccentPolicy>();
            IntPtr ptr = Marshal.AllocHGlobal(size);
            try
            {
                Marshal.StructureToPtr(accent, ptr, false);
                var data = new CompositionData { Attribute = WCA_ACCENT_POLICY, Data = ptr, SizeOfData = size };
                SetWindowCompositionAttribute(hwnd, ref data);
            }
            finally { Marshal.FreeHGlobal(ptr); }
        }

        /// <summary>Switches a window between rounded and square corners.</summary>
        public static void SetRound(Window window, bool round)
        {
            int corner = round ? 2 /*DWMWCP_ROUND*/ : 1 /*DWMWCP_DONOTROUND*/;
            DwmSetWindowAttribute(new WindowInteropHelper(window).Handle, DWMWA_WINDOW_CORNER_PREFERENCE, ref corner, sizeof(int));
        }

        // The bars' and panels' tints follow the appearance: see Theme.
        /// <summary>Light tint for bars that sit on (mostly light-themed) app windows.</summary>
        public static readonly Color LightTint = Color.FromArgb(0xD0, 0xF3, 0xF3, 0xF5);
    }
}
