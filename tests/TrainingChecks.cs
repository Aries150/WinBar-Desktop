using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace WinBar.Tests;

internal static class TrainingChecks
{
    private static void Check(bool ok, string reason)
    {
        if (!ok) throw new InvalidOperationException("Training: " + reason);
    }

    private static string Record(string id, string state, bool test = false) => JsonSerializer.Serialize(new
    {
        schema = 1, id, state, config = new { epochs = 4, test },
        error = "private-trace", command = "private-args", peak_mib = 334.2
    });

    internal static void Run()
    {
        var now = DateTimeOffset.UtcNow;
        string id = Guid.NewGuid().ToString("N");
        string root = Directory.CreateDirectory(Path.Combine(Config.Dir, "experiments")).FullName;
        string dir = Directory.CreateDirectory(Path.Combine(root, "nested", id)).FullName;
        string json = Path.Combine(dir, "run.json"), log = Path.Combine(root, "new.log");
        File.WriteAllText(Path.Combine(root, "old.log"), "Epoch 2/12 loss: 2.2\n");
        using var watcher = new TrainingActivity(root);
        Check(watcher.Read(now).Length == 0 && watcher.Watching && !watcher.NeedsRead(now), "startup replay or active polling");
        LiveActivity[] WaitFor(Func<LiveActivity[], bool> done)
        {
            LiveActivity[] rows = [];
            Check(SpinWait.SpinUntil(() =>
            {
                if (!watcher.NeedsRead(now)) return false;
                rows = watcher.Read(now);
                return done(rows);
            }, 3000), "file watcher missed a change");
            return rows;
        }
        void Replace(string contents)
        {
            string temp = Path.Combine(dir, "metadata.tmp");
            File.WriteAllText(temp, contents);
            File.Move(temp, json, overwrite: true);
        }
        Replace(Record(id, "running", true));
        watcher.Notice(json);
        Check(watcher.Read(now).Length == 0, "evaluation mistaken for a training run");
        Replace(Record(id, "running"));
        var run = WaitFor(x => x is [{ Phase: LivePhase.Running }]).Single();
        Check(run.Caption == "模型训练" && run.InstanceId == id, "record identity");
        string header = $"开始训练\n运行目录 C:\\private\\{id}\n更新 1 秒 0.9 损失 0.8 MiB 318\n";
        var data = Encoding.UTF8.GetBytes(header + "更新 40 秒 1.5 损失 0.425 MiB 333\n");
        int cut = Array.IndexOf(data, (byte)0xE6, Encoding.UTF8.GetByteCount(header)) + 1;
        Check(cut > 1, "test split");
        File.WriteAllBytes(log, data[..cut]);
        watcher.Notice(log);
        Check(watcher.Read(now).Single().Detail?.Contains("第 40 步") != true, "partial line accepted");
        using (var stream = new FileStream(log, FileMode.Append, FileAccess.Write, FileShare.ReadWrite))
            stream.Write(data.AsSpan(cut));
        var progress = WaitFor(x => x is [{ Status: "第 1/4 轮", Detail: var detail }] && detail!.Contains("第 40 步")).Single();
        Check(progress.Detail == "训练 1/4 轮 · 第 40 步 · 损失 0.425 · 333 MiB" && progress.Percent == null,
            "training metrics or invented percentage");
        Check(TrainingActivity.Current(progress, now.AddMinutes(16))?.Status == "等待更新" &&
              TrainingActivity.Current(progress, now.AddHours(6)) == null, "stale training activity");
        File.AppendAllText(log, "val_ap=0.492\n");
        var validation = WaitFor(x => x.Single().Detail!.Contains("验证 AP")).Single();
        Check(validation.Detail!.Contains("49.2%"), "validation metric");
        File.AppendAllText(log, "Epoch 2/4 Step 1/100 loss=0.2\n");
        var nextEpoch = WaitFor(x => x.Single().Detail!.StartsWith("训练 2/4")).Single();
        Check(nextEpoch.Phase == LivePhase.Running && !nextEpoch.Detail!.Contains("验证 AP"), "epoch transition");
        File.WriteAllText(Path.Combine(root, "other.out"), "Epoch [3/8] loss: 0.047\n");
        var concurrent = WaitFor(x => x.Length == 2);
        var other = concurrent.Single(x => x.InstanceId != id);
        Check(other.Caption == "模型训练" && other.Detail!.Contains("3/8") &&
              LiveActivity.Combine(concurrent, now).Length == 2, "two runs collapsed");
        Check(IslandAlerts.StartingActivity([progress, other], other.Key) == other, "wrong run announced");
        TransferChecks.Display([progress, other], now, "island-training");
        TransferChecks.Display([validation], now, "island-validation");
        Replace(Record(id, "finished"));
        var finished = WaitFor(x => x.Any(i => i.Phase == LivePhase.Complete)).Single(x => x.InstanceId == id);
        Check(finished.Status == "已完成" && finished.Detail!.Contains("峰值 334 MiB") &&
              TrainingActivity.Current(finished, now.AddSeconds(11)) == null && !finished.ToString().Contains("private"),
            "end of training, privacy or timeout");
        File.AppendAllText(log, "更新 99 秒 2 损失 3\n");
        watcher.Notice(log);
        Check(watcher.Read(now).Single(x => x.InstanceId == id).Phase == LivePhase.Complete, "late update revived an ended run");
        var failed = new TrainingRun(id);
        using var record = JsonDocument.Parse(Record(id, "failed"));
        Check(failed.Record(record.RootElement, now) && failed.Snapshot() is { Phase: LivePhase.Error } error &&
              error.AlertTime == now && !error.ToString().Contains("private") && TrainingActivity.Current(error, now.AddSeconds(11)) == null,
            "failure suppressed, persistent, or exposed exception");
        watcher.Dispose();
        Check(!watcher.Watching && !watcher.NeedsRead(now), "watcher not retired");

        var twice = new TrainingRun(id);
        twice.Line("Epoch 1/2 loss: 0.21", now);
        twice.Line("Epoch 2/2 loss: 0.19", now);
        Check(twice.Phase == LivePhase.Running, "last epoch is not proof of success");
        twice.Line("Training finished", now);
        using var success = JsonDocument.Parse(Record(id, "finished"));
        twice.Record(success.RootElement, now.AddSeconds(2));
        Check(twice.Snapshot() is { Phase: LivePhase.Complete } complete && complete.AlertTime == now,
            "two completion alerts for one run");
        var oom = new TrainingRun(id);
        oom.Line("Epoch 2/3", now);
        oom.Line("torch.cuda.OutOfMemoryError: sensitive driver output", now);
        Check(oom.Snapshot() is { Phase: LivePhase.Error, Detail: "训练显存不足" }, "unsanitized OOM");
        Feed(root, now);
        Overflow(now);
        Recovery(now);
        Journal(now);
        Modern(now);
        CountedStages(now);
        OpenWriter(now);
    }

    private static void OpenWriter(DateTimeOffset now)
    {
        var root = Directory.CreateDirectory(Path.Combine(Config.Dir, "open-writer")).FullName;
        var log = Path.Combine(root, "train.log");
        using var writer = new StreamWriter(new FileStream(log, FileMode.CreateNew, FileAccess.Write, FileShare.ReadWrite))
            { AutoFlush = true };
        writer.WriteLine("Epoch 1/3 Step 1/81 loss: 0.25");
        using (var observer = new TrainingActivity(root))
        {
            observer.Notice(log);
            var first = observer.Read(now).Single();
            Check(!observer.TailDue(now.AddMilliseconds(300)) && observer.TailDue(now.AddMilliseconds(500)),
                "missing or excessive interval for an open training log");
            // The writer stays open with no explicit Notice after the first line.
            // Recovery must also work on NTFS when Changed is not raised at flush.
            writer.WriteLine("train 1800 / 2000");
            var row = observer.Read(now.AddMilliseconds(500)).Single();
            Check(row.Key == first.Key && row.Progress?.Done == 1800, "missed active writer");
            writer.WriteLine("train 2000 / 2000");
            Check(observer.Read(now.AddSeconds(1)).Single().Progress?.Percent == 100, "missed split end");
            writer.WriteLine("val 0 / 360");
            Check(observer.Read(now.AddSeconds(1.5)).Single().Progress is { Done: 0, Total: 360 }, "missed new split");
            var quiet = observer.Read(now.AddMinutes(2)).Single();
            Check(quiet.Updated == now.AddSeconds(1.5) && !observer.TailDue(now.AddMinutes(2).AddSeconds(1)),
                "no-op poll prolonged activity or continued rapid checks");
            observer.Read(now.AddMinutes(16));
            Check(!observer.TailDue(now.AddMinutes(18)), "stale log kept fast polling");
            writer.WriteLine("Epoch 2/3 Step 1/81");
            observer.Notice(log);
            var resumed = now.AddMinutes(19);
            observer.Read(resumed);
            Check(observer.TailDue(resumed.AddSeconds(1)), "new write did not wake quiet log");
            writer.WriteLine("Training complete");
            Check(observer.Read(resumed.AddSeconds(1)).Single().Phase == LivePhase.Complete &&
                !observer.TailDue(resumed.AddMinutes(2)), "finished log kept polling");
        }
        var config = new Config { IslandDrives = false, IslandDownloads = false, IslandCodex = false,
            IslandFileOperations = false, IslandAccessories = false, IslandPower = false, TrainingFolder = root };
        using var feed = new ActivityFeed(config, now);
        feed.RefreshAsync(now).GetAwaiter().GetResult();
        using var next = new StreamWriter(new FileStream(Path.Combine(root, "next.log"), FileMode.CreateNew,
            FileAccess.Write, FileShare.ReadWrite)) { AutoFlush = true };
        next.WriteLine("Epoch 2/3 Step 1/81 loss: 0.12");
        Check(SpinWait.SpinUntil(() =>
        {
            feed.RefreshAsync(now).GetAwaiter().GetResult();
            return feed.Collect(now, []) is [{ Progress: { Epoch: 2, Done: 1 } }];
        }, 3000), "full poll lost current epoch");
        var live = feed.Collect(now, []);
        next.WriteLine("Epoch 2/3 Step 2/81 loss: 0.11");
        feed.RefreshAsync(now.AddMilliseconds(500), true).GetAwaiter().GetResult();
        Check(feed.ApplySteps(live) && live[0].Progress?.Done == 2 && !feed.ApplySteps(live),
            "short log poll missed or repeated step");
        next.WriteLine("Training complete");
        feed.RefreshAsync(now.AddSeconds(1)).GetAwaiter().GetResult();
        Check(feed.Collect(now.AddSeconds(1), []) is [{ Phase: LivePhase.Complete }], "full poll missed completion");
    }

    private static void Recovery(DateTimeOffset now)
    {
        var config = App.Config;
        var original = (config.TrainingFolder, config.ResumeTraining, config.MoreTrainingFolders);
        var first = Directory.CreateDirectory(Path.Combine(Config.Dir, "recover")).FullName;
        var second = Directory.CreateDirectory(Path.Combine(Config.Dir, "independent")).FullName;
        var log = Path.Combine(first, "current.log");
        var other = Path.Combine(second, "other.out");
        try
        {
            config.TrainingFolder = first;
            config.MoreTrainingFolders = [second];
            config.ResumeTraining = true;
            using (var training = new TrainingActivity(first, true))
            {
                training.Read(now);
                File.WriteAllText(log, "Epoch 1/5 loss: 0.9\n");
                training.Notice(log);
                var initial = training.Read(now).Single();
                Check(initial.Location != null && initial.Location.Allowed(log) &&
                    !TrainingActivity.InFolder(first, other), "untrusted training location");
                File.AppendAllText(log, "Epoch 2/5 loss: 0.8\n");
                training.Notice(log);
                training.Read(now.AddMinutes(1));
                File.AppendAllText(log, "Epoch 3/5 loss: 0.7\n");
                training.Notice(log);
                var row = training.Read(now.AddMinutes(2)).Single();
                Check(row.Insight != null && row.Insight.Contains("0.8 → 0.7") && row.Insight.Contains("2 分钟"), "training trend and ETA");
            }
            var cfg = new Config { IslandDrives = false, IslandDownloads = false, IslandCodex = false,
                IslandFileOperations = false, IslandAccessories = false, IslandPower = false,
                TrainingFolder = first, MoreTrainingFolders = [second], ResumeTraining = true };
            using var feed = new ActivityFeed(cfg, now);
            var at = now.AddMinutes(3);
            feed.RefreshAsync(at).GetAwaiter().GetResult();
            Check(feed.Collect(at, []) is [{ Status: "第 3 轮" }], "recent job missing after restart");
            File.WriteAllText(other, "Epoch 2/4\n");
            Check(SpinWait.SpinUntil(() =>
            {
                feed.RefreshAsync(at).GetAwaiter().GetResult();
                return feed.Collect(at, []).Length == 2;
            }, 3000), "second training root ignored");
            cfg.IslandFileOperations = true;
            feed.Configure(cfg, at);
            cfg.IslandFileOperations = false;
            cfg.ResumeTraining = false;
            feed.Configure(cfg, at);
            Check(feed.ReaderStarts == 2 && feed.Collect(at, []).Length == 2, "unchanged observers reset");
            cfg.MoreTrainingFolders.Clear();
            feed.Configure(cfg, at);
            Check(feed.Collect(at, []).Length == 1, "removed directory retained");
        }
        finally
        {
            (config.TrainingFolder, config.ResumeTraining, config.MoreTrainingFolders) = original;
            TrainingActivity.Forget(first);
            TrainingActivity.Forget(second);
        }
    }

    private static void Modern(DateTimeOffset now)
    {
        string id = Guid.NewGuid().ToString("N");
        var steps = new TrainingRun(id);
        steps.Line("Epoch [2/8] Step [40/100] loss: 0.31", now);
        Check(steps.Snapshot() is { Progress: { Epoch: 2, Done: 40, Total: 100, Percent: 40 },
            DisplayStatus: "第 2/8 轮 · 40%" }, "epoch plus step label");
        steps.Line("Step 100/100 loss: 0.1", now.AddMilliseconds(500));
        Check(steps.Snapshot() is { Progress.Percent: 100, Phase: LivePhase.Running }, "end of epoch marked finished");
        steps.Line("Epoch 3/8", now.AddSeconds(1));
        Check(steps.Snapshot() is { Progress: null, Status: "第 3 轮" }, "step leaked across epochs");
        steps.Line("Epoch 3/8 Step 0/16", now.AddSeconds(2));
        Check(steps.Snapshot() is { Progress: { Epoch: 3, Percent: 0 } }, "zero progress");
        steps.Line("Epoch 3/8 Step 17/16", now.AddSeconds(3));
        Check(steps.Snapshot()?.Progress == null, "invalid total created a fake percentage");
        steps.Line("Epoch 3/8 Step 12", now.AddSeconds(3));
        Check(steps.Snapshot() is { Progress: null, Detail: { } numbers } && numbers.Contains("第 12 步"), "step without denominator");
        steps.Line("Epoch 3/8 Global Step 40/100", now.AddSeconds(3));
        Check(steps.Snapshot()?.Progress == null, "global step shown as within-epoch progress");
        steps.Line("Epoch 3/8 Step 12/16", now.AddSeconds(4));
        Check(TrainingActivity.Current(steps.Snapshot()!, now.AddMinutes(16)) is { Progress: null }, "stale meter");
        steps.Line("KeyboardInterrupt", now.AddSeconds(5));
        Check(steps.Snapshot() is { Progress: null, Phase: LivePhase.Stopped }, "meter survived interrupt");
        Check(TrainingProgress.Create(3, int.MaxValue - 1, int.MaxValue)?.Percent == 99 &&
            TrainingProgress.Create(3, -1, 20) == null && TrainingProgress.Create(3, 1, 0) == null,
            "step integer range or overflow");
        var run = new TrainingRun(id);
        using var tree = JsonDocument.Parse(JsonSerializer.Serialize(new { schema = 1, id, state = "running",
            config = new { training = true, test = false } }));
        Check(run.Record(tree.RootElement, now, true), "missing epoch count rejected");
        run.Line("train 25/100", now);
        Check(run.Snapshot() is { Progress: { Done: 25, Total: 100 } }, "batch progress");
        run.Line("Epoch 2/8", now);
        Check(run.Snapshot() is { Progress: null, Status: "第 2 轮" }, "new epoch retained batch progress");
        var path = Directory.CreateDirectory(Path.Combine(Config.Dir, "training-inbox")).FullName;
        string input = Path.Combine(path, id + ".json");
        using var proc = System.Diagnostics.Process.GetCurrentProcess();
        void Report(string state, long offset = 0, int? step = null, int? total = null, int epoch = 2) => File.WriteAllText(input, JsonSerializer.Serialize(new
        {
            v = 1, id, name = "Demo", pid = proc.Id, born = proc.StartTime.ToFileTimeUtc() + offset, state,
            started = now.ToUnixTimeSeconds(), at = now.ToUnixTimeSeconds(), epoch, epochs = 8, loss = 0.45, step, steps_per_epoch = total
        }));
        using var inbox = new TrainingInbox();
        Report("running", 2000);
        Check(inbox.Read(now).Length == 0, "reused pid attached");
        Report("running");
        var signals = inbox.Read(now);
        Check(signals is [{ Row: { Status: "第 2/8 轮" } }], "live process detection");
        var list = new System.Collections.Generic.List<LiveActivity> { run.Snapshot()! };
        TrainingInbox.Merge(list, signals);
        Check(list.Count == 1 && list[0].Detail!.Contains("0.45"), "duplicate job across observers");
        Report("running", step: 8);
        Check(inbox.Read(now) is [{ Row: { Progress: null, Detail: { } text } }] && text.Contains("第 8 步"), "unknown total");
        Report("running", total: 16);
        signals = inbox.Read(now);
        Check(signals is [{ Row: { ExpectsSteps: true, Progress: null } }], "unobserved steps displayed before first sample");
        LiveActivity[] initial = [signals[0].Row];
        Report("running", step: 1, total: 16);
        File.SetLastWriteTimeUtc(input, new DateTime(signals[0].WriteTicks, DateTimeKind.Utc).AddSeconds(1));
        Check(TrainingInbox.ApplySteps(initial, inbox.ReadSteps(signals, now)) && initial[0].Progress?.Done == 1,
            "first step waits for full scan");
        Report("running", step: 8, total: 16);
        signals = inbox.Read(now);
        Check(signals is [{ Row.Progress.Percent: 50 }], "live percentage");
        var original = signals[0].Row;
        LiveActivity[] current = [original with { InstanceId = "log" }, original with { ReportId = "other" }];
        Check(ReferenceEquals(signals, inbox.ReadSteps(signals, now)), "unchanged steps allocated new state");
        Report("running", step: 1, total: 20, epoch: 3);
        File.SetLastWriteTimeUtc(input, new DateTime(signals[0].WriteTicks, DateTimeKind.Utc).AddSeconds(1));
        Check(ReferenceEquals(signals, inbox.ReadSteps(signals, now.AddSeconds(6))), "inactive report fast path");
        var next = inbox.ReadSteps(signals, now);
        Check(TrainingInbox.ApplySteps(current, next) && current[0] is { InstanceId: "log", Progress: { Percent: 5, Epoch: 3 } }
            && current[1].Progress?.Percent == 50, "overlapping jobs or merged observer changed identity");
        Check(!TrainingInbox.ApplySteps(current, next), "duplicate update");
        Report("finished", step: 14, total: 16);
        Check(inbox.Read(now) is [{ Row: { Phase: LivePhase.Complete, Progress: null } }], "completed signal");
        Check(inbox.Read(now.AddSeconds(12)).Length == 0, "expired signal");
        File.Delete(input);
    }

    private static void CountedStages(DateTimeOffset now)
    {
        // Start the watcher mid-experiment. Only the new append should trigger
        // discovery, even if the manifest was created before WinBar started.
        string root = Directory.CreateDirectory(Path.Combine(Config.Dir, "live-stages")).FullName;
        string id = Guid.NewGuid().ToString("N");
        string dir = Directory.CreateDirectory(Path.Combine(root, "train", id)).FullName;
        string record = Path.Combine(dir, "run.json"), log = Path.Combine(dir, "train.log");
        string Manifest(string state) => JsonSerializer.Serialize(new { schema = 1, id, state,
            config = new { epochs = 3 } });
        File.WriteAllText(record, Manifest("running"));
        File.WriteAllText(log, $"运行目录 C:\\experiments\\train\\{id}\ntrain 1200 / 2000\n");
        using var observer = new TrainingActivity(root);
        Check(observer.Read(now).Length == 0, "startup scanned a previous run");
        LiveActivity Append(string line)
        {
            File.AppendAllText(log, line + "\n");
            observer.Notice(log);
            return observer.Read(now).Single();
        }
        var train = Append("train 1400 / 2000");
        Check(train is { Status: "训练集 1400/2000", Caption: "模型训练", CompactTitle: "模型训练",
            Progress: { Stage: "训练集", Done: 1400, Total: 2000, PercentText: "70%" } } &&
            train.Location?.Log == log && train.InstanceId == id, "missing counted train background after restart");
        Check(Append("train 2000 / 2000") is { Phase: LivePhase.Running, Progress.PercentText: "100%" },
            "end of a split marked the entire job as complete");
        var val = Append("val 200 / 360");
        Check(val is { Status: "验证集 200/360", Detail: "验证集 200/360",
            Progress: { Stage: "验证集", Done: 200, Total: 360, PercentText: "55.6%" } } &&
            val.Key == train.Key && val.Progress != train.Progress, "validation inherited the training denominator");
        Check(Append("val 361/360").Progress == val.Progress, "invalid count changed the fill");
        Check(Append("VAL 0/360").Progress is { Stage: "验证集", Done: 0 }, "zero or uppercase split");
        Check(Append("Epoch 2/3 Step 40/81 loss: 0.31") is { Progress: { Stage: null, Epoch: 2, Done: 40, Total: 81 } },
            "epoch inherited a data split");
        Check(Append("val_ap=0.72").Progress == null, "old meter on validation metric");
        Check(Append("Epoch 3/3 Step 81/81 loss: 0.16") is { Phase: LivePhase.Running, Progress.PercentText: "100%" },
            "last epoch declared complete");
        File.WriteAllText(record, Manifest("finished"));
        observer.Notice(record);
        Check(observer.Read(now).Single() is { Phase: LivePhase.Complete, Progress: null }, "missing explicit completion");

        var unrelated = new TrainingRun(Guid.NewGuid().ToString("N"));
        unrelated.Line("train 100/200", now);
        unrelated.Line("VAL 18/30", now);
        Check(unrelated.Snapshot() == null, "unverified log counts produced training");
        Check(TrainingProgress.Create(0, 99999, 100000)?.PercentText == "99.9%", "rounded up to false completion");
        Check(TrainingProgress.Create(0, 10, 2000000, "读入")?.CompactLabel == "读入", "bulk counts overflowed capsule");
    }

    private static void Journal(DateTimeOffset now)
    {
        var journal = new ActivityJournal();
        var one = new LiveActivity(LiveSource.Codex, LivePhase.Running, now, ThreadId: "a");
        var two = new LiveActivity(LiveSource.Training, LivePhase.Running, now, InstanceId: "b");
        LiveActivity[] rows = [one, two];
        var file = new LiveActivity(LiveSource.Chrome, LivePhase.Running, now);
        var sorted = LiveActivity.Combine([one, file, two], now);
        Check(sorted.SequenceEqual(new[] { two, file, one }) && IslandAlerts.StartingActivity(sorted, file.Key) == null,
            "training > file transfer > running Codex");
        Check(LiveActivity.Combine([two, one with { Phase = LivePhase.Waiting }], now)[0].Source == LiveSource.Codex,
            "input request hidden by training");
        journal.Update(rows);
        journal.Pin(two);
        journal.Mute(two);
        Check(journal.Preferred(rows, now) == two && journal.Muted(two), "pin or mute");
        journal.Cycle(rows, 1, now);
        Check(journal.Preferred(rows, now) == one && journal.Preferred(rows, now.AddSeconds(9)) == two, "cycle timeout");
        var alerts = new IslandAlerts(now);
        var error = two with { Phase = LivePhase.Error };
        Check(alerts.Next([error], now, true, journal.Muted) == null, "muted job announced");
        journal.Update([error]);
        journal.Update([]);
        Check(journal.History.Count == 1 && !journal.Muted(two), "failure lost");
        journal.Clear();
        Check(journal.History.Count == 0 && journal.Current.Length == 0 && !journal.Pinned(two), "privacy cleanup");
        App.Config.FolderCommands.Add("样例目录", Config.Dir);
        Check(QuickActions.Results(">样例目录").Count == 1, "missing custom folder");
        App.Config.PresentationPrivacy = true;
        Check(QuickActions.Results(">样例目录").Count == 0, "privacy exposed custom folder");
        App.Config.PresentationPrivacy = false;
        App.Config.FolderCommands.Clear();
        Check(QuickActions.Results(">训练").Count > 0 && QuickActions.Results(">额度").Count > 0, "command routing");
    }

    private static void Overflow(DateTimeOffset now)
    {
        var root = Directory.CreateDirectory(Path.Combine(Config.Dir, "burst")).FullName;
        string log = Path.Combine(root, "a.log");
        File.WriteAllText(log, "Epoch 1/3\n");
        using var observer = new TrainingActivity(root);
        observer.Notice(log);
        var first = observer.Read(now).Single();
        for (int i = 0; i < 160; i++)
        {
            var file = Path.Combine(root, $"{i}.out");
            File.WriteAllText(file, "info\n");
            observer.Notice(file);
        }
        File.AppendAllText(log, "Training complete");
        observer.Notice(log);
        LiveActivity[] rows = [];
        for (int i = 0; i < 40; i++) rows = observer.Read(now.AddSeconds(i));
        Check(rows is [{ Phase: LivePhase.Complete }] && rows[0].Key == first.Key,
            "completion lost after queue/cursor pressure or missing final newline");
        File.AppendAllText(log, "\n");
        observer.Notice(log);
        Check(observer.Read(now.AddMinutes(1)).Single().Updated == rows[0].Updated, "late newline replayed completion");
        var partial = Path.Combine(root, "tail.log");
        File.WriteAllText(partial, "Epoch 1/3\nTraining comple");
        observer.Notice(partial);
        Check(observer.Read(now).Any(x => x.Phase == LivePhase.Running), "partial completion accepted");
    }

    private static void Feed(string root, DateTimeOffset now)
    {
        var config = new Config { IslandDrives = false, IslandDownloads = false, IslandCodex = false,
            IslandFileOperations = false, IslandAccessories = false, IslandPower = false, TrainingFolder = root };
        using var feed = new ActivityFeed(config, now);
        feed.RefreshAsync(now).GetAwaiter().GetResult();
        Check(feed.Collect(now, []).Length == 0, "feed replayed the directory");
        string task = Path.Combine(root, "live.log");
        File.WriteAllText(task, "Epoch 5/12 loss: 0.204\n");
        Check(SpinWait.SpinUntil(() =>
        {
            feed.RefreshAsync(now).GetAwaiter().GetResult();
            return feed.Collect(now, []) is [{ Source: LiveSource.Training, Status: "第 5 轮" }];
        }, 3000), "no island activity from a live write");
        File.AppendAllText(task, "Training completed\n");
        Check(SpinWait.SpinUntil(() =>
        {
            feed.RefreshAsync(now).GetAwaiter().GetResult();
            return feed.Collect(now, []) is [{ Phase: LivePhase.Complete }];
        }, 3000) && feed.Collect(now.AddSeconds(11), []).Length == 0, "end of activity never expired");
    }

    // Optional, explicitly selected pair. No traversal, file copying, model
    // loading or experiment execution. Output only aggregate parser results.
    internal static void Replay(string log, string record)
    {
        string id = Path.GetFileName(Path.GetDirectoryName(record))!;
        Check(Guid.TryParseExact(id, "N", out _) && new FileInfo(log).Length <= 1024 * 1024 &&
            new FileInfo(record).Length <= 524288, "expected a small log and its run record");
        var now = DateTimeOffset.UtcNow;
        var run = new TrainingRun(id);
        int steps = 0, validations = 0, transitions = 0;
        bool matching = false;
        foreach (string line in File.ReadLines(log))
        {
            if (line.StartsWith("运行目录 ")) matching = line.TrimEnd().EndsWith(id, StringComparison.Ordinal);
            run.Line(line, now);
            if (run.Snapshot() is not { } row) continue;
            if (line.Contains("损失 ") && row.Status.EndsWith("步")) steps++;
            if (line.Contains("val_ap") && row.Detail!.Contains("验证 AP")) validations++;
            if (row.Phase != LivePhase.Running) transitions++;
        }
        var logged = run.Phase;
        using var doc = JsonDocument.Parse(File.ReadAllBytes(record));
        Check(matching && steps > 0 && run.Record(doc.RootElement, now), "log and record did not match");
        Check(logged == LivePhase.Running || logged == run.Phase, "log disagrees with final record");
        if (Environment.GetEnvironmentVariable("WINBAR_TEST_TRAINING_ROOT") is { Length: > 0 } root)
        {
            using var watcher = new TrainingActivity(root);
            Check(watcher.Read(now).Length == 0 && watcher.Watching, "live directory watcher unavailable or replayed history");
            watcher.Notice(record);
            watcher.Notice(log);
            var result = watcher.Read(now).Single(x => x.InstanceId == id);
            Check(result.Phase == run.Phase && TrainingActivity.Current(result, now) == null,
                "record failed through the actual directory filter or an old result was announced");
        }
        Console.WriteLine($"Replay   updates={steps} validation={validations} endLines={transitions} log={logged} record={run.Phase}");
    }
}
