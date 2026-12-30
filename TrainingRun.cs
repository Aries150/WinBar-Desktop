using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace WinBar;

// All visible text is assembled here. A log line, path, exception message or
// command line must never be used as the title or passed to a shell handler.
internal sealed class TrainingRun(string id)
{
    private static Regex Pattern(string pattern) => new(pattern,
        RegexOptions.NonBacktracking | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase,
        TimeSpan.FromMilliseconds(60));
    private static readonly Regex Update = Pattern(@"(?:轮\s+(\d+)\s+)?更新\s+(\d+)\s+(?:秒\s+[\d.]+\s+)?损失\s+([-+.\de]+)(?:\s+MiB\s+([\d.]+))?");
    private static readonly Regex Validation = Pattern(@"\bval_ap\s*[:=]\s*([-+.\de]+)");
    private static readonly Regex Epoch = Pattern(@"\bepoch\s*[:=]?\s*\[?(\d+)\s*/\s*(\d+)\b");
    private static readonly Regex Step = Pattern(@"\bstep\s*[:=]?\s*\[?(\d+)\b(?:\s*/\s*(\d+)\b)?");
    private static readonly Regex GlobalStep = Pattern(@"\b(?:global|total)\s+step\b");
    private static readonly Regex Batch = Pattern(@"(\btrain|\bval)\s+(\d+)\s*/\s*(\d+)\b");
    private static readonly Regex Loss = Pattern(@"\b(?:train_)?loss\s*[:=]\s*([-+.\de]+)");
    private string _stage = "训练";
    private int? _total, _epoch, _step;
    private TrainingProgress? _progress;
    private double? _loss, _mib, _ap;
    private DateTimeOffset _started;
    private string? _result;
    private bool _finalRecord;
    private double? _lastLoss, _lastAp;
    private string? _lossTrend, _apTrend;
    private int _observedEpoch;
    private DateTimeOffset _observedAt;
    private double _seconds;
    private int _intervals;

    private static void Track(string name, double? value, ref double? previous, ref string? trend)
    {
        if (value == null) return;
        if (previous != null && previous != value)
            trend = $"{name} {previous:0.####} → {value:0.####}";
        previous = value;
    }

    private string? Insight(int? total)
    {
        if (Phase != LivePhase.Running) return null;
        string? eta = null;
        if (_intervals >= 2 && total > _observedEpoch && _seconds > 0)
        {
            double minutes = _seconds * (total.Value - _observedEpoch) / 60;
            if (minutes < 10080) eta = $"本阶段约剩 {Math.Max(1, Math.Round(minutes))} 分钟";
        }
        return string.Join(" · ", new[] { _lossTrend, _apTrend, eta }.Where(s => s != null)) is { Length: > 0 } text ? text : null;
    }
    internal DateTimeOffset Updated { get; private set; }
    internal LivePhase Phase { get; private set; } = LivePhase.Running;

    private static int? Number(string text) => int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture,
        out int i) && i > 0 ? i : null;
    private static double? Value(string text) => double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture,
        out double x) && double.IsFinite(x) ? x : null;

    private static JsonElement Field(JsonElement json, string key) =>
        json.ValueKind == JsonValueKind.Object && json.TryGetProperty(key, out var value) ? value : default;
    private static int? Positive(JsonElement json, string key) =>
        Field(json, key) is { ValueKind: JsonValueKind.Number } n && n.TryGetInt32(out int i) && i > 0 ? i : null;
    private static DateTimeOffset Time(JsonElement json, string key, DateTimeOffset fallback) =>
        Field(json, key) is { ValueKind: JsonValueKind.String } t && t.TryGetDateTimeOffset(out var time) && time <= fallback
            ? time : fallback;

    internal bool Record(JsonElement record, DateTimeOffset now, bool trainingFolder = false)
    {
        var config = Field(record, "config");
        if (Positive(record, "schema") != 1 || Field(record, "id") is not { ValueKind: JsonValueKind.String } key ||
            !key.ValueEquals(id) || Field(config, "test").ValueKind == JsonValueKind.True ||
            Field(record, "state") is not { ValueKind: JsonValueKind.String } state ||
            state.GetString() is not ("running" or "finished" or "failed")) return false;
        int? total = Positive(config, "epochs");
        bool train = Field(config, "training").ValueKind == JsonValueKind.True;
        if (Field(config, "training").ValueKind == JsonValueKind.False ||
            total == null && !train && !trainingFolder) return false;
        _total = total;
        _started = Time(record, "started", _started == default ? now : _started);
        if (state.ValueEquals("running"))
        {
            if (Phase == LivePhase.Running) Updated = now;
            return true;
        }
        if (_finalRecord) return true;
        _finalRecord = true;
        var previous = Phase;
        if (state.ValueEquals("finished"))
        {
            Phase = LivePhase.Complete;
            _result = "训练完成";
            if (Field(record, "peak_mib") is { ValueKind: JsonValueKind.Number } mem &&
                mem.TryGetDouble(out double peak) && double.IsFinite(peak) && peak is > 0 and < 10000000)
                _result += $" · 峰值 {peak:0} MiB";
        }
        else
        {
            var error = Field(record, "error");
            bool stopped = error.ValueKind == JsonValueKind.String && error.GetString() is "SystemExit" or "KeyboardInterrupt";
            Phase = stopped ? LivePhase.Stopped : LivePhase.Error;
            _result = stopped ? "训练已中止" : error.ValueKind == JsonValueKind.String && error.ValueEquals("OutOfMemoryError")
                ? "训练内存不足" : "训练失败，请查看实验日志";
        }
        // The last log line and the atomic manifest replacement may arrive on
        // different ticks. Refresh the details without queuing a second alert.
        if (Phase != previous) Updated = Time(record, "ended", now);
        return true;
    }

    private void Stage(string stage)
    {
        if (_stage == stage) return;
        _lastLoss = _lastAp = null;
        _lossTrend = _apTrend = null;
        _observedEpoch = _intervals = 0;
        _seconds = 0;
        _stage = stage;
        _epoch = _step = null;
        _progress = null;
        _loss = _ap = _mib = null;
    }

    internal void Line(string line, DateTimeOffset now)
    {
        if (Phase != LivePhase.Running || line.Length is 0 or > 4096) return;
        if (line.Contains("开始训练")) Stage("训练");
        else if (Batch.Match(line) is { Success: true } part &&
            int.TryParse(part.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int done) &&
            Number(part.Groups[3].Value) is int count && done <= count)
        {
            string kind = part.Groups[1].Value.ToLowerInvariant();
            if (_started == default) return;
            Stage(kind == "train" ? "训练集" : "验证集");
            _progress = TrainingProgress.Create(0, done, count, _stage);
        }
        else if (Update.Match(line) is { Success: true } update && Number(update.Groups[2].Value) is int step)
        {
            _epoch = Number(update.Groups[1].Value) ?? (_ap.HasValue ? _epoch + 1 : _epoch ?? (step == 1 ? 1 : null));
            _step = step;
            _progress = null;
            _ap = null;
            _loss = Value(update.Groups[3].Value);
            _mib = Value(update.Groups[4].Value);
        }
        else if (Validation.Match(line) is { Success: true } valid)
        {
            Stage("验证");
            _step = null;
            _progress = null;
            _ap = Value(valid.Groups[1].Value);
            _loss = _mib = null;
        }
        else if (Epoch.Match(line) is { Success: true } epoch && Number(epoch.Groups[1].Value) is int n &&
            Number(epoch.Groups[2].Value) is int total && n <= total)
        {
            Stage("训练");
            _epoch = n;
            _total = total;
            ReadSteps(GlobalStep.IsMatch(line) ? Match.Empty : Step.Match(line));
            _loss = Value(Loss.Match(line).Groups[1].Value);
        }
        else if (_epoch.HasValue && _stage == "训练" && Step.Match(line) is { Success: true } partStep && !GlobalStep.IsMatch(line))
        {
            ReadSteps(partStep);
            _loss = Value(Loss.Match(line).Groups[1].Value);
        }
        else if (_started != default && line == "KeyboardInterrupt")
        {
            Phase = LivePhase.Stopped;
            _result = "训练已中止";
        }
        else if (_started != default && (line.StartsWith("torch.cuda.OutOfMemoryError:", StringComparison.Ordinal) ||
            line.StartsWith("RuntimeError: CUDA out of memory", StringComparison.OrdinalIgnoreCase)))
        {
            Phase = LivePhase.Error;
            _result = "训练显存不足";
        }
        else if (_started != default && (line is "训练完成" or "Training complete" or "Training finished" or "Training completed"))
        {
            Phase = LivePhase.Complete;
            _result = "训练完成";
        }
        else return;
        Track("Loss", _loss, ref _lastLoss, ref _lossTrend);
        Track("AP", _ap, ref _lastAp, ref _apTrend);
        if (_epoch is int epochNo && _observedEpoch != epochNo)
        {
            var dt = (now - _observedAt).TotalSeconds;
            if (_observedEpoch > 0 && epochNo == _observedEpoch + 1 && dt is >= 1 and < 3600)
            {
                _seconds = _intervals++ == 0 ? dt : (_seconds + dt) / 2;
            }
            else _intervals = 0;
            _observedEpoch = epochNo;
            _observedAt = now;
        }
        if (_started == default) _started = now;
        Updated = now;
    }

    private void ReadSteps(Match match)
    {
        _step = match.Success && int.TryParse(match.Groups[1].Value, out int done) ? done : null;
        _progress = _step is int count && Number(match.Groups[2].Value) is int total
            ? TrainingProgress.Create(_epoch ?? 0, count, total) : null;
    }

    internal LiveActivity? Snapshot()
    {
        if (Updated == default) return null;
        const string title = "模型训练";
        int? total = _total;
        string indicator = _step.HasValue ? $"第 {_step} 步" : _epoch.HasValue ? $"第 {_epoch} 轮" :
            _stage + "中";
        if (_stage == "训练" && _step.HasValue && _epoch.HasValue && total >= _epoch) indicator = $"第 {_epoch}/{total} 轮";
        bool countedStage = _progress?.Stage != null;
        if (_progress is { Stage: not null } stage) indicator = stage.Label;
        string detail = countedStage ? indicator : _stage;
        if (_epoch.HasValue) detail += total >= _epoch ? $" {_epoch}/{total} 轮" : $" 第 {_epoch} 轮";
        if (_progress is { Stage: null } steps) detail += " · " + steps.Label;
        else if (_stage == "训练" && _step.HasValue && _epoch.HasValue && total >= _epoch) detail += $" · 第 {_step} 步";
        if (_ap is >= 0 and <= 1) detail += $" · 验证 AP {_ap * 100:0.0}%";
        if (_loss.HasValue) detail += $" · 损失 {_loss.Value.ToString("G4", CultureInfo.InvariantCulture)}";
        if (_mib is > 0 and < 10000000) detail += $" · {_mib:0} MiB";
        return new(LiveSource.Training, Phase, Updated, _started, Detail: _result ?? detail, Title: title,
            InstanceId: id, Indicator: Phase == LivePhase.Running ? indicator : null) { CompactTitle = title, Insight = Insight(total),
                Progress = Phase == LivePhase.Running ? _progress : null };
    }
}
