# 把本机训练显示在 WinBar

在「设置 → Dock 与顶栏 → 灵动岛」打开「模型训练」。训练、下载与文件操作都排在普通运行中的 Codex 前面。待回复、异常和刚结束的提醒仍可短暂出现。若希望在顶栏自动收起时持续查看，打开「顶栏收起后仍显示」。

## 新的 Python 训练入口

安装包已包含上报工具。从源码构建时，将仓库里的 [winbar_training.py](../tools/winbar_training.py) 复制到 WinBar.exe 同级的 `tools` 子目录。以下示例使用固定安装目录 `%LOCALAPPDATA%\Programs\WinBar`，便携版请换成实际目录。只用 Python 标准库。把下面的可选适配放在入口层，按原训练逻辑替换示例中的 train_step。训练失败会继续抛出原异常。只在主进程或 rank 0 上报。

~~~python
import os
import sys
from pathlib import Path
from contextlib import nullcontext

def track_if_available(label, **kwargs):
    helper = Path(os.environ["LOCALAPPDATA"]) / "Programs" / "WinBar" / "tools"
    if not (helper / "winbar_training.py").is_file():
        return nullcontext(None)
    sys.path.insert(0, str(helper))
    try:
        from winbar_training import track
        return track(label, **kwargs)
    except ImportError:
        return nullcontext(None)
    finally:
        sys.path.remove(str(helper))

with track_if_available("Demo", epochs=8, steps_per_epoch=len(loader)) as job:
    for epoch in range(1, 9):
        for step, batch in enumerate(loader, 1):
            loss_value = train_step(batch)  # 这里沿用已有的训练代码
            if job:
                job.update(epoch=epoch, step=step, loss=loss_value)
~~~

### 轮次和阶段进度

![第 3 轮走到 64/100 步，灵动岛和展开列表的背景都填充到 64%](images/progress-dark.png)

整块背景从左向右填充。自动监听能识别日志中的 `train 1400/2000` 和 `val 200/360`，分别显示训练集 70% 和验证集 55.6%。换阶段会重新计算，单个阶段达到 100% 仍是蓝色，收到训练成功的状态后才转为绿色。

背景长度随实际计数更新。两次上报之间，流光会从已填充区域扫过，进度值保持不变。使用电池、开启节能或关闭系统动画时会暂停循环扫光。

进度为本轮已完成的 step 除以 steps_per_epoch。第 3/8 轮走到 40/100 步时，胶囊显示本轮 40%，点开可见步数和已有损失。换轮从左侧重新开始。可在每轮开始前调用 job.update(epoch=epoch, step=0)。若每轮长度不同，请在 update 传入当轮的 steps_per_epoch。没有可靠总数就省略，仍然显示已知的轮次和步数。

- 示例按 batch 计数。若按梯度累积后的更新计数，请在实际 optimizer.step() 之后上报本轮更新次数，分母也用本轮计划更新次数。跨轮累加的 global_step 不能直接配每轮总数。
- 仅传已知的普通数值。可选 loss、ap（0 到 1）、epoch 和 epochs。不应为了显示而额外执行验证、同步 GPU 或把张量搬到 CPU。
- 脚本合并密集上报，本轮进度常规更新间隔至少 250 毫秒，轮末每秒可额外刷新一次。无总数时间隔至少 1 秒。开始和结束单独上报。WinBar 仅在可见且持续接收步数时加快读取，快速训练可能跳过中间步数。
- 自动监听也识别明确的 `Epoch 3/8 Step 40/100` 格式，以及已知轮次后的 `Step 41/100`。仅靠 PID 无法得知内部进度。

### 已有训练日志时怎样提高刷新频率

已有日志的训练入口可以直接向同一个文件追加进度，一行一个计数，写完换行并刷新缓冲。每个阶段切换时先写 0 和新总数，结束时写实际完成数。长时间提取特征可以每批检查一次时钟，间隔约半秒写一次累计处理量。在优化器更新之后记录本轮的 step，损失值仅复用手头已有的 Python 数值。无需同步显卡或累计打印每个微批的损失。

WinBar 优先接收文件变更通知。对于已经识别的运行中日志，还会定期检查有没有新增内容，弥补 Windows 对长时间打开的文件合并通知的情况。可见且近期有进度的日志约每半秒刷新一次。安静时逐步降频，超过 15 分钟未更新或任务结束就停止补读。新的写入通知仍可唤醒静默任务。一次补读每个目录最多检查 4 份已知日志，不扫描历史目录。界面显示最近一次实际进度，刷新之间的多次上报会合并。

若日志每 200 条才写一次，WinBar 只能确认这 200 条的进展。流光保持移动，不会根据时间猜测训练完成数。

最后一轮不代表成功，正常离开 with 块才明确上报完成。请将 with 放在实际训练的生命周期内，勿仅包住异步提交函数。

## 已启动的训练

对不能改动的脚本，在 PowerShell 里确认实际本机训练进程 PID，再执行一次。把 12345 换成真实编号。

~~~powershell
python -B "$env:LOCALAPPDATA\Programs\WinBar\tools\winbar_training.py" --pid 12345 --name Demo
~~~

脚本立即退出。WinBar 用 PID 与创建时间核实进程身份，等待真实退出码。仅登记 PID 能知道存活和进程退出，无法识别内部训练质量。若在 WinBar 首次读取前进程已退出，不能补推断成功。不要登记 Codex、终端、长期 Jupyter 内核或调度器的 PID。远程任务不适用。

若相同训练已有自动监听记录，优先传入同一 UUID（参数 --run-id 或 run_id），也可用 --log 或 log 指定被监听的本地日志，脚本只发送路径摘要用于合并。不要为同一任务重复登记。批量任务逐次使用独立标识。

## 隐私和验证

固定安装版读取 %LOCALAPPDATA%\Programs\WinBar\data\training-inbox。脚本与程序一起放置，便携版沿用程序自己的数据目录。上报文件是本地明文，含简短名称、PID、进程创建时间、任务标识、阶段状态及用户提供的数值。请勿用含私人信息的标签。不会传递命令行、原始日志、密钥、数据或权重，不启动网络服务。WinBar 会清理过期的有效上报，退出或暂停时文件可能暂留。演示保护与锁屏暂停显示。脚本不会启动、停止或修改目标进程。

在仓库根目录可运行 CPU 自检，需要本地 PyTorch。使用合成样本，不下载、保存模型或改动项目实验。示例会刻意在每一步之间留出时间，供观察灵动岛。仅 CPU MLP 自检会在 WinBar 日志写入 Training probe 渲染状态，不含原始损失或其他活动名称。

~~~powershell
python -B tests\tiny_training.py --helper "$env:LOCALAPPDATA\Programs\WinBar\tools\winbar_training.py"
~~~
