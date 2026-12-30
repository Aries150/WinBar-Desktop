using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace WinBar;

// External jobs can register once or publish numeric progress via atomic replace.
// Never read process arguments, open a supplied path, start or terminate a process.
internal sealed class TrainingInbox : IDisposable
{
    [DllImport("kernel32.dll")]
    private static extern SafeProcessHandle OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32.dll")]
    private static extern bool GetProcessTimes(SafeProcessHandle handle, out long creation, out long exit, out long kernel, out long user);
    [DllImport("kernel32.dll")]
    private static extern bool GetExitCodeProcess(SafeProcessHandle handle, out uint result);
    [DllImport("kernel32.dll")]
    private static extern uint WaitForSingleObject(SafeProcessHandle handle, uint timeout);

    private sealed class Job(long born, SafeProcessHandle? process) : IDisposable
    {
        internal readonly long Born = born;
        internal readonly SafeProcessHandle? Process = process;
        internal LiveActivity? End;
        public void Dispose() => Process?.Dispose();
    }
    private readonly Dictionary<string, Job> _jobs = new();
    private readonly string _folder = Path.Combine(Config.Dir, "training-inbox");
    private DateTimeOffset _next;
    private bool _disposed;
    internal bool NeedsRead(DateTimeOffset now) => !_disposed && now >= _next;
    internal readonly record struct Signal(LiveActivity Row, string? LogKey, long WriteTicks = 0);

    private static LivePhase? Check(SafeProcessHandle? proc)
    {
        if (proc == null) return LivePhase.Stopped;
        uint wait = WaitForSingleObject(proc, 0);
        if (wait == 258) return null;
        if (wait != 0 || !GetExitCodeProcess(proc, out uint code)) return LivePhase.Stopped;
        return code switch { 0 => LivePhase.Complete, 0xC000013A => LivePhase.Stopped, _ => LivePhase.Error };
    }

    private static SafeProcessHandle? Match(int pid, long born)
    {
        var handle = OpenProcess(0x100000 | 0x1000, false, pid); // SYNCHRONIZE | QUERY_LIMITED_INFORMATION
        if (!handle.IsInvalid && GetProcessTimes(handle, out var created, out _, out _, out _) && created == born) return handle;
        handle.Dispose();
        return null;
    }

    private static bool Expected(Exception e) => e is IOException or UnauthorizedAccessException or JsonException
        or ArgumentException or System.Security.SecurityException;

    private Signal? Parse(FileInfo file, string id, DateTimeOffset now)
    {
        if ((file.Attributes & FileAttributes.ReparsePoint) != 0 || file.Length is <= 0 or > 4096) return null;
        using var input = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (input.Length is <= 0 or > 4096) return null;
        using var doc = JsonDocument.Parse(input, new JsonDocumentOptions { MaxDepth = 4 });
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object) return null;
        JsonElement Get(string field) => root.TryGetProperty(field, out var value) ? value : default;
        string? Text(string field) => Get(field) is { ValueKind: JsonValueKind.String } s ? s.GetString() : null;
        long Number(string field) => Get(field) is { ValueKind: JsonValueKind.Number } n &&
            n.TryGetInt64(out long i) && i > 0 ? i : 0;
        double? Metric(string field) => Get(field) is { ValueKind: JsonValueKind.Number } n &&
            n.TryGetDouble(out double d) && double.IsFinite(d) ? d : null;
        long pid = Number("pid"), born = Number("born");
        string? state = Text("state");
        if (Number("v") != 1 || Text("id") != id || pid is <= 0 or > int.MaxValue || born <= 0 ||
            state is not ("running" or "failed" or "stopped" or "finished")) return null;
        var start = DateTimeOffset.FromUnixTimeSeconds(Number("started"));
        var at = DateTimeOffset.FromUnixTimeSeconds(Number("at"));
        if (at < start || at > now.AddSeconds(5) || start.Year < 2020) return null;
        string name = Text("name") ?? "";
        if (name.Length is 0 or > 32 || !name.All(c => char.IsLetterOrDigit(c) || " ._()+-".Contains(c))) name = "模型训练";
        string model = name;
        if (!_jobs.TryGetValue(id, out var job) || job.Born != born)
        {
            job?.Dispose();
            _jobs[id] = job = new Job(born, state == "running" ? Match((int)pid, born) : null);
        }
        var phase = state switch
        {
            "failed" => LivePhase.Error, "finished" => LivePhase.Complete, "stopped" => LivePhase.Stopped,
            _ => Check(job.Process) ?? LivePhase.Running
        };
        bool unknown = state == "running" && job.Process == null;
        if (phase != LivePhase.Running)
        {
            if (unknown || job.End != null && now - job.End.Updated >= TimeSpan.FromSeconds(10) ||
                state != "running" && now - at >= TimeSpan.FromSeconds(10))
            {
                // Only prune a validated, still-identical protocol record.
                file.Refresh();
                if (file.Exists && file.LastWriteTimeUtc < now.UtcDateTime.AddSeconds(-8) &&
                    (file.Attributes & FileAttributes.ReparsePoint) == 0) File.Delete(file.FullName);
                return null;
            }
            if (state == "running") at = job.End?.Updated ?? now;
        }
        string? indicator = null;
        TrainingProgress? steps = null;
        long perEpoch = Number("steps_per_epoch");
        var details = new List<string>();
        if (phase == LivePhase.Running)
        {
            if (Number("epoch") is > 0 and <= int.MaxValue and var epoch)
            {
                var total = Number("epochs");
                indicator = total >= epoch && total <= int.MaxValue ? $"第 {epoch}/{total} 轮" : $"第 {epoch} 轮";
                details.Add(indicator);
            }
            if (Get("step") is { ValueKind: JsonValueKind.Number } count && count.TryGetInt32(out int step) && step >= 0)
            {
                steps = TrainingProgress.Create(Number("epoch"), step, perEpoch);
                indicator ??= steps.HasValue ? "本轮" : $"第 {step} 步";
                details.Add(steps?.Label ?? $"第 {step} 步");
            }
            if (Metric("loss") is { } loss) details.Add($"损失 {loss:G4}");
            if (Metric("ap") is >= 0 and <= 1 and var ap) details.Add($"AP {ap * 100:0.0}%");
            if (details.Count == 0) details.Add("训练进程运行中");
            else if (now - at > TimeSpan.FromMinutes(15)) details.Add("进程仍在，等待新指标");
        }
        else details.Add(phase switch { LivePhase.Complete => "训练完成", LivePhase.Error => "训练失败", _ => "训练已中止" });
        var row = new LiveActivity(LiveSource.Training, phase, at, start, Title: name,
            InstanceId: id, Indicator: indicator, Detail: string.Join(" · ", details))
            { Progress = steps, ReportId = id, CompactTitle = steps.HasValue ? model : null,
              ExpectsSteps = phase == LivePhase.Running && perEpoch is > 0 and <= int.MaxValue,
              TrainingProbe = Get("probe").ValueKind == JsonValueKind.True && name == "CPU MLP" };
        if (phase != LivePhase.Running) job.End = row;
        return new(row, Text("logKey"), file.LastWriteTimeUtc.Ticks);
    }

    internal Signal[] Read(DateTimeOffset now)
    {
        _next = now.AddSeconds(2);
        if (_disposed) return [];
        var seen = new HashSet<string>();
        var result = new List<Signal>();
        try
        {
            var dir = new DirectoryInfo(_folder);
            if (!dir.Exists || (dir.Attributes & FileAttributes.ReparsePoint) != 0) return [];
            foreach (var file in dir.EnumerateFiles("*.json").Where(f => Guid.TryParseExact(Path.GetFileNameWithoutExtension(f.Name), "N", out _))
                .OrderByDescending(f => f.LastWriteTimeUtc).Take(64))
            {
                string id = Path.GetFileNameWithoutExtension(file.Name);
                try
                {
                    if (Parse(file, id, now) is not { } signal) continue;
                    result.Add(signal);
                    seen.Add(id);
                }
                catch (Exception ex) when (Expected(ex)) { }
            }
        }
        catch (Exception e) when (Expected(e)) { }
        finally
        {
            foreach (string id in _jobs.Keys.Where(k => !seen.Contains(k)).ToArray())
            { _jobs[id].Dispose(); _jobs.Remove(id); }
        }
        if (result.Count > 0) _next = now.AddMilliseconds(500);
        return result.ToArray();
    }

    // Between full polls only stat recent, already validated reports. No
    // directory enumeration, PID discovery, alert changes or log tail reads.
    internal Signal[] ReadSteps(Signal[] current, DateTimeOffset now)
    {
        Signal[]? changed = null;
        try
        {
            if (_disposed || (File.GetAttributes(_folder) & FileAttributes.ReparsePoint) != 0) return current;
        }
        catch (Exception ex) when (Expected(ex)) { return current; }
        for (int i = 0; i < current.Length; ++i)
        {
            var previous = current[i];
            if (previous.Row is not { ExpectsSteps: true, ReportId: { } id } || now - previous.Row.Updated > TimeSpan.FromSeconds(4) ||
                !Guid.TryParseExact(id, "N", out _)) continue;
            try
            {
                var file = new FileInfo(Path.Combine(_folder, id + ".json"));
                if (!file.Exists || file.LastWriteTimeUtc.Ticks == previous.WriteTicks ||
                    Parse(file, id, now) is not { Row.Progress: not null } next) continue;
                changed ??= (Signal[])current.Clone();
                changed[i] = next;
            }
            catch (Exception ex) when (Expected(ex)) { }
        }
        return changed ?? current;
    }

    internal static bool ApplySteps(LiveActivity[] live, Signal[] incoming)
    {
        bool changed = false;
        for (int i = 0; i < live.Length; ++i)
        {
            var item = live[i];
            if (item is not { ExpectsSteps: true, ReportId: { } id }) continue;
            foreach (var signal in incoming)
            {
                var row = signal.Row;
                if (row.ReportId != id || row.Progress == null || row.Progress == item.Progress || row.Started != item.Started) continue;
                live[i] = row with { Location = item.Location, InstanceId = item.InstanceId, Insight = item.Insight };
                changed = true;
                break;
            }
        }
        return changed;
    }

    internal static void Merge(List<LiveActivity> live, Signal[] incoming)
    {
        foreach (var signal in incoming)
        {
            var row = signal.Row;
            int i = live.FindIndex(x => x.Source == LiveSource.Training && (x.Key == row.Key ||
                signal.LogKey is { Length: 64 } hash && x.Location?.Log is { } path &&
                string.Equals(hash, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path.ToUpperInvariant()))),
                    StringComparison.OrdinalIgnoreCase)));
            if (i < 0) { live.Add(row); continue; }
            var observed = live[i];
            if (observed.Ended || observed.Phase == LivePhase.Error) continue;
            if (row.Phase == LivePhase.Running && observed.Phase == LivePhase.Running &&
                (row.Indicator == null && observed.Indicator != null ||
                 row.Progress == null && observed.Progress != null && row.Updated <= observed.Updated)) continue;
            live[i] = row with { Location = observed.Location, InstanceId = observed.InstanceId, Insight = observed.Insight };
        }
    }

    public void Dispose()
    {
        _disposed = true;
        foreach (var job in _jobs.Values) job.Dispose();
        _jobs.Clear();
    }
}
