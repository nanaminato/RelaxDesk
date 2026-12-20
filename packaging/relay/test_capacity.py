import json
import tempfile
import unittest
from unittest.mock import patch

import capacity


class CapacityTests(unittest.TestCase):
    def setUp(self):
        self.rows = [{"window": i, "seconds": 15, "renewals": i // 2,
                      "results": [{"session": j, "blocks": 240, "controlMs": [2] * 60} for j in range(4)]}
                     for i in range(1, 5)]
        self.samples = [{"memory_mib": 45 + i, "cpu_pct": 25} for i in range(10)]

    def report(self, arch="amd64", seconds=60):
        lines = ["CAPACITY_READY X64", *("CAPACITY_WINDOW " + json.dumps(row) for row in self.rows),
                 "CAPACITY_DONE " + json.dumps({"count": 4, "seconds": seconds})]
        return capacity.analyze(lines, arch, 4, 60, self.samples)

    def test_steady_load(self):
        report = self.report()
        self.assertEqual(report["status"], "PASS")
        self.assertEqual(report["mib_s"], 1)
        self.assertEqual(report["control_samples"], 960)
        self.assertEqual(report["memory_delta_mib"], 8)

    def test_drops_and_tail_latency_cannot_hide_in_run_average(self):
        self.rows[1]["results"][0]["blocks"] = 180
        self.rows[2]["results"][0]["controlMs"] = [150] * 52
        report = self.report()
        self.assertEqual(report["status"], "FAIL")
        self.assertEqual(len(report["failures"]), 3)
        self.assertIn("window 2 min_session_delivery", report["failures"][0])

    def test_low_aggregate_rate(self):
        for worker in self.rows[0]["results"]:
            worker["blocks"] = 210
        self.assertIn("min_delivery", self.report()["failures"][0])

    def test_reject_short_or_missing_evidence(self):
        with self.assertRaises(ValueError):
            self.report("arm64")
        with self.assertRaises(ValueError):
            self.report(seconds=59)
        self.rows.pop()
        with self.assertRaises(ValueError):
            self.report()

    def test_reject_missing_sessions_bad_latency_and_missing_renewals(self):
        self.rows[0]["results"][0]["session"] = 1
        with self.assertRaises(ValueError):
            self.report()
        self.rows[0]["results"][0]["session"] = 0
        self.rows[0]["results"][0]["controlMs"][0] = float("nan")
        with self.assertRaises(ValueError):
            self.report()
        self.rows[0]["results"][0]["controlMs"][0] = 2
        for row in self.rows:
            row["renewals"] = 0
        with self.assertRaises(ValueError):
            self.report()

    def test_missing_container_samples(self):
        self.samples.clear()
        with self.assertRaises(ValueError):
            self.report()

    def test_floor_stops_at_first_failure_or_gap(self):
        tiers = [{"sessions": i, "status": "PASS"} for i in capacity.TIERS]
        self.assertEqual(capacity.capacity_floor(tiers), 128)
        tiers[3]["status"] = "FAIL"
        self.assertEqual(capacity.capacity_floor(tiers), 32)
        del tiers[3]
        self.assertEqual(capacity.capacity_floor(tiers), 32)

    @patch.dict("os.environ", {"RELAY_SOAK_MINUTES": "10", "GITHUB_STEP_SUMMARY": ""})
    def test_interrupted_stage_retains_failure_and_completed_tiers(self):
        with tempfile.TemporaryDirectory() as root, patch.object(capacity, "OUT", capacity.Path(root)):
            with patch("capacity.measure", side_effect=[{"sessions": 1, "status": "PASS"}, TimeoutError("stalled")]):
                with self.assertRaises(TimeoutError):
                    capacity.run("amd64", "container", "url", "cert", "dll")
            report = json.loads((capacity.OUT / "capacity.json").read_text())
            self.assertEqual(report["capacity_floor"], 1)
            self.assertEqual(report["status"], "FAIL")
            self.assertIsNone(report["soak"])


if __name__ == "__main__":
    unittest.main()
