using System;
using System.Diagnostics;
using System.IO;

namespace WinBar
{
    internal static class AppLauncher
    {
        // ShellExecute can load third-party COM extensions, including a second CLR.
        // A native fail-fast in one of them cannot be handled by a C# catch block.
        public static void Open(string target, string directory = "", bool elevate = false)
        {
            if (!elevate && (target.StartsWith(Launchpad.AppsFolder, StringComparison.OrdinalIgnoreCase)
                             || target.StartsWith("::", StringComparison.Ordinal)))
            {
                var explorer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
                using var process = Process.Start(new ProcessStartInfo(explorer)
                {
                    UseShellExecute = false,
                    ArgumentList = { target.StartsWith("::", StringComparison.Ordinal) ? "shell:" + target : target }
                });
                return;
            }

            if (!elevate && Path.IsPathFullyQualified(target) &&
                Path.GetFileName(target).ToLowerInvariant() is "pwsh.exe" or "powershell.exe" or "wt.exe" or "windowsterminal.exe")
            {
                using var terminal = Process.Start(new ProcessStartInfo(target)
                    { UseShellExecute = false, WorkingDirectory = directory });
                return;
            }

            var helper = new ProcessStartInfo(Environment.ProcessPath ?? throw new InvalidOperationException())
            {
                UseShellExecute = false,
                ArgumentList = { "--shell-open", target, directory, elevate ? "runas" : "" }
            };
            if (Path.GetFileNameWithoutExtension(helper.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
                helper.ArgumentList.Insert(0, typeof(App).Assembly.Location);
            using var child = Process.Start(helper);
        }

        internal static int ShellOpen(string[] args)
        {
            if (args.Length != 4 || args[3] is not ("" or "runas")) return 2;
            try
            {
                using var child = Process.Start(new ProcessStartInfo(args[1])
                    { UseShellExecute = true, WorkingDirectory = args[2], Verb = args[3] });
                return 0;
            }
            catch (Exception ex)
            {
                Config.Log($"Shell open failed ({ex.GetType().Name}, 0x{ex.HResult:X8})");
                return 1;
            }
        }
    }
}
