import json
from pathlib import Path
import tempfile
import unittest

from compare_viewer_samples import compare, compare_replay, load


class ComparisonTests(unittest.TestCase):
    def test_boundary_and_noise(self):
        self.assertEqual(compare("fps", [(100, 99)] * 3)["status"], "PASS")
        self.assertEqual(compare("fps", [(100, 99), (98, 98), (100, 100)])["status"], "INCONCLUSIVE")
        self.assertEqual(compare("decode_p95_ms", [(1, 3)] * 3)["status"], "INCONCLUSIVE")

    def test_six_rounds(self):
        for passes, expected in [(5, "PASS"), (4, "INCONCLUSIVE"), (2, "FAIL")]:
            self.assertEqual(compare("fps", [(100, 100)] * passes + [(100, 98)] * (6 - passes))["status"], expected)

    def test_missing_and_invalid(self):
        for invalid in [None, float("nan"), float("inf"), -1]:
            self.assertEqual(compare("cpu_ms_per_second", [(4, invalid)] * 6)["status"], "INCONCLUSIVE")

    def test_cumulative_regression(self):
        for a, b, expected in [(100, 99.2, "PASS"), (99.2, 98.4, "PASS"), (100, 98.4, "FAIL")]:
            self.assertEqual(compare("fps", [(a, b)] * 6)["status"], expected)

    @staticmethod
    def replay_rows(scene="static", drop=0, count=3):
        frames = 1800 if scene == "static" else 3600
        return [dict(Scene=scene, Hash="A" * 64, Round=i, Client=role, Expected=frames,
                     Submitted=frames - (drop if role == "avalonia" else 0), decode=.8,
                     video_submit_latency=1.1, frame_interval=18, schedule_late=.5)
                for i in range(1, count + 1) for role in ("wpf", "avalonia")]

    def test_replay_thresholds_and_scene_isolation(self):
        rows = self.replay_rows(drop=3) + self.replay_rows("motion", drop=9, count=6)
        still = compare_replay(rows, "static", 3)
        self.assertEqual(still["status"], "PASS")
        self.assertNotIn("fps", still["metrics"])
        self.assertTrue(compare_replay(self.replay_rows(drop=4), "static", 3)["retest"])
        motion = compare_replay(rows, "motion", 6)
        self.assertEqual(motion["status"], "FAIL")
        self.assertEqual(motion["metrics"]["fps"]["status"], "PASS")

    def test_invalid_replay(self):
        rows = self.replay_rows()
        for bad in (rows[:-1], rows + rows[:1], rows[:-1] + [dict(rows[-1], Hash="B"*64)],
                    rows[:-1] + [dict(rows[-1], Submitted=1801)], rows[:-1] + [dict(rows[-1], decode="nan")]):
            with self.assertRaises(ValueError):
                compare_replay(bad, "static", 3)

    def test_process_and_presentation(self):
        with tempfile.TemporaryDirectory() as directory:
            folder = Path(directory)
            gpu = folder / "gpu"
            gpu.mkdir()
            viewer = dict(gpu_frames=110, received_frames=120, cpu_frames=0, full_frame_readback_bytes=0)
            evidence = dict(terminal_result="PASS_EXIT_0", viewer=viewer, resources={"viewer": {}})
            result = dict(pid=71, scenario="gpu", renderer="d3d11", client="wpf", submitted=110, received=120)

            def write():
                (folder / "summary.json").write_text(json.dumps({"gpu": evidence}))
                (gpu / "processes.json").write_text(json.dumps([dict(Role="viewer", ProcessId=71)]))
                (gpu / "video.txt").write_text("viewer_result " + json.dumps(result))

            write()
            self.assertEqual(load(folder, "B")["gpu_frames"], 110)
            for role in ["A", "C"]:
                with self.assertRaises(ValueError):
                    load(folder, role)
            for field, bad in [("pid", 70), ("renderer", "cpu"), ("scenario", "wrong"), ("submitted", 0)]:
                saved = result[field]
                result[field] = bad
                write()
                with self.assertRaises(ValueError):
                    load(folder, "B")
                result[field] = saved
            evidence["terminal_result"] = "FAIL"
            write()
            with self.assertRaises(ValueError):
                load(folder, "B")


if __name__ == "__main__":
    unittest.main()
