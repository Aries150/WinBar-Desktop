"""Optional local WinBar progress. Standard library only. No network, no daemon.

    with track("Demo", epochs=10, steps_per_epoch=len(loader)) as job:
        ...
        job.update(epoch=epoch, step=step, loss=loss_value)

Or register a running process once:
    python winbar_training.py --pid 1234 --name Demo

Use a short non-sensitive label. No log contents, commands or paths are sent.
"""
import argparse
import contextlib
import ctypes
import hashlib
import json
import math
import os
from pathlib import Path
import re
import sys
import time
import uuid


def _creation(pid):
    if sys.platform != "win32":
        return None
    kernel = ctypes.WinDLL("kernel32", use_last_error=True)
    kernel.OpenProcess.restype = ctypes.c_void_p
    handle = kernel.OpenProcess(0x1000, False, ctypes.c_uint32(pid))
    if not handle:
        return None
    try:
        stamps = [ctypes.c_ulonglong() for _ in range(4)]
        if kernel.GetProcessTimes(ctypes.c_void_p(handle), *(ctypes.byref(v) for v in stamps)):
            return stamps[0].value
    finally:
        kernel.CloseHandle(ctypes.c_void_p(handle))


def _inbox():
    root = Path(__file__).resolve().parents[1]
    install = Path(os.environ["LOCALAPPDATA"]) / "Programs" / "WinBar"
    if root == install or install.is_dir():
        return root / "data" / "training-inbox"
    return Path(os.environ["APPDATA"]) / "WinBar" / "training-inbox"


class _Job:
    def __init__(self):
        self.path = None
        self.data = {}
        self.last = self.last_end = float("-inf")

    def start(self, name, pid, epochs=None, run_id=None, log=None, probe=False, steps_per_epoch=None):
        if not 0 < pid <= 2147483647 or not (born := _creation(pid)):
            return False
        label = re.sub(r"[^\w .()+-]", "", str(name))[:32].strip() or "训练"
        key = uuid.UUID(str(run_id)).hex if run_id else uuid.uuid4().hex
        folder = _inbox()
        folder.mkdir(parents=True, exist_ok=True)
        if folder.is_symlink() or getattr(folder, "is_junction", lambda: False)():
            return False
        self.path = folder / (key + ".json")
        self.data = dict(v=1, id=key, name=label, pid=pid, born=born,
                         started=int(time.time()), probe=bool(probe))
        if log:
            self.data["logKey"] = hashlib.sha256(os.path.abspath(log).upper().encode("utf8")).hexdigest()
        return self._send("running", epochs=epochs, steps_per_epoch=steps_per_epoch)

    def _send(self, phase, **metrics):
        if self.path is None:
            return False
        try:
            # Retain the latest step even when the write is throttled. Finishing a
            # fast/failed job flushes the last real observation, never a guessed 100%.
            for key, val in metrics.items():
                if val is None:
                    continue
                if key in ("loss", "ap"):
                    # A tensor-to-float conversion can block the entire GPU stream.
                    if isinstance(val, (float, int)) and math.isfinite(val):
                        self.data[key] = float(val)
                elif isinstance(val, int) and not isinstance(val, bool) and (0 if key == "step" else 1) <= val <= 2147483647:
                    if key == "epoch" and val != self.data.get("epoch"):
                        self.data.pop("step", None)
                        self.data.pop("loss", None)
                        self.data.pop("ap", None)
                    self.data[key] = val
                else:
                    self.data.pop(key, None)
            if phase == "running":
                now = time.monotonic()
                measured = "steps_per_epoch" in self.data and "step" in self.data
                at_end = measured and self.data["step"] == self.data["steps_per_epoch"]
                # One bounded end-of-epoch flush keeps a validation pause at 100%.
                # Tiny, fast epochs and failed writes must not bypass the rate cap.
                if now - self.last < (0.25 if measured else 1.0) and not (at_end and now - self.last_end >= 1):
                    return False
                if at_end:
                    self.last_end = now
                self.last = now
            self.data.update(state=phase, at=int(time.time()))
            tmp = self.path.with_suffix("." + uuid.uuid4().hex + ".tmp")
            try:
                with tmp.open("x", encoding="utf-8") as f:
                    json.dump(self.data, f, ensure_ascii=False, allow_nan=False)
                os.replace(tmp, self.path)
            finally:
                with contextlib.suppress(OSError):
                    tmp.unlink()
            return True
        except Exception:
            return False

    def update(self, *, epoch=None, step=None, steps_per_epoch=None, loss=None, ap=None):
        # Use already computed Python scalars. Do not force a GPU synchronization.
        return self._send("running", epoch=epoch, step=step, steps_per_epoch=steps_per_epoch, loss=loss, ap=ap)


@contextlib.contextmanager
def track(name, *, epochs=None, run_id=None, log=None, probe=False, steps_per_epoch=None):
    job = _Job()
    with contextlib.suppress(Exception):
        job.start(name, os.getpid(), epochs, run_id, log, probe, steps_per_epoch)
    try:
        yield job
    except BaseException as err:
        state = "stopped" if isinstance(err, (KeyboardInterrupt, GeneratorExit)) else "failed"
        if isinstance(err, SystemExit) and err.code in (None, 0):
            state = "finished"
        job._send(state)
        raise
    else:
        job._send("finished")


def main():
    p = argparse.ArgumentParser(description="Attach WinBar to a local training PID. Never launches a job.")
    p.add_argument("--pid", type=int, required=True)
    p.add_argument("--name", default="训练")
    p.add_argument("--epochs", type=int)
    p.add_argument("--run-id", type=uuid.UUID)
    p.add_argument("--log", type=Path)
    args = p.parse_args()
    job = _Job()
    try:
        if job.start(**vars(args)):
            print("Registered locally:", job.data["id"])
            return 0
    except Exception:
        pass
    print("Not registered. Check the local PID and WinBar data directory.", file=sys.stderr)
    return 1


if __name__ == "__main__":
    sys.exit(main())
