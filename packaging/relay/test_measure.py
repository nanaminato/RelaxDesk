import json
import unittest
from unittest.mock import patch

from measure import LIMITS, MIB, failures, sample, summarize


class PerformanceChecks(unittest.TestCase):
    def setUp(self):
        self.rows = [dict(waves=i, bytes=MIB, transferMs=100, waveMs=200, controlMs=[1, 2])
                     for i in range(1, 51)]
        self.total = dict(waves=50, validatedPayloadBytes=50 * MIB, seconds=60, architecture="Arm64")
        self.resources = [dict(cpu_pct=12, memory_mib=100)] * 4

    def metrics(self):
        lines = ["RELAY_WAVE " + json.dumps(row) for row in self.rows]
        lines.append("RELAY_TOTAL " + json.dumps(self.total))
        return summarize(lines, "arm64", self.resources)

    def test_accounting_and_nearest_rank(self):
        self.rows[-1]["controlMs"] = [120, 121]
        result = self.metrics()
        self.assertEqual(10, result["transfer_mib_s"])
        self.assertAlmostEqual(50 / 60, result["overall_mib_s"])
        self.assertEqual(100, result["control_samples"])
        self.assertEqual(2, result["control_p95_ms"])
        self.assertFalse(failures(result))

    def test_all_limits_enforced(self):
        for name, limit in LIMITS.items():
            kind, field = name.split("_", 1)
            result = self.metrics()
            with self.subTest(limit=name):
                result[field] = limit
                self.assertFalse(failures(result))
                for invalid in (float("nan"), 0, limit * (0.9 if kind == "min" else 1.1)):
                    result[field] = invalid
                    self.assertTrue(failures(result))

    def test_incomplete_run(self):
        for key, bad in (("architecture", "X64"), ("seconds", 59), ("validatedPayloadBytes", 17)):
            with self.subTest(field=key), patch.dict(self.total, {key: bad}), self.assertRaises(ValueError):
                self.metrics()
        for key, bad in (("waves", 2), ("transferMs", 0), ("controlMs", [1]), ("bytes", 0)):
            with self.subTest(field=key), patch.dict(self.rows[0], {key: bad}), self.assertRaises(ValueError):
                self.metrics()
        self.resources.clear()
        with self.assertRaises(ValueError):
            self.metrics()

    @patch("measure.subprocess.check_output")
    def test_docker_units(self, output):
        output.return_value = '{"CPUPerc":"124.50%","MemUsage":"1.5GiB / 8GiB"}'
        self.assertEqual({"cpu_pct": 124.5, "memory_mib": 1536}, sample("test"))


if __name__ == "__main__":
    unittest.main()
