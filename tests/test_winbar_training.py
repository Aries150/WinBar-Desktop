"""Isolated protocol checks. Run with python -B tests/test_winbar_training.py."""
import json
from pathlib import Path
import sys
import tempfile
import unittest
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "tools"))
import winbar_training as wb


class ReporterTests(unittest.TestCase):
    def setUp(self):
        root = tempfile.TemporaryDirectory()
        self.addCleanup(root.cleanup)
        self.now = 0.0
        for hook in (patch.object(wb, "_inbox", return_value=Path(root.name)),
                     patch.object(wb, "_creation", return_value=42),
                     patch.object(wb.time, "monotonic", side_effect=lambda: self.now)):
            hook.start()
            self.addCleanup(hook.stop)

    @staticmethod
    def read(job):
        return json.loads(job.path.read_text(encoding="utf8"))

    def test_epoch_change_and_end(self):
        with wb.track("Unit", epochs=2, steps_per_epoch=4) as job:
            self.now = .25
            self.assertTrue(job.update(epoch=1, step=1, loss=.6))
            self.now = .30
            self.assertFalse(job.update(epoch=1, step=2))
            self.assertTrue(job.update(epoch=1, step=4))
            self.assertEqual(self.read(job)["step"], 4)
            self.now = .6
            self.assertTrue(job.update(epoch=2, step=0, steps_per_epoch=2))
            self.assertEqual(self.read(job)["step"], 0)
            self.assertNotIn("loss", self.read(job))
            self.assertFalse(job.update(epoch=2, step=2))
        self.assertEqual(self.read(job)["state"], "finished")
        self.assertEqual(self.read(job)["step"], 2)
        self.assertEqual(self.read(job)["steps_per_epoch"], 2)

    def test_bounded_writes(self):
        with wb.track("Dense", steps_per_epoch=10) as job:
            writes = 0
            for i in range(2000):
                self.now = i * .001
                writes += job.update(epoch=1 + i // 10, step=1 + i % 10)
            self.assertLessEqual(writes, 10)
            self.assertGreaterEqual(writes, 6)
            self.now += 1.1
            job.update(epoch=201)
            self.assertNotIn("step", self.read(job))

    def test_does_not_convert_tensors_or_swallow_errors(self):
        class Tensor:
            converted = False

            def __float__(self):
                self.converted = True
                return 0.5

        value = Tensor()
        with self.assertRaisesRegex(RuntimeError, "test run"):
            with wb.track("Fault") as job:
                self.now = 1.2
                job.update(epoch=1, loss=value, ap=float("nan"))
                raise RuntimeError("test run")
        self.assertFalse(value.converted)
        self.assertNotIn("loss", self.read(job))
        self.assertNotIn("ap", self.read(job))
        self.assertEqual(self.read(job)["state"], "failed")

    def test_inaccessible_folder(self):
        with patch.object(wb, "_inbox", side_effect=PermissionError):
            with wb.track("Offline") as job:
                self.assertFalse(job.update(epoch=3, step=4))

    def test_interrupt(self):
        with self.assertRaises(KeyboardInterrupt):
            with wb.track("Interruption") as job:
                raise KeyboardInterrupt
        self.assertEqual(self.read(job)["state"], "stopped")


if __name__ == "__main__":
    unittest.main()
