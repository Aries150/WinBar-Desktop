"""Small deterministic CPU-only integration probe. No downloads or model files."""
import argparse
from pathlib import Path
import sys
import time

import torch

parser = argparse.ArgumentParser()
parser.add_argument("--helper", type=Path, required=True)
parser.add_argument("--epochs", type=int, default=8)
parser.add_argument("--seconds", type=float, default=3.2)
args = parser.parse_args()
sys.path.insert(0, str(args.helper.parent))
import winbar_training

torch.manual_seed(42)
torch.set_num_threads(1)
x = torch.randn(1024, 8, device="cpu")
y = (x[:, 0] - x[:, 1] + 0.4 * x[:, 2] > 0).long()
model = torch.nn.Sequential(torch.nn.Linear(8, 16), torch.nn.ReLU(), torch.nn.Linear(16, 2))
optimizer = torch.optim.Adam(model.parameters(), lr=0.02)
batches = tuple(zip(x.split(64), y.split(64)))
with winbar_training.track("CPU MLP", epochs=args.epochs, steps_per_epoch=len(batches), probe=True) as job:
    assert job.path and job.path.exists(), "WinBar registration failed"
    print("Probe", job.data["id"], flush=True)
    # Keep the demo visible across several island refreshes. This time is not a benchmark.
    time.sleep(min(2.2, args.seconds))
    for epoch in range(1, args.epochs + 1):
        total = 0
        sent = 0
        for step, (xb, yb) in enumerate(batches, 1):
            optimizer.zero_grad()
            loss = torch.nn.functional.cross_entropy(model(xb), yb)
            loss.backward()
            optimizer.step()
            total += loss.item()
            sent += job.update(epoch=epoch, step=step, loss=total / step)
            time.sleep(args.seconds / len(batches))
        avg = total / len(batches)
        if epoch == 1:
            initial = avg
        print("epoch", epoch, "loss", round(avg, 5), "sent", sent, flush=True)
    accuracy = (model(x).argmax(1) == y).float().mean().item()
    print("accuracy", accuracy, flush=True)
    assert avg < initial and accuracy > 0.9
