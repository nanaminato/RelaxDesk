"""Verify input latency annotation handling with generated test data."""

import csv
import runpy
import tempfile
import unittest
from pathlib import Path

summarize = runpy.run_path(Path(__file__).with_name("summarize-input-latency.py"))["summarize"]


class InputLatencyTests(unittest.TestCase):
    def setUp(self):
        directory = tempfile.TemporaryDirectory()
        self.addCleanup(directory.cleanup)
        self.path = Path(directory.name) / "annotations.csv"
        self.rows = [
            [mode, trial, 100, 100 + (trial if mode == "relaxdesk" else 5)]
            for trial in range(1, 31)
            for mode in ("relaxdesk", "mstsc")
        ]

    def run_summary(self):
        with self.path.open("w", encoding="utf-8-sig", newline="") as destination:
            writer = csv.writer(destination)
            writer.writerow(["mode", "trial", "trigger_frame", "response_frame"])
            writer.writerows(self.rows)
        return summarize(self.path, 250, 1000)["modes"]

    def test_matched_trials_keep_timeout_denominator(self):
        self.rows[-2][-1] = ""
        modes = self.run_summary()
        self.assertEqual(modes["relaxdesk"], dict(
            attempts=30, responses=29, timeouts=1, response_p50_ms=60, response_p95_ms=112,
        ))
        self.assertEqual(modes["mstsc"]["response_p95_ms"], 20)

    def test_no_responses_produce_no_percentiles(self):
        for row in self.rows[1::2]:
            row[-1] = ""
        measures = self.run_summary()["mstsc"]
        self.assertEqual(measures["timeouts"], 30)
        self.assertIsNone(measures["response_p50_ms"])
        self.assertIsNone(measures["response_p95_ms"])

    def test_same_frame_may_be_a_response(self):
        for row in self.rows:
            row[-1] = row[-2]
        self.assertEqual(self.run_summary()["mstsc"]["response_p95_ms"], 0)

    def test_rejects_unmatched_attempt_counts(self):
        self.rows.pop()
        with self.assertRaisesRegex(ValueError, "same number"):
            self.run_summary()

    def test_rejects_duplicate_trial(self):
        self.rows[2][1] = 1
        with self.assertRaisesRegex(ValueError, "Trials must be consecutive"):
            self.run_summary()

    def test_rejects_response_before_trigger_or_after_timeout(self):
        for response in (99, 351):
            with self.subTest(response=response):
                self.rows[0][-1] = response
                with self.assertRaisesRegex(ValueError, "fall within the timeout"):
                    self.run_summary()


if __name__ == "__main__":
    unittest.main()
