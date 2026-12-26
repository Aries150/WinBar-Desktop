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
            if (Environment.GetEnvironmentVariable("WINBAR_TEST_IPC") == "1")
            {
                UpgradeChecks.LiveSearch();
                return 0;
            }
            ShellChecks.Run();
            Console.WriteLine("PASS  shell");
            AgendaChecks.Run();
            Console.WriteLine("PASS  agenda");
            DesktopChecks.Run();
            Console.WriteLine("PASS  desktop");
            ControlChecks.Run();
            Console.WriteLine("PASS  controls");
            UpgradeChecks.Run();
            Console.WriteLine("PASS  upgrades");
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
