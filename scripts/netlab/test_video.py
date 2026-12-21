import unittest

from video import minute_windows, refinement


class RefinementTests(unittest.TestCase):
    def test_full_minutes_and_no_double_counting(self):
        windows = list(minute_windows([0, 59999, 60000, 120001], 121))
        self.assertEqual([w["frames"] for w in windows], [2, 1])
        self.assertEqual(windows[1]["worst"], 60000)
        self.assertAlmostEqual(windows[1]["freeze"], 99.833)

    def setUp(self):
        self.lines = [f"lab_sample {i} {i} motion 100" for i in range(1, 25)]
        self.lines.extend(["lab_sample 25 24 cached 45", "lab_sample 26 24 refresh 500"])
        self.lines.extend(f"lab_sample {i+2} {i} motion 100" for i in range(25, 49))
        self.report = dict(seconds=4, stamps=[1, 2, 25, 26, 27, 28], presents=[10, 40, 800, 900, 2010, 2050])

    def test_idle_refresh_and_repeated_source(self):
        self.assertEqual(refinement(self.lines, self.report),
                         dict(source=48, moved=4, cached=1, cachedBytes=45, motionP99=40, stops=1))

    def test_invalid_source(self):
        for trace in (self.lines[1:], self.lines + self.lines[:1], self.lines[:-1], self.lines[:24] + self.lines[25:]):
            with self.assertRaises(ValueError):
                refinement(trace, self.report)

    def test_only_whole_cycles(self):
        self.lines.append("lab_sample 51 49 motion 100")
        self.report["stamps"].append(51)
        self.report["presents"].append(3998)
        self.assertEqual(refinement(self.lines, self.report)["moved"], 4)
        self.assertEqual(refinement([], self.report), {})


if __name__ == "__main__":
    unittest.main()
