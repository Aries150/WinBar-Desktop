using System;
using System.IO;
using System.Reflection;

namespace WinBar.Tests;

internal static class Program
{
    [STAThread]
    private static int Main()
    {
        var folder = Directory.CreateTempSubdirectory("WinBar.Tests-");
        AppContext.SetData("WinBar.DataDirectory", folder.FullName);
        try
        {
            if (Config.Dir != folder.FullName) throw new InvalidOperationException("Test data redirection failed.");
            // Load resources without App.Run, shell hooks, desktop takeover or account startup.
            var app = new App(resourcesOnly: true);
            app.InitializeComponent();
            Theme.Load(app, "dark");
            typeof(App).GetProperty("Config", BindingFlags.NonPublic | BindingFlags.Static)!
                .SetValue(null, new Config { LaunchGroups = new() });
            if (Environment.GetEnvironmentVariable("WINBAR_TEST_VOLUME_POPUP") is { Length: > 0 } popup)
            {
                if (popup == "pointer")
                {
                    VolumePointerCheck.Run();
                    return 0;
                }
                VolumePopupChecks.Run();
                if (popup == "clicks") VolumePopupChecks.Interaction();
                Console.WriteLine("PASS  volume slider and compact views");
                return 0;
            }
            if (Environment.GetEnvironmentVariable("WINBAR_TEST_HUD") is { Length: > 0 } hud)
            {
                HudChecks.Run();
                if (hud == "devices") HudChecks.Devices();
                Console.WriteLine("PASS  volume and brightness HUD");
                return 0;
            }
            if (Environment.GetEnvironmentVariable("WINBAR_TEST_GAME_MENU") == "1")
            {
                GameMenuChecks.Run();
                return 0;
            }
            if (Environment.GetEnvironmentVariable("WINBAR_TEST_HARDWARE") == "1")
            {
                IslandComponentChecks.HardwareProbe();
                return 0;
            }
            if (Environment.GetEnvironmentVariable("WINBAR_TEST_POWER_PREVIEW") is { Length: > 0 } preview)
            {
                IslandComponentChecks.PowerFrames(preview);
                return 0;
            }
            if (Environment.GetEnvironmentVariable("WINBAR_TEST_ISLAND_PREVIEW") is { Length: > 0 } island)
            {
                BarViewChecks.IslandFrames(island);
                return 0;
            }
            if (Environment.GetEnvironmentVariable("WINBAR_TEST_LOG") is { Length: > 0 } log &&
                Environment.GetEnvironmentVariable("WINBAR_TEST_RECORD") is { Length: > 0 } record)
            {
                TrainingChecks.Replay(log, record);
                return 0;
            }
            if (Environment.GetEnvironmentVariable("WINBAR_TEST_CYCLE") is { Length: > 0 } clip)
            {
                UpgradeChecks.Cycle(clip);
                return 0;
            }
            if (Environment.GetEnvironmentVariable("WINBAR_TEST_FRAME") is { Length: > 0 } video)
            {
                UpgradeChecks.Frame(video);
                return 0;
            }
            if (Environment.GetEnvironmentVariable("WINBAR_TEST_TOKENS") == "1")
            {
                QuotaChecks.LocalTokenProbe();
                return 0;
            }
            if (Environment.GetEnvironmentVariable("WINBAR_TEST_QUOTA_VIEWS") == "1")
            {
                QuotaChartChecks.Run();
                Console.WriteLine("PASS  quota chart views");
                return 0;
            }
            if (Environment.GetEnvironmentVariable("WINBAR_TEST_ACTIVITY") == "1")
            {
                ActivityChecks.LocalProbe();
                return 0;
            }
            if (int.TryParse(Environment.GetEnvironmentVariable("WINBAR_TEST_TRANSFERS"), out int seconds))
            {
                TransferChecks.Observe(seconds);
                return 0;
            }
            if (Environment.GetEnvironmentVariable("WINBAR_TEST_IPC") == "1")
            {
                UpgradeChecks.LiveSearch();
                return 0;
            }
            if (Environment.GetEnvironmentVariable("WINBAR_TEST_REVIEW") == "1")
            {
                TrainingChecks.Run();
                QuotaChecks.Run();
                Console.WriteLine("PASS  training + quota");
                return 0;
            }
            ShellChecks.Run();
            Console.WriteLine("PASS  shell");
            AgendaChecks.Run();
            Console.WriteLine("PASS  agenda");
            DesktopChecks.Run();
            Console.WriteLine("PASS  desktop");
            ControlChecks.Run();
            HudChecks.Run();
            VolumePopupChecks.Run();
            Console.WriteLine("PASS  controls");
            QuotaChecks.Run();
            Console.WriteLine("PASS  quota");
            UpgradeChecks.Run();
            Console.WriteLine("PASS  upgrades");
            ActivityChecks.Run();
            Console.WriteLine("PASS  activities");
            IslandComponentChecks.Run();
            TrainingChecks.Run();
            Console.WriteLine("PASS  accessories, power, training");
            NetworkChecks.Run();
            Console.WriteLine("PASS  network");
            BarViewChecks.Run();
            Console.WriteLine("PASS  bar views");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            return 1;
        }
        finally
        {
            try { folder.Delete(recursive: true); }
            catch (IOException ex) { Console.Error.WriteLine(ex.Message); }
        }
    }
}
