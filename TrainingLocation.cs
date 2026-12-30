using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;

namespace WinBar;

// Paths are supplied by the local watcher, never by a line of log text.
internal sealed record TrainingLocation(string Root, string File, string? Log)
{
    public override string ToString() => "训练目录";
    internal bool Allowed(string path) => DownloadActivity.LocalFolder(Root) && TrainingActivity.InFolder(Root, path)
        && System.IO.File.Exists(path) && (Path.GetFileName(path).Equals("run.json", StringComparison.OrdinalIgnoreCase)
            || Path.GetExtension(path).ToLowerInvariant() is ".log" or ".out");

    internal async void Open(bool selectLog = false)
    {
        bool Enabled() => !App.Exiting && !TodoReminder.Locked && !App.Config.PresentationPrivacy &&
            App.Config.LiveIsland && App.Config.IslandTraining && App.Config.TrainingRoots().Contains(Root, StringComparer.OrdinalIgnoreCase);
        if (!Enabled()) return;
        string path = selectLog ? Log ?? File : File;
        try
        {
            bool ok = await Task.Run(() => Allowed(path));
            if (!Enabled()) return;
            if (ok)
            {
                if (selectLog || !Launchpad.OpenInFileManager(Path.GetDirectoryName(path)!)) Launchpad.RevealInFileManager(path);
                return;
            }
        }
        catch (Exception ex) { Config.Log("Training location: " + ex.GetType().Name); }
        if (Enabled()) MessageBox.Show("训练记录已移动或暂时无法访问。", "WinBar");
    }
}

internal sealed partial class TrainingActivity
{
    private sealed record RecentFile(string Relative, long Length, DateTime Created, DateTimeOffset At);
    private readonly Dictionary<string, DateTimeOffset> _restoreTimes = new(StringComparer.OrdinalIgnoreCase);
    private bool _restored;
    private DateTimeOffset _saveAt;
    private string _lastPaths = "";
    private static readonly object ResumeGate = new();
    internal static string RecentPath(string folder) => Path.Combine(Config.Dir, "training-" +
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(folder.ToUpperInvariant())))[..24] + ".json");
    internal static void Forget(string folder)
    {
        try { lock (ResumeGate) File.Delete(RecentPath(folder)); }
        catch (Exception e) when (Expected(e)) { Config.Log("Training cleanup: " + e.GetType().Name); }
    }

    private void Restore(DateTimeOffset now)
    {
        if (_restored || !_resume) return;
        _restored = true;
        try
        {
            var file = new FileInfo(RecentPath(root));
            if (!file.Exists || file.Length > 131072 || (file.Attributes & FileAttributes.ReparsePoint) != 0) return;
            if (!DownloadActivity.LocalFolder(root)) { _restored = false; return; }
            if (now - file.LastWriteTimeUtc > TimeSpan.FromHours(6)) { Forget(root); return; }
            var saved = JsonSerializer.Deserialize<RecentFile[]>(File.ReadAllBytes(file.FullName)) ?? [];
            foreach (var item in saved.Take(96))
            {
                if (item == null || string.IsNullOrEmpty(item.Relative) || Path.IsPathRooted(item.Relative) ||
                    item.At > now || now - item.At >= TimeSpan.FromHours(6)) continue;
                try
                {
                    var path = Path.GetFullPath(item.Relative, root);
                    if (!InFolder(path) || Path.GetExtension(path).ToLowerInvariant() is not (".log" or ".out") &&
                        !Path.GetFileName(path).Equals("run.json", StringComparison.OrdinalIgnoreCase)) continue;
                    var info = new FileInfo(path);
                    if (info.CreationTimeUtc != item.Created || info.Length < item.Length) continue;
                    _restoreTimes[path] = info.Length == item.Length ? item.At : now;
                    Notice(path);
                }
                catch (Exception e) when (Expected(e)) { }
            }
        }
        catch (Exception e) when (Expected(e)) { Config.Log("Training resume: " + e.GetType().Name); }
    }

    private void Remember(List<LiveActivity> rows, DateTimeOffset now)
    {
        if (!_resume || !_restored || _restoreTimes.Count > 0) return;
        var active = rows.Where(x => x.Location != null && x.Phase == LivePhase.Running &&
            now - x.Updated < TimeSpan.FromHours(6)).ToArray();
        string keys = string.Join('\n', active.Select(x => x.Location!.File + "|" + x.Location.Log));
        if (keys == _lastPaths && now < _saveAt) return;
        string path = RecentPath(root), temp = path + "." + Guid.NewGuid().ToString("N");
        try
        {
            _saveAt = now.AddMinutes(2);
            var files = new List<RecentFile>();
            foreach (var row in active)
            {
                foreach (var name in new[] { row.Location!.File, row.Location.Log }.OfType<string>().Distinct())
                {
                    var info = new FileInfo(name);
                    if (info.Exists && InFolder(name))
                        files.Add(new(Path.GetRelativePath(root, name), info.Length, info.CreationTimeUtc, row.Updated));
                }
            }
            lock (ResumeGate)
            {
                if (!App.Config.ResumeTraining || !App.Config.TrainingRoots().Contains(root, StringComparer.OrdinalIgnoreCase)) return;
                if (files.Count == 0) File.Delete(path);
                else
                {
                    Directory.CreateDirectory(Config.Dir);
                    using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write))
                        JsonSerializer.Serialize(output, files);
                    File.Move(temp, path, true);
                }
                _lastPaths = keys;
            }
        }
        catch (Exception e) when (Expected(e)) { Config.Log("Training state: " + e.GetType().Name); }
        finally { try { File.Delete(temp); } catch (Exception e) when (Expected(e)) { } }
    }
}
