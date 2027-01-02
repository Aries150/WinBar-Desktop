using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;

namespace WinBar
{
    internal static class Autostart
    {
        private const string TaskName = "WinBar";
        private const string StartupArgument = "--autostart";
        private static readonly SemaphoreSlim Gate = new(1, 1);
        private static readonly string InstalledExe = Path.Combine(Config.InstallDir, "WinBar.exe");

        public static bool IsInstalled => string.Equals(Environment.ProcessPath, InstalledExe, StringComparison.OrdinalIgnoreCase);

        // Migrate the duplicate shortcut from old installations. The system task is the source of truth.
        public static Task RemoveLegacyShortcutAsync() => RunAsync(() =>
        {
            if (!IsInstalled) return false;
            var startup = Environment.GetFolderPath(Environment.SpecialFolder.Startup);
            if (string.IsNullOrEmpty(startup)) return false;
            string path = Path.Combine(startup, "WinBar.lnk");
            if (!File.Exists(path)) return false;
            dynamic shell = CreateCom("WScript.Shell");
            dynamic shortcut = shell.CreateShortcut(path);
            if (string.Equals((string)shortcut.TargetPath, InstalledExe, StringComparison.OrdinalIgnoreCase)
                && string.Equals((string)shortcut.Arguments, StartupArgument, StringComparison.OrdinalIgnoreCase))
                File.Delete(path);
            return true;
        });

        // Called only by the per-user installer. Never remove another copy's startup task.
        internal static void RemoveInstalledTask()
        {
            if (!IsInstalled) return;
            dynamic folder = Connect().GetFolder(@"\");
            if (GetWinBarTask(folder, ignoreOther: true) != null) folder.DeleteTask(TaskName, 0);
        }

        public static Task<bool> IsEnabledAsync() => RunAsync(() =>
        {
            if (!IsInstalled) return false;
            dynamic service = Connect();
            dynamic folder = service.GetFolder(@"\");
            dynamic? task = GetWinBarTask(folder);
            return task is not null && (bool)task.Enabled;
        });

        public static Task<bool> SetEnabledAsync(bool enabled) => RunAsync(() =>
        {
            if (!IsInstalled) return false;
            dynamic service = Connect();
            dynamic folder = service.GetFolder(@"\");
            dynamic? task = GetWinBarTask(folder);
            if (task is not null)
            {
                task.Enabled = enabled;
                return (bool)task.Enabled;
            }
            if (!enabled) return false;

            dynamic definition = service.NewTask(0);
            using var identity = WindowsIdentity.GetCurrent();
            string sid = identity.User!.Value;
            definition.Principal.UserId = sid;
            definition.Principal.LogonType = 3; // TASK_LOGON_INTERACTIVE_TOKEN
            definition.Principal.RunLevel = 0; // TASK_RUNLEVEL_LUA
            definition.Settings.DisallowStartIfOnBatteries = false;
            definition.Settings.StopIfGoingOnBatteries = false;
            definition.Settings.StartWhenAvailable = true;
            definition.Settings.ExecutionTimeLimit = "PT0S";
            definition.Settings.MultipleInstances = 2; // TASK_INSTANCES_IGNORE_NEW
            definition.Settings.Priority = 4;
            dynamic trigger = definition.Triggers.Create(9); // TASK_TRIGGER_LOGON
            trigger.UserId = sid;
            trigger.Delay = "PT5S";
            dynamic action = definition.Actions.Create(0); // TASK_ACTION_EXEC
            action.Path = InstalledExe;
            action.Arguments = StartupArgument;
            action.WorkingDirectory = Config.InstallDir;
            dynamic registered = folder.RegisterTaskDefinition(TaskName, definition, 2 /* TASK_CREATE */, sid, null, 3 /* TASK_LOGON_INTERACTIVE_TOKEN */, null);
            return (bool)registered.Enabled;
        });

        private static async Task<bool> RunAsync(Func<bool> operation)
        {
            await Gate.WaitAsync().ConfigureAwait(false);
            try { return await Task.Run(operation).ConfigureAwait(false); }
            finally { Gate.Release(); }
        }

        private static dynamic CreateCom(string progId) =>
            Activator.CreateInstance(Type.GetTypeFromProgID(progId, throwOnError: true)!)!;

        private static dynamic Connect()
        {
            dynamic service = CreateCom("Schedule.Service");
            service.Connect();
            return service;
        }

        private static object? GetWinBarTask(dynamic folder, bool ignoreOther = false)
        {
            dynamic task;
            try { task = folder.GetTask(TaskName); }
            catch (FileNotFoundException) { return null; }
            catch (COMException ex) when (ex.HResult == unchecked((int)0x80070002)) { return null; }

            dynamic actions = task.Definition.Actions;
            if ((int)actions.Count != 1 || (int)actions.Item(1).Type != 0 ||
                !string.Equals((string)actions.Item(1).Path, InstalledExe, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals((string)actions.Item(1).Arguments, StartupArgument, StringComparison.OrdinalIgnoreCase))
            {
                if (ignoreOther) return null;
                throw new InvalidOperationException("计划任务 WinBar 已被其他程序占用。");
            }
            return task;
        }
    }
}
