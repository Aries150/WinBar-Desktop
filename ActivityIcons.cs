using System;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;

namespace WinBar;

// Island icons sit on black at 22 and 36 DIPs. Do not use the light plate,
// padding or shadow that DockIcons adds to desktop and Dock shortcuts.
internal static class ActivityIcons
{
    internal const string CodexApp = "OpenAI.Codex_2p2nqsd0c76g0!App";

    private static readonly DrawingImage Codex = Draw(Knot);
    private static readonly DrawingImage IDM = Draw(Globe);
    private static readonly DrawingImage Baidu = Draw(Cloud);
    private static readonly DrawingImage Chrome = Draw(Wheel);
    private static readonly DrawingImage Edge = Draw(Wave);
    private static readonly DrawingImage Browser = Draw(Download);
    private static readonly DrawingImage Explorer = Draw(Folder);
    private static readonly DrawingImage Drive = Draw(Disk);
    private static readonly DrawingImage Training = Draw(Layers);
    private static readonly DrawingImage Headphones = Draw(Headset);
    private static readonly DrawingImage DualSense = Draw(dc => Controller(dc, false));
    private static readonly DrawingImage Xbox = Draw(dc => Controller(dc, true));
    private static readonly DrawingImage Power = Draw(dc => Battery(dc, true));
    internal static readonly DrawingImage Unplugged = Draw(dc => Battery(dc, false));
    internal static readonly DrawingImage Adapter = Draw(dc =>
    {
        var green = Blend(0x96FAB9, 0x25CA6A, 85);
        dc.DrawRoundedRectangle(green, null, new Rect(9.7, 1.7, 3.5, 10), 1.6, 1.6);
        dc.DrawRoundedRectangle(green, null, new Rect(18.8, 1.7, 3.5, 10), 1.6, 1.6);
        Fill(dc, green, "M6,10 H26 V14 C26,20 23,23 18,24 V30 H14 V24 C9,23 6,20 6,14 Z");
        dc.DrawRoundedRectangle(green, null, new Rect(4.4, 9, 23.2, 3.6), 1.7, 1.7);
    });

    internal static DrawingImage Get(LiveSource source) => source switch
    {
        LiveSource.Codex => Codex,
        LiveSource.IDM => IDM,
        LiveSource.Baidu => Baidu,
        LiveSource.Chrome => Chrome,
        LiveSource.Edge => Edge,
        LiveSource.Explorer => Explorer,
        LiveSource.Drive => Drive,
        LiveSource.Training => Training,
        LiveSource.Headphones => Headphones,
        LiveSource.DualSense => DualSense,
        LiveSource.Xbox => Xbox,
        LiveSource.Power => Power,
        _ => Browser
    };

    private static DrawingImage Draw(Action<DrawingContext> paint)
    {
        var group = new DrawingGroup();
        using (var dc = group.Open())
        {
            // A shared 32-unit grid with breathing room for the rounded ends.
            dc.DrawRectangle(Brushes.Transparent, null, new Rect(-3, -3, 38, 38));
            paint(dc);
        }
        var image = new DrawingImage(group);
        image.Freeze();
        return image;
    }

    private static Color Rgb(uint value) => Color.FromRgb((byte)(value >> 16), (byte)(value >> 8), (byte)value);
    private static LinearGradientBrush Blend(uint from, uint to, double angle = 60) =>
        new(Rgb(from), Rgb(to), angle);
    private static Pen Stroke(Brush brush, double width) => new(brush, width)
    {
        StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round
    };
    private static void Fill(DrawingContext dc, Brush color, string path) =>
        dc.DrawGeometry(color, null, Geometry.Parse(path));

    private static void Knot(DrawingContext dc)
    {
        // Six open strands share one curve. Their inner ends land on the
        // adjacent strand, keeping the hexagon and all six gaps transparent.
        var pen = Stroke(new SolidColorBrush(Rgb(0xF1F3F7)), 2.1);
        var strand = Geometry.Parse("M16,21.34 L6.75,16 V8.15 C6.75,4.33 9.85,1.25 13.65,1.25 C15.67,1.25 17.5,2.12 18.82,3.53");
        for (int turn = 0; turn < 6; ++turn)
        {
            dc.PushTransform(new RotateTransform(turn * 60, 16, 16));
            dc.DrawGeometry(null, pen, strand);
            dc.Pop();
        }
    }

    private static void Globe(DrawingContext dc)
    {
        // Keep the orbit and folded arrow legible even on a 1x display.
        var ocean = new RadialGradientBrush(Rgb(0xA1EBFF), Rgb(0x1B68DD))
        {
            GradientOrigin = new Point(.47, .18), Center = new Point(.5, .4), RadiusX = .56, RadiusY = .6
        };
        dc.DrawEllipse(ocean, null, new Point(20, 11.75), 11.3, 11.3);
        Fill(dc, Blend(0xCDFA67, 0x83D04B),
            "M9,11 Q10,3 17.6,.85 L16,3.4 18.8,5.3 16.5,7.1 17.7,9.2 14.3,12.5 12.5,11.2 Z M19,3.1 L22,1.8 25,3.5 21.4,4.4 Z");
        Fill(dc, Blend(0x5AE9FF, 0x3188FF, 85),
            "M9.3,6.1 C-3,10.5 -4,28.5 16.8,29 L19.9,21.3 C6,23.8 1.9,12.1 9.3,6.1 Z");
        Fill(dc, Blend(0xFFD753, 0x99F348, 92),
            "M9.3,6.1 C-.2,10.4 .4,24.8 17.5,25 L19.9,21.3 C8.3,22.6 3.6,14.6 9.3,6.1 Z");
        Fill(dc, Blend(0xA7FF59, 0x35D850), "M12.5,13.4 L31.7,19.1 19.5,22.7 Z");
        Fill(dc, Blend(0x3CC640, 0x09863B), "M12.5,13.4 L19.5,22.7 31.7,19.1 15.8,31.6 Z");
    }

    private static void Cloud(DrawingContext dc)
    {
        dc.DrawGeometry(null, Stroke(Blend(0x60E6FF, 0x0988FF, 8), 3.65), Geometry.Parse(
            "M10.1,14 C6.1,12.8 2.1,15.7 2.1,20 C2.1,25.45 8.55,28.35 12.5,24.3 L20.5,16 C24.3,12 29.9,15.05 29.9,20 C29.9,25.6 23.4,28.26 19.9,24.7"));
        dc.DrawGeometry(null, Stroke(Blend(0x68E8FF, 0x00A7FF, 5), 3.65), Geometry.Parse("M9.4,11.35 A6.6,6.6 0 0 1 22.6,11.35"));
        dc.DrawGeometry(null, Stroke(Blend(0xFF828E, 0xFF405F, 15), 3.65), Geometry.Parse("M9.4,11.35 A6.6,6.6 0 0 0 22.6,11.35"));
    }

    private static void Wheel(DrawingContext dc)
    {
        var blade = Geometry.Parse("M2.49,8.2 A15.6,15.6 0 0 1 29.51,8.2 H16 A7.8,7.8 0 0 0 9.245,19.9 Z");
        Brush[] colors = [Blend(0xFF675A, 0xEA352F), Blend(0xFFDB4A, 0xFFAA14), Blend(0x5ED77B, 0x18A258)];
        for (int i = 0; i < colors.Length; i++)
        {
            dc.PushTransform(new RotateTransform(i * 120, 16, 16));
            dc.DrawGeometry(colors[i], null, blade);
            dc.Pop();
        }
        dc.DrawEllipse(Blend(0x5EB9FF, 0x347BFF), null, new Point(16, 16), 6.45, 6.45);
    }

    private static void Wave(DrawingContext dc)
    {
        Fill(dc, Blend(0x176CC4, 0x063D86, 95),
            "M19.9,15.7 C16.8,10.4 10,13.6 9.1,19.1 C7.6,27 14,31.6 18.5,31.4 C24,30.5 27.8,27.8 29.8,23.85 C21.1,27.3 11.6,22.8 12.45,16.3 C13,12.45 17.65,11.1 19.9,15.7 Z");
        Fill(dc, Blend(0x11ABF5, 0x026FD6, 87),
            "M.45,15.55 C.45,25.6 8.76,32.7 19.13,31.3 C10.9,31.7 5.51,23.7 9.93,16.68 C12.67,12.31 17.7,10.46 19.9,15.7 C18.7,5.35 2.55,4.6 .45,15.55 Z");
        Fill(dc, Blend(0x34BCFF, 0x43E18A, 18),
            "M.45,15.55 C.9,7.1 7.58,.4 16,.4 C24.96,.4 31.6,6.42 31.6,13.15 C31.6,19.6 24.05,23.44 18.52,20.12 Q17.78,19.68 18.48,19.04 C20.19,17.3 20.24,14.12 18.15,11.35 C13.68,5.32 2.67,5.93 .45,15.55 Z");
    }

    private static void Download(DrawingContext dc)
    {
        // Shared Chromium directories do not reliably identify an individual app.
        var pen = Stroke(Blend(0x92D7FF, 0x519EFF, 90), 2.5);
        dc.DrawEllipse(null, pen, new Point(16, 16), 14, 14);
        dc.DrawGeometry(null, pen, Geometry.Parse("M16,8 V22.7 M9.5,16.5 L16,23 22.5,16.5"));
    }

    private static void Folder(DrawingContext dc)
    {
        Fill(dc, Blend(0xFFE180, 0xE88A13, 90),
            "M1,8 Q1,4 5,4 H11 Q12,4 13.5,5.6 L15.3,7 H27 Q31,7 31,11 V23 H1 Z");
        dc.DrawRoundedRectangle(Blend(0xFBFDFF, 0xDAEEFF, 90), null, new Rect(3, 9, 26, 10), 2, 2);
        Fill(dc, Blend(0xFFD854, 0xFFA514, 85),
            "M1,12 H31 V24 Q31,28 27,28 H5 Q1,28 1,24 Z");
        dc.DrawGeometry(null, Stroke(Blend(0x2755A3, 0x113365), 2),
            Geometry.Parse("M9.5,19.75 H22.5 M18.7,16 L22.5,19.75 18.7,23.5"));
    }

    private static void Disk(DrawingContext dc)
    {
        Fill(dc, Blend(0xC9D3E3, 0x667182, 85),
            "M1,20 L4,7 Q4.8,4 8,4 H24 Q27.2,4 28,7 L31,20 V24 H1 Z");
        dc.DrawRoundedRectangle(Blend(0xEFF3FA, 0xA9B4C1, 90), null, new Rect(1, 17, 30, 11), 4, 4);
        dc.DrawRoundedRectangle(ActivityMark.Paint(0x26303C), null, new Rect(5, 21, 15, 2.5), 1.25, 1.25);
        dc.DrawEllipse(ActivityMark.Paint(0x50DDFD), Stroke(ActivityMark.Paint(0x335970), 1), new Point(25, 22.4), 1.8, 1.8);
    }

    private static void Layers(DrawingContext dc)
    {
        Fill(dc, Blend(0x9B87FF, 0x6050DF), "M1,21 L16,28 L31,21 V24 L16,31 L1,24 Z");
        Fill(dc, Blend(0x75C8FF, 0x7E66F6), "M1,14.7 L16,21.7 L31,14.7 V18 L16,25 L1,18 Z");
        Fill(dc, Blend(0x69F3E0, 0x749AFF), "M1,10 L16,2 L31,10 L16,18 Z");
        Fill(dc, Brushes.White, "M11,10 L16,7.4 L21,10 L16,12.6 Z");
    }

    private static void Headset(DrawingContext dc)
    {
        dc.DrawGeometry(null, Stroke(Blend(0xFFFFFF, 0xA0AAB4, 90), 3.2),
            Geometry.Parse("M3.3,20 V15 C3.3,-1 28.7,-1 28.7,15 V20"));
        for (int side = 0; side < 2; ++side)
        {
            if (side == 1) dc.PushTransform(new ScaleTransform(-1, 1, 16, 16));
            dc.PushTransform(new RotateTransform(-11, 6, 22));
            dc.DrawRoundedRectangle(Blend(0xEAF2F9, 0x8792A4), null, new Rect(1.1, 15, 8, 14), 3.7, 3.7);
            dc.DrawRoundedRectangle(Blend(0xF1F3FA, 0xB8C0CE), Stroke(ActivityMark.Paint(0x404856), .9),
                new Rect(6.2, 13.4, 5.9, 16.8), 2.9, 2.9);
            dc.Pop();
            if (side == 1) dc.Pop();
        }
    }

    private static void Controller(DrawingContext dc, bool xbox)
    {
        var light = ActivityMark.Paint(0xECF2FF);
        var dark = ActivityMark.Paint(0x172032);
        var skin = xbox ? Blend(0x52616D, 0x19212D) : Blend(0xFFFFFF, 0xA8BBD4, 90);
        dc.DrawGeometry(skin, Stroke(xbox ? ActivityMark.Paint(0x9AAFB8) : light, 1.1), Geometry.Parse(
            "M1,24 C.3,20 3,8 6.8,6.2 Q9,5.1 13,6.1 H19 Q23,5.1 25.2,6.2 C29,8 31.7,20 31,24 " +
            "Q29.7,30 25.4,25 L22,20.7 H10 L6.6,25 Q2.3,30 1,24 Z"));
        if (!xbox)
        {
            Fill(dc, dark, "M6,21 L11,12 H21 L26,21 L20.5,22 H11.5 Z");
            Fill(dc, Blend(0x4EB5FF, 0x325FFA), "M10.6,7.1 H21.4 L20,13 H12 Z");
            Fill(dc, light, "M11.9,7 H20.1 L19,11.5 H13 Z");
        }
        var cross = Stroke(xbox ? light : dark, 1.85);
        double x = xbox ? 12.1 : 7.7, y = xbox ? 17.6 : 12.3;
        dc.DrawLine(cross, new Point(x - 2, y), new Point(x + 2, y));
        dc.DrawLine(cross, new Point(x, y - 2), new Point(x, y + 2));
        foreach (var pos in new[] { xbox ? new Point(7.7, 11.8) : new Point(11.4, 17.3), new Point(20.6, 17.3) })
            dc.DrawEllipse(dark, Stroke(ActivityMark.Paint(0x93A5BF), .8), pos, 2.3, 2.3);
        var inks = new uint[] { 0xFFD052, 0xF16865, 0x67E683, 0x62B9FF };
        for (int i = 0; i < inks.Length; ++i)
        {
            double a = i * Math.PI / 2;
            dc.DrawEllipse(xbox ? ActivityMark.Paint(inks[i]) : dark, null,
                new Point(24.2 + 2.4 * Math.Sin(a), 12 - 2.4 * Math.Cos(a)), 1.04, 1.04);
        }
        if (xbox) dc.DrawEllipse(ActivityMark.Paint(0x80EE81), null, new Point(16, 9.4), 2.1, 2.1);
    }

    private static void Battery(DrawingContext dc, bool powered)
    {
        var ink = powered ? Blend(0x84F5A0, 0x1BCB6A, 85) : Blend(0xE9F2FF, 0x8EA0B4, 85);
        dc.DrawRoundedRectangle(ink, null, new Rect(0, 7.5, 28.5, 17), 4.5, 4.5);
        dc.DrawRoundedRectangle(ink, null, new Rect(29.7, 12.6, 2.3, 6.8), 1.1, 1.1);
        if (powered) Fill(dc, Brushes.Black, "M17.2,8.5 L8.9,17.2 H13.2 L11.7,23.5 L20.2,14.1 H15.6 Z");
        else dc.DrawRoundedRectangle(Brushes.Black, null, new Rect(2.4, 9.9, 23.7, 12.2), 2.2, 2.2);
    }
}

internal sealed class ActivityIcon : Image
{
    internal ActivityIcon(double size)
    {
        Width = Height = size;
        Stretch = Stretch.Uniform;
        VerticalAlignment = VerticalAlignment.Center;
        IsHitTestVisible = false;
    }

    internal void Set(LiveActivity item)
    {
        var icon = item switch
        {
            { Source: LiveSource.Power, Phase: LivePhase.Disconnected } => ActivityIcons.Unplugged,
            { Source: LiveSource.Power, BatteryCharging: false } => ActivityIcons.Adapter,
            _ => ActivityIcons.Get(item.Source)
        };
        if (Source != icon) Source = icon;
    }
}

internal static class ActivityTarget
{
    // Never feed a title, message, path or arbitrary string from a session log
    // to a protocol handler. Only a canonical UUID may identify a conversation.
    internal static string? Conversation(LiveActivity item) =>
        item.Source == LiveSource.Codex && Guid.TryParseExact(item.ThreadId, "D", out var id) && id != Guid.Empty
            ? $"codex://threads/{id:D}" : null;

    private static readonly Lazy<bool> HasProtocol = new(() =>
    {
        try
        {
            using var key = Registry.ClassesRoot.OpenSubKey("codex");
            return key?.GetValue("URL Protocol") is string;
        }
        catch (Exception) { return false; }
    });

    internal static string? DrivePath(LiveActivity item) =>
        item is { Source: LiveSource.Drive, Phase: LivePhase.Connected, DriveLetter: >= 'A' and <= 'Z' }
            ? $@"{item.DriveLetter}:\" : null;

    internal static bool CanOpen(LiveActivity item) => item.Source switch
    {
        LiveSource.Drive => DrivePath(item) != null,
        LiveSource.Training => item.Location != null,
        LiveSource.Headphones or LiveSource.DualSense or LiveSource.Xbox or LiveSource.Power => false,
        _ => Conversation(item) != null && HasProtocol.Value || SideBar.Instance?.CanSwitchTo(item.Source) == true
    };

    internal static bool OpenDrive(LiveActivity item, Func<string, bool>? launch = null)
    {
        if (App.Config.PresentationPrivacy || TodoReminder.Locked || App.Exiting || DrivePath(item) is not { } root)
            return false;
        try
        {
            var disk = new DriveInfo(root);
            if (disk.DriveType is not (DriveType.Fixed or DriveType.Removable) || !disk.IsReady) return false;
            return (launch ?? Launchpad.OpenInFileManager)(root);
        }
        catch (Exception e) { Config.Log("Open drive: " + e.GetType().Name); return false; }
    }

    internal static void Open(LiveActivity item)
    {
        if (App.Config.PresentationPrivacy || TodoReminder.Locked || App.Exiting) return;
        if (item.Source == LiveSource.Training) { item.Location?.Open(); return; }
        if (item.Source == LiveSource.Drive) { OpenDrive(item); return; }
        if (Conversation(item) is { } target && HasProtocol.Value)
        {
            try { Process.Start(new ProcessStartInfo(target) { UseShellExecute = true }); return; }
            catch (Exception e) { Config.Log("Open conversation: " + e.GetType().Name); }
        }
        SideBar.Instance?.SwitchToActivity(item.Source);
    }
}
