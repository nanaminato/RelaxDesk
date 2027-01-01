import json
import unittest

from compare_input_markers import compare, validate


class InputMarkerChecks(unittest.TestCase):
    def setUp(self):
        self.samples = [f"input_sample {i} {100*i} {100*i+20} {2*i}" for i in range(1, 111)]
        self.result = dict(client="avalonia", pid=10, renderer="d3d11", count=100, warmup=10,
                           timeouts=0, missing=0, duplicates=0, full_frame_readback_bytes=0,
                           submitted=220, roi_bytes=220*768, p95_ms=20, frequency=1000)

    def read(self):
        return validate(self.samples + ["input_result " + json.dumps(self.result)], "avalonia", 10)

    def test_paired_limits_and_noise(self):
        metric = "software_input_to_submission_p95_ms"
        self.assertEqual(compare(metric, [(10, 15)] * 3)["status"], "PASS")
        self.assertEqual(compare(metric, [(10, 15.1)] * 6)["status"], "FAIL")
        self.assertEqual(compare(metric, [(10, 10), (16, 16), (10, 10)])["status"], "INCONCLUSIVE")

    def test_recompute_after_warmup(self):
        self.samples[0] = "input_sample 1 100 180 2"
        self.assertEqual(self.read(), 20)

    def test_duplicate_response(self):
        self.samples[17] = self.samples[16]
        with self.assertRaises(ValueError):
            self.read()

    def test_missing_response(self):
        self.samples.pop()
        with self.assertRaises(ValueError):
            self.read()

    def test_stale_frame_or_reversed_clock(self):
        for row in ("input_sample 2 200 220 2", "input_sample 2 200 150 4"):
            self.samples[1] = row
            with self.assertRaises(ValueError):
                self.read()

    def test_invalid_terminal_fields(self):
        for name, bad in dict(pid=9, client="wpf", renderer="cpu", count=99, timeouts=1,
                              missing=1, duplicates=1, p95_ms=1, roi_bytes=0, full_frame_readback_bytes=1).items():
            with self.subTest(name=name):
                before = self.result[name]
                self.result[name] = bad
                with self.assertRaises(ValueError):
                    self.read()
                self.result[name] = before


if __name__ == "__main__":
    unittest.main()
