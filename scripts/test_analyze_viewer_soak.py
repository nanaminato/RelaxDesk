import unittest

from analyze_viewer_soak import analyze, METRICS


class SoakChecks(unittest.TestCase):
    def setUp(self):
        self.rows = [dict(dict.fromkeys(METRICS, 1), pid=1, hostPid=2, elapsed=t, Received=t+1,
                          Submitted=t+1, BitmapFrames=0, ReadbackBytes=0) for t in range(0, 7201, 10)]

    def test_growth_and_transients(self):
        for row in self.rows:
            row["HandleCount"] += row["elapsed"] // 600
            row["user"] += int(row["elapsed"] >= 300)
        self.rows[200]["Frames"] = 10
        result = analyze(self.rows)
        self.assertEqual(result["windows"], 11)
        self.assertEqual(result["growthReview"], ["HandleCount"])
        self.assertEqual(result["metrics"]["Frames"]["peak"], 10)
        self.assertTrue(result["sufficientDuration"])

    def test_short(self):
        self.assertFalse(analyze(self.rows[:-1])["sufficientDuration"])

    def test_invalid(self):
        for change in (dict(pid=3), dict(hostPid=3), dict(Submitted=1), dict(elapsed=40),
                       dict(Frames=None), dict(BitmapFrames=1), dict(ReadbackBytes=1)):
            with self.subTest(change=change), self.assertRaises(ValueError):
                analyze([self.rows[0], self.rows[1] | change])


if __name__ == "__main__":
    unittest.main()
